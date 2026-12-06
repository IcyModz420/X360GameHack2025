using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace X360GameHack.Core.Formats
{
    /// <summary>
    /// Disassembler for Black Ops II (T6) Xbox 360 compiled scripts - "\x80GSC\r\n\0\x06", big-endian. The file layout and opcode numbers
    /// are the published facts of gsc-tool's t6 tables and disassembler (read 2026-11-27); this is our own code. A file is a 64-byte
    /// header, a string pool, includes, animtrees, string fixups (where in the code each string is used), imports (every call names its
    /// script and function as text, with the code positions that use it) and exports (the functions). Operands are aligned to their own
    /// size, counted from the start of the file. Instructions come out under the Ghosts names wherever the meaning is the same, so the
    /// same decompiler turns them into GSC (T6 also keeps local variable names, so the output has real names).
    /// Proven when every function decodes to exactly its span (up to its alignment padding) and every string/import/anim reference is
    /// found where an instruction reads one.
    /// </summary>
    public static class GscT6
    {
        public sealed class Script
        {
            public string Name = "";
            public List<string> Includes = new List<string>();
            public List<string> AnimTrees = new List<string>();
            public List<GscFunction> Functions = new List<GscFunction>();
            internal byte[] Original;
            internal int PoolEnd;
            internal Dictionary<int, string> Pool;
            internal Dictionary<int, (string Text, int Kind)> StringFixups;
            internal Dictionary<int, Import> Imports;
            internal Dictionary<int, Anim> Animations;
            internal Dictionary<int, string> Trees;
            internal Dictionary<int, (uint Crc, int Params, int Flags)> Exports;
        }

        public static bool IsT6(byte[] b) => b != null && b.Length >= 64 && b[0] == 0x80 && b[1] == 'G' && b[2] == 'S' && b[3] == 'C' && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0 && b[7] == 6;

        // T6 opcodes 0x00..0x7C in order (data from the published t6 table)
        private static readonly string[] Names = (
            "End Return GetUndefined GetZero GetByte GetNegByte GetUnsignedShort GetNegUnsignedShort GetInteger GetFloat GetString GetIString GetVector " +
            "GetLevelObject GetAnimObject GetSelf GetLevel GetGame GetAnim GetAnimation GetGameRef GetFunction CreateLocalVariable SafeCreateLocalVariables " +
            "RemoveLocalVariables EvalLocalVariableCached EvalArray EvalLocalArrayRefCached EvalArrayRef ClearArray EmptyArray GetSelfObject EvalFieldVariable " +
            "EvalFieldVariableRef ClearFieldVariable SafeSetVariableFieldCached SafeSetWaittillVariableFieldCached ClearParams CheckClearParams " +
            "EvalLocalVariableRefCached SetVariableField CallBuiltin CallBuiltinMethod Wait WaitTillFrameEnd PreScriptCall ScriptFunctionCall " +
            "ScriptFunctionCallPointer ScriptMethodCall ScriptMethodCallPointer ScriptThreadCall ScriptThreadCallPointer ScriptMethodThreadCall " +
            "ScriptMethodThreadCallPointer DecTop CastFieldObject CastBool BoolNot BoolComplement JumpOnFalse JumpOnTrue JumpOnFalseExpr JumpOnTrueExpr " +
            "Jump JumpBack Inc Dec Bit_Or Bit_Xor Bit_And Equal NotEqual LessThan GreaterThan LessThanOrEqualTo GreaterThanOrEqualTo ShiftLeft ShiftRight " +
            "Plus Minus Multiply Divide Modulus SizeOf WaitTillMatch WaitTill Notify EndOn VoidCodePos Switch EndSwitch Vector GetHash RealWait " +
            "VectorConstant IsDefined VectorScale AnglesToUp AnglesToRight AnglesToForward AngleClamp180 VectorToAngles Abs GetTime GetDvar GetDvarInt " +
            "GetDvarFloat GetDvarVector GetDvarColorRed GetDvarColorGreen GetDvarColorBlue GetDvarColorAlpha FirstArrayKey NextArrayKey ProfileStart " +
            "ProfileStop SafeDecTop Nop Abort Object ThreadObject EvalLocalVariable EvalLocalVariableRef DevblockBegin DevblockEnd").Split(' ');

        /// <summary>T6 name -> the Ghosts name with the same meaning (the decompiler speaks Ghosts).</summary>
        private static readonly Dictionary<string, string> Same = new Dictionary<string, string>
        {
            { "ClearParams", "clearparams" }, { "CheckClearParams", "checkclearparams" }, { "Wait", "wait" }, { "WaitTillFrameEnd", "waittillFrameEnd" },
            { "Jump", "jump" }, { "JumpBack", "jumpback" }, { "Inc", "inc" }, { "Dec", "dec" }, { "Bit_Or", "bit_or" }, { "Bit_Xor", "bit_ex_or" }, { "Bit_And", "bit_and" },
            { "Equal", "equality" }, { "NotEqual", "inequality" }, { "LessThan", "less" }, { "GreaterThan", "greater" }, { "LessThanOrEqualTo", "less_equal" },
            { "GreaterThanOrEqualTo", "greater_equal" }, { "ShiftLeft", "shift_left" }, { "ShiftRight", "shift_right" }, { "Plus", "plus" }, { "Minus", "minus" },
            { "Multiply", "multiply" }, { "Divide", "divide" }, { "Modulus", "mod" }, { "SizeOf", "size" }, { "WaitTillMatch", "waittillmatch" }, { "WaitTill", "waittill" },
            { "Notify", "notify" }, { "EndOn", "endon" }, { "VoidCodePos", "voidCodepos" }, { "Switch", "switch" }, { "EndSwitch", "endswitch" }, { "Vector", "vector" },
            { "SafeDecTop", "DecTop" },
        };

        /// <summary>T6 instructions that are built-in functions in the other games: name and argument count.</summary>
        private static readonly Dictionary<string, (string Fn, int Argc)> AsBuiltin = new Dictionary<string, (string, int)>
        {
            { "IsDefined", ("isdefined", 1) }, { "VectorScale", ("vectorscale", 2) }, { "AnglesToUp", ("anglestoup", 1) }, { "AnglesToRight", ("anglestoright", 1) },
            { "AnglesToForward", ("anglestoforward", 1) }, { "AngleClamp180", ("angleclamp180", 1) }, { "VectorToAngles", ("vectortoangles", 1) }, { "Abs", ("abs", 1) },
            { "GetTime", ("gettime", 0) }, { "GetDvar", ("getdvar", 1) }, { "GetDvarInt", ("getdvarint", 1) }, { "GetDvarFloat", ("getdvarfloat", 1) },
            { "GetDvarVector", ("getdvarvector", 1) }, { "GetDvarColorRed", ("getdvarcolorred", 1) }, { "GetDvarColorGreen", ("getdvarcolorgreen", 1) },
            { "GetDvarColorBlue", ("getdvarcolorblue", 1) }, { "GetDvarColorAlpha", ("getdvarcoloralpha", 1) }, { "FirstArrayKey", ("getfirstarraykey", 1) },
            { "NextArrayKey", ("getnextarraykey", 2) },
        };

        internal sealed class Import { public string Name, Space; public int Params, Flags; }
        internal sealed class Anim { public string Tree, Name; }

        public static Script Disassemble(byte[] b) => Disassemble(b, false);

        internal static Script Disassemble(byte[] b, bool retain)
        {
            if (!IsT6(b)) throw new InvalidDataException("Not a Black Ops II compiled script (no T6 header).");
            uint U32(long o) { if (o < 0 || o + 4 > b.Length) throw new InvalidDataException("A table runs past the end of the script."); return (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]); }
            int U16(long o) { if (o < 0 || o + 2 > b.Length) throw new InvalidDataException("A table runs past the end of the script."); return b[o] << 8 | b[o + 1]; }
            int includeOff = (int)U32(0x0C), animtreeOff = (int)U32(0x10), csegOff = (int)U32(0x14), stringFixOff = (int)U32(0x18), exportsOff = (int)U32(0x1C),
                importsOff = (int)U32(0x20), csegSize = (int)U32(0x2C);
            int nameOff = U16(0x30), stringFixCount = U16(0x32), exportsCount = U16(0x34), importsCount = U16(0x36);
            int includeCount = b[0x3C], animtreeCount = b[0x3D];

            var pool = new Dictionary<int, string>();
            for (int p = 0x40; p < includeOff && p < b.Length;)
            {
                int e = Array.IndexOf(b, (byte)0, p);
                if (e < 0 || e >= includeOff) break;
                pool[p] = Encoding.GetEncoding(1252).GetString(b, p, e - p);
                p = e + 1;
            }
            string Str(int off) => pool.TryGetValue(off, out var s) ? s : throw new InvalidDataException("No text at 0x" + off.ToString("X") + " of the string pool.");

            var script = new Script { Name = pool.TryGetValue(nameOff, out var nm) ? nm : "" };
            if (retain)
            {
                script.Original = b;
                script.PoolEnd = includeOff;
                script.Pool = pool;
                script.StringFixups = new Dictionary<int, (string, int)>();
                script.Exports = new Dictionary<int, (uint, int, int)>();
            }
            for (int i = 0; i < includeCount; i++) script.Includes.Add(Str((int)U32(includeOff + 4 * i)));

            var animRefs = new Dictionary<int, Anim>(); var treeRefs = new Dictionary<int, string>();
            {
                long p = animtreeOff;
                for (int i = 0; i < animtreeCount; i++)
                {
                    string tree = Str(U16(p)); int refs = U16(p + 2), anims = U16(p + 4); p += 8;
                    if (!script.AnimTrees.Contains(tree)) script.AnimTrees.Add(tree);
                    for (int j = 0; j < refs; j++) { treeRefs[(int)U32(p)] = tree; p += 4; }
                    for (int j = 0; j < anims; j++) { animRefs[(int)U32(p + 4)] = new Anim { Tree = tree, Name = Str((int)U32(p)) }; p += 8; }
                }
            }
            var strRefs = new Dictionary<int, string>();
            {
                long p = stringFixOff;
                for (int i = 0; i < stringFixCount; i++)
                {
                    string s = Str(U16(p)); int count = b[p + 2], kind = b[p + 3]; p += 4;
                    for (int j = 0; j < count; j++)
                    {
                        int address = (int)U32(p); p += 4;
                        strRefs[address] = s;
                        if (retain) script.StringFixups[address] = (s, kind);
                    }
                }
            }
            var imports = new Dictionary<int, Import>();
            {
                long p = importsOff;
                for (int i = 0; i < importsCount; i++)
                {
                    var im = new Import { Name = Str(U16(p)), Space = Str(U16(p + 2)), Params = b[p + 6], Flags = b[p + 7] };
                    int count = U16(p + 4); p += 8;
                    for (int j = 0; j < count; j++) { imports[(int)U32(p)] = im; p += 4; }
                }
            }
            var exports = new List<(int Offset, string Name, int Params, int Flags)>();
            for (int i = 0; i < exportsCount; i++)
            {
                long p = exportsOff + 12L * i;
                int offset = (int)U32(p + 4), parameters = b[p + 10], flags = b[p + 11];
                exports.Add((offset, Str(U16(p + 8)), parameters, flags));
                if (retain) script.Exports[offset] = (U32(p), parameters, flags);
            }
            if (retain)
            {
                script.Imports = imports;
                script.Animations = animRefs;
                script.Trees = treeRefs;
            }
            exports.Sort((x, y) => x.Offset.CompareTo(y.Offset));
            int csegEnd = csegOff + csegSize;
            if (csegEnd > b.Length || csegEnd <= csegOff) csegEnd = exportsOff;

            for (int k = 0; k < exports.Count; k++)
            {
                var ex = exports[k];
                int end = k + 1 < exports.Count ? exports[k + 1].Offset : csegEnd;
                if (ex.Offset < 0 || end > b.Length || end <= ex.Offset) throw new InvalidDataException(ex.Name + ": the function's span is outside the script.");
                // a function is followed by alignment bytes (> 1) and a zero word before the next one
                if (k + 1 < exports.Count && end - ex.Offset >= 5 && U32(end - 4) == 0)
                {
                    end -= 4;
                    for (int j = 0; j < 3 && end - 1 > ex.Offset && b[end - 1] > 0x01; j++) end--;
                }
                var f = new GscFunction { Name = ex.Name, Offset = ex.Offset, Size = end - ex.Offset };
                int pc = ex.Offset;
                while (pc < end)
                {
                    foreach (var op in Decode(b, ref pc, ex.Params, script.Name, strRefs, imports, animRefs, treeRefs)) f.Ops.Add(op);
                }
                if (pc != end) throw new InvalidDataException(ex.Name + ": the last instruction runs " + (pc - end) + " bytes past the function's end.");
                // a switch jumps to its endswitch's (aligned) case table, a few bytes into that instruction: point it at the instruction
                var starts = new HashSet<int>(f.Ops.Select(o => o.Offset));
                foreach (var sw in f.Ops.Where(o => o.Name == "switch" && !starts.Contains(o.Target)))
                {
                    var es = f.Ops.FirstOrDefault(o => o.Name == "endswitch" && o.Offset < sw.Target && sw.Target - o.Offset <= 4);
                    if (es != null) sw.Target = es.Offset;
                }
                // padding that decoded as extra End / Return after the real one
                int last = f.Ops.Count - 1;
                while (last > 0 && (f.Ops[last].Name == "End" || f.Ops[last].Name == "Return") && (f.Ops[last - 1].Name == "End" || f.Ops[last - 1].Name == "Return") && !f.Ops.Any(o => o.Target == f.Ops[last].Offset)) f.Ops.RemoveAt(last--);
                script.Functions.Add(f);
            }
            return script;
        }

        private static IEnumerable<GscOp> Decode(byte[] c, ref int pc, int funcParams, string own, Dictionary<int, string> strRefs, Dictionary<int, Import> imports, Dictionary<int, Anim> animRefs, Dictionary<int, string> treeRefs)
        {
            int p = pc, at = pc;
            byte code = c[p++];
            if (code >= Names.Length) throw new InvalidDataException("Unknown opcode 0x" + code.ToString("X2") + " at 0x" + at.ToString("X"));
            string t6 = Names[code];
            var op = new GscOp { Offset = at, Code = code, Name = Same.TryGetValue(t6, out var gh) ? gh : t6 };
            var list = new List<GscOp> { op };
            void Align(int n) { p = (p + n - 1) & ~(n - 1); }
            void Need(int n) { if (p + n > c.Length) throw new InvalidDataException("An instruction runs past the end of the script."); }
            int U8() { Need(1); return c[p++]; }
            int U16() { Need(2); int v = c[p] << 8 | c[p + 1]; p += 2; return v; }
            int I32() { Need(4); int v = c[p] << 24 | c[p + 1] << 16 | c[p + 2] << 8 | c[p + 3]; p += 4; return v; }
            string StrAt() { Align(2); int pos = p; Need(2); p += 2; return strRefs.TryGetValue(pos, out var s) ? s : throw new InvalidDataException("No string is fixed up at 0x" + pos.ToString("X")); }
            Import ImportAt() { Align(4); Need(4); p += 4; return imports.TryGetValue(at, out var im) ? im : throw new InvalidDataException("No import names the call at 0x" + at.ToString("X")); }
            bool Local(Import im) => string.IsNullOrEmpty(im.Space) || string.Equals(im.Space, own, StringComparison.OrdinalIgnoreCase);
            switch (t6)
            {
                case "GetByte": case "GetNegByte": case "RemoveLocalVariables": case "EvalLocalVariableCached": case "EvalLocalArrayRefCached":
                case "SafeSetWaittillVariableFieldCached": case "EvalLocalVariableRefCached": case "WaitTillMatch":
                case "ScriptFunctionCallPointer": case "ScriptMethodCallPointer": case "ScriptThreadCallPointer": case "ScriptMethodThreadCallPointer":
                    op.Value = U8(); break;
                case "GetUnsignedShort": case "GetNegUnsignedShort": Align(2); op.Value = U16(); break;
                case "GetInteger":
                    Align(4);
                    if (treeRefs.TryGetValue(p, out var tree)) { op.Name = "GetAnimTree"; op.Text = tree; }
                    op.Value = I32(); break;
                case "GetFloat": Align(4); op.Float = BitConverter.ToSingle(BitConverter.GetBytes(I32()), 0); break;
                case "GetVector":
                    Align(4); op.Vector = new double[3];
                    for (int i = 0; i < 3; i++) op.Vector[i] = BitConverter.ToSingle(BitConverter.GetBytes(I32()), 0);
                    break;
                case "GetHash":
                    {
                        // a dvar name kept as its 32-bit hash: written #"name" (or #"hash_XXXXXXXX" when the published table does not know it)
                        Align(4); uint h = (uint)I32(); op.Value = h; op.Name = "GetHash";
                        op.Text = "#\"" + (GscHashesT6.Name(h) ?? "hash_" + h.ToString("X8")) + "\"";
                        break;
                    }
                case "GetString": case "GetIString": op.Text = StrAt(); break;
                case "EvalFieldVariable": case "EvalFieldVariableRef": case "ClearFieldVariable": op.Text = StrAt(); break;
                case "GetAnimation":
                    {
                        Align(4); int pos = p; Need(4); p += 4;
                        if (!animRefs.TryGetValue(pos, out var an)) throw new InvalidDataException("No animation is fixed up at 0x" + pos.ToString("X"));
                        op.File = an.Tree; op.Text = an.Name; break;
                    }
                case "GetFunction":
                    {
                        var im = ImportAt(); op.Name = "GetFarFunction"; op.File = Local(im) ? null : im.Space; op.Text = im.Name; break;
                    }
                case "CallBuiltin": case "CallBuiltinMethod":
                    {
                        U8(); var im = ImportAt(); op.Flag = im.Params; op.Text = im.Name; break;   // the argument count is the import's; the byte after the opcode is not it
                    }
                case "ScriptFunctionCall": case "ScriptMethodCall": case "ScriptThreadCall": case "ScriptMethodThreadCall":
                    {
                        U8(); var im = ImportAt(); op.Flag = im.Params;
                        op.Name = t6 == "ScriptFunctionCall" ? "ScriptFarFunctionCall" : t6 == "ScriptMethodCall" ? "ScriptFarMethodCall" : t6 == "ScriptThreadCall" ? "ScriptFarThreadCall" : "ScriptFarMethodThreadCall";
                        op.File = Local(im) ? null : im.Space; op.Text = im.Name; break;
                    }
                case "JumpOnFalse": case "JumpOnTrue": case "JumpOnFalseExpr": case "JumpOnTrueExpr": case "Jump": case "JumpBack": case "DevblockBegin":
                    {
                        Align(2); int v = (short)U16(); op.Target = p + v;
                        if (t6 == "Jump" && op.Target <= at) op.Name = "jumpback";   // T6 closes for loops with a plain jump backwards
                        break;
                    }
                case "VectorConstant":
                    {
                        // two bits per axis: x 0x20 = 1, 0x10 = -1; y 0x08 / 0x04; z 0x02 / 0x01 (published t6 facts)
                        int fl = U8(); op.Name = "GetVector";
                        op.Vector = new double[] { (fl & 0x20) != 0 ? 1 : (fl & 0x10) != 0 ? -1 : 0, (fl & 0x08) != 0 ? 1 : (fl & 0x04) != 0 ? -1 : 0, (fl & 0x02) != 0 ? 1 : (fl & 0x01) != 0 ? -1 : 0 };
                        break;
                    }
                case "Switch": { Align(4); int v = I32(); op.Target = p + v; break; }
                case "EndSwitch":
                    {
                        Align(4); int n = I32(); op.Cases = new List<(string, int)>();
                        if (n < 0 || n > 0x10000) throw new InvalidDataException("A switch with " + n + " cases.");
                        for (int i = 0; i < n; i++)
                        {
                            uint value = (uint)I32();
                            string label;
                            if (value == 0) label = "default";
                            else if (value < 0x40000) label = GscIw6.Quote(strRefs.TryGetValue(p - 2, out var cs) ? cs : throw new InvalidDataException("No string for a switch case at 0x" + (p - 2).ToString("X")));
                            else label = ((int)(value & 0xFFFFFF) - 0x800000).ToString(System.Globalization.CultureInfo.InvariantCulture);   // (value + 0x800000) & 0xFFFFFF: negative numbers too
                            int off = I32();
                            op.Cases.Add((label, p + off));
                        }
                        break;
                    }
                case "SafeCreateLocalVariables":
                    {
                        // all of a function's variables at once, by name: its parameters first, then its locals
                        int n = U8(); var names = new List<string>();
                        for (int i = 0; i < n; i++) names.Add(StrAt());
                        list.Clear();
                        for (int i = 0; i < n; i++)
                            list.Add(new GscOp { Offset = at, Code = code, Name = i < funcParams ? "SafeCreateVariableFieldCached" : "CreateLocalVariable", Text = names[i] });
                        if (n == 0) list.Add(new GscOp { Offset = at, Code = code, Name = "Nop" });
                        break;
                    }
                default:
                    if (AsBuiltin.TryGetValue(t6, out var bi)) { op.Name = "CallBuiltin" + bi.Argc; op.Text = bi.Fn; }
                    break;
            }
            int size = p - at;
            foreach (var o in list) o.Size = size;
            pc = p;
            return list;
        }

        /// <summary>A readable instruction listing (shown for functions the decompiler cannot rebuild yet).</summary>
        public static string Listing(Script s) => GscIw6.Listing(s.Name, s.Functions, "Call of Duty: Black Ops II");
    }
}
