using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace X360GameHack.Core.Formats
{
    /// <summary>One decoded instruction of a compiled script.</summary>
    public sealed class GscOp
    {
        public int Offset;            // in the script's bytecode
        public byte Code;
        public string Name = "";
        public int Size;
        public string Text;           // string / name operand (from the data section) or a resolved id
        public long Value;            // integer operand (number, id, argument count, variable index)
        public double Float;
        public double[] Vector;
        public int Target = -1;       // jump / call target in the bytecode
        public int Flag;              // thread-call argument count byte etc.
        public List<(string Case, int Target)> Cases;   // endswitch
        public string File;           // far calls: script (path or number)
        public override string ToString() => Offset.ToString("X4") + "  " + Name + (Text != null ? " " + Text : "") + (Target >= 0 ? " -> " + Target.ToString("X4") : "");
    }

    public sealed class GscFunction
    {
        public string Name = "";
        public int Offset, Size;
        public List<GscOp> Ops = new List<GscOp>();
        internal int DataOffset, DataEnd, FirstTreeDataOffset;
        internal string FirstTree, LastTree;
        internal bool InheritsTree;
    }

    /// <summary>
    /// Disassembler for Call of Duty: Ghosts (IW6) Xbox 360 compiled scripts. Opcode numbers and operand layouts are the
    /// published facts of gsc-tool's iw6 Xbox 360 table (read 2026-11-27; this is our own code). A script = a data section
    /// (the zlib part of the script file: per function u32 size, u16 name id or 0 + text, then the strings / names its
    /// instructions use, in order) and the bytecode (byte 0 unused, then the functions back to back). Big-endian.
    /// Proven when every function decodes to exactly its size and the data section is used up exactly.
    /// </summary>
    public static class GscIw6
    {
        public const int MaxStringId = 0x95A1;

        internal enum K { None, U8, U16, Builtin, BuiltinArgc, Field, JumpI16, JumpBack, JumpI32, Switch, EndSwitch, Int32, Float, Vector, Str, AnimTree, Anim, Far, FarThread, Local, LocalThread, Bad }

        /// <summary>One game's script machine: its opcode numbers, the highest id it names from its own string table, and the name tables
        /// for its built-ins and tokens. Ghosts (IW6) and Modern Warfare 3 (IW5) share the instruction set and the file layout.</summary>
        public sealed class Dialect
        {
            public string Game { get; internal set; }
            internal Dictionary<byte, (string Name, K Kind)> Ops;
            internal int MaxStringId;
            internal Func<int, string> Func, Meth, Token;
        }

        private static readonly Dictionary<byte, (string Name, K Kind)> Ops = new Dictionary<byte, (string, K)>
        {
            { 0x1D, ("CastFieldObject", K.None) }, { 0x1E, ("SetLocalVariableFieldCached", K.U8) }, { 0x1F, ("plus", K.None) }, { 0x20, ("RemoveLocalVariables", K.U8) },
            { 0x21, ("EvalSelfFieldVariableRef", K.Field) }, { 0x22, ("ScriptFarMethodChildThreadCall", K.FarThread) }, { 0x23, ("GetGameRef", K.None) },
            { 0x24, ("EvalAnimFieldVariable", K.Field) }, { 0x25, ("EvalLevelFieldVariableRef", K.Field) }, { 0x26, ("GetThisthread", K.None) }, { 0x27, ("greater", K.None) },
            { 0x28, ("waittillmatch", K.U8) }, { 0x29, ("shift_right", K.None) }, { 0x2A, ("dec", K.None) }, { 0x2B, ("JumpOnTrue", K.JumpI16) }, { 0x2C, ("bit_or", K.None) },
            { 0x2D, ("equality", K.None) }, { 0x2E, ("ClearLocalVariableFieldCached0", K.None) }, { 0x2F, ("notify", K.None) }, { 0x30, ("GetVector", K.Vector) },
            { 0x31, ("ScriptMethodChildThreadCallPointer", K.U8) }, { 0x32, ("PreScriptCall", K.None) }, { 0x33, ("GetByte", K.U8) }, { 0x34, ("ScriptFarThreadCall", K.FarThread) },
            { 0x35, ("SetSelfFieldVariableField", K.Field) }, { 0x36, ("JumpOnFalseExpr", K.JumpI16) }, { 0x37, ("GetUndefined", K.None) }, { 0x38, ("jumpback", K.JumpBack) },
            { 0x39, ("JumpOnTrueExpr", K.JumpI16) }, { 0x3A, ("CallBuiltin0", K.Builtin) }, { 0x3B, ("CallBuiltin1", K.Builtin) }, { 0x3C, ("CallBuiltin2", K.Builtin) },
            { 0x3D, ("CallBuiltin3", K.Builtin) }, { 0x3E, ("CallBuiltin4", K.Builtin) }, { 0x3F, ("CallBuiltin5", K.Builtin) }, { 0x40, ("CallBuiltin", K.BuiltinArgc) },
            { 0x41, ("SetLocalVariableFieldCached0", K.None) }, { 0x42, ("ClearFieldVariable", K.Field) }, { 0x43, ("GetLevel", K.None) }, { 0x44, ("size", K.None) },
            { 0x45, ("SafeSetWaittillVariableFieldCached", K.U8) }, { 0x46, ("ScriptLocalMethodThreadCall", K.LocalThread) }, { 0x47, ("AddArray", K.None) },
            { 0x48, ("endon", K.None) }, { 0x49, ("EvalFieldVariable", K.Field) }, { 0x4A, ("shift_left", K.None) }, { 0x4B, ("EvalLocalArrayRefCached0", K.None) },
            { 0x4C, ("Return", K.None) }, { 0x4D, ("CreateLocalVariable", K.U8) }, { 0x4E, ("SafeSetVariableFieldCached0", K.None) }, { 0x4F, ("GetBuiltinMethod", K.Builtin) },
            { 0x50, ("ScriptLocalMethodCall", K.Local) }, { 0x51, ("CallBuiltinMethodPointer", K.U8) }, { 0x52, ("ScriptLocalChildThreadCall", K.LocalThread) },
            { 0x53, ("GetSelfObject", K.None) }, { 0x54, ("GetGame", K.None) }, { 0x55, ("SetLevelFieldVariableField", K.Field) }, { 0x56, ("EvalArray", K.None) },
            { 0x57, ("GetSelf", K.None) }, { 0x58, ("End", K.None) }, { 0x59, ("EvalSelfFieldVariable", K.Field) }, { 0x5A, ("less_equal", K.None) },
            { 0x5B, ("EvalLocalVariableCached0", K.None) }, { 0x5C, ("EvalLocalVariableCached1", K.None) }, { 0x5D, ("EvalLocalVariableCached2", K.None) },
            { 0x5E, ("EvalLocalVariableCached3", K.None) }, { 0x5F, ("EvalLocalVariableCached4", K.None) }, { 0x60, ("EvalLocalVariableCached5", K.None) },
            { 0x61, ("EvalLocalVariableCached", K.U8) }, { 0x62, ("EvalNewLocalArrayRefCached0", K.U8) }, { 0x63, ("ScriptChildThreadCallPointer", K.U8) },
            { 0x64, ("EvalLocalVariableObjectCached", K.U8) }, { 0x65, ("ScriptLocalThreadCall", K.LocalThread) }, { 0x66, ("GetInteger", K.Int32) },
            { 0x67, ("ScriptMethodCallPointer", K.None) }, { 0x68, ("checkclearparams", K.None) }, { 0x69, ("SetAnimFieldVariableField", K.Field) },
            { 0x6A, ("waittillmatch2", K.None) }, { 0x6B, ("minus", K.None) }, { 0x6C, ("ScriptLocalFunctionCall2", K.Local) }, { 0x6D, ("GetNegUnsignedShort", K.U16) },
            { 0x6E, ("GetNegByte", K.U8) }, { 0x6F, ("SafeCreateVariableFieldCached", K.U8) }, { 0x70, ("greater_equal", K.None) }, { 0x71, ("vector", K.None) },
            { 0x72, ("GetBuiltinFunction", K.Builtin) }, { 0x73, ("endswitch", K.EndSwitch) }, { 0x74, ("ClearArray", K.None) }, { 0x75, ("DecTop", K.None) },
            { 0x76, ("CastBool", K.None) }, { 0x77, ("EvalArrayRef", K.None) }, { 0x78, ("SetNewLocalVariableFieldCached0", K.U8) }, { 0x79, ("GetZero", K.None) },
            { 0x7A, ("wait", K.None) }, { 0x7B, ("waittill", K.None) }, { 0x7C, ("GetIString", K.Str) }, { 0x7D, ("ScriptFarFunctionCall", K.Far) },
            { 0x7E, ("GetAnimObject", K.None) }, { 0x7F, ("GetAnimTree", K.AnimTree) }, { 0x80, ("EvalLocalArrayCached", K.U8) }, { 0x81, ("mod", K.None) },
            { 0x82, ("ScriptFarMethodThreadCall", K.FarThread) }, { 0x83, ("GetUnsignedShort", K.U16) }, { 0x84, ("clearparams", K.None) },
            { 0x85, ("ScriptMethodThreadCallPointer", K.U8) }, { 0x86, ("ScriptFunctionCallPointer", K.None) }, { 0x87, ("EmptyArray", K.None) },
            { 0x88, ("SafeSetVariableFieldCached", K.U8) }, { 0x89, ("ClearVariableField", K.Bad) }, { 0x8A, ("EvalFieldVariableRef", K.Field) },
            { 0x8B, ("ScriptLocalMethodChildThreadCall", K.LocalThread) }, { 0x8C, ("EvalNewLocalVariableRefCached0", K.Bad) }, { 0x8D, ("GetFloat", K.Float) },
            { 0x8E, ("EvalLocalVariableRefCached", K.U8) }, { 0x8F, ("JumpOnFalse", K.JumpI16) }, { 0x90, ("BoolComplement", K.None) },
            { 0x91, ("ScriptThreadCallPointer", K.U8) }, { 0x92, ("ScriptFarFunctionCall2", K.Far) }, { 0x93, ("less", K.None) }, { 0x94, ("BoolNot", K.None) },
            { 0x95, ("waittillFrameEnd", K.None) }, { 0x96, ("GetString", K.Str) }, { 0x97, ("EvalLevelFieldVariable", K.Field) }, { 0x98, ("GetLevelObject", K.None) },
            { 0x99, ("inc", K.None) }, { 0x9A, ("CallBuiltinMethod0", K.Builtin) }, { 0x9B, ("CallBuiltinMethod1", K.Builtin) }, { 0x9C, ("CallBuiltinMethod2", K.Builtin) },
            { 0x9D, ("CallBuiltinMethod3", K.Builtin) }, { 0x9E, ("CallBuiltinMethod4", K.Builtin) }, { 0x9F, ("CallBuiltinMethod5", K.Builtin) },
            { 0xA0, ("CallBuiltinMethod", K.BuiltinArgc) }, { 0xA1, ("GetAnim", K.None) }, { 0xA2, ("switch", K.Switch) }, { 0xA3, ("SetVariableField", K.None) },
            { 0xA4, ("divide", K.None) }, { 0xA5, ("GetLocalFunction", K.Local) }, { 0xA6, ("ScriptFarChildThreadCall", K.FarThread) }, { 0xA7, ("multiply", K.None) },
            { 0xA8, ("ClearLocalVariableFieldCached", K.U8) }, { 0xA9, ("EvalAnimFieldVariableRef", K.Field) }, { 0xAA, ("EvalLocalArrayRefCached", K.U8) },
            { 0xAB, ("EvalLocalVariableRefCached0", K.None) }, { 0xAC, ("bit_and", K.None) }, { 0xAD, ("GetAnimation", K.Anim) }, { 0xAE, ("GetFarFunction", K.Far) },
            { 0xAF, ("CallBuiltinPointer", K.U8) }, { 0xB0, ("jump", K.JumpI32) }, { 0xB1, ("voidCodepos", K.None) }, { 0xB2, ("ScriptFarMethodCall", K.Far) },
            { 0xB3, ("inequality", K.None) }, { 0xB4, ("ScriptLocalFunctionCall", K.Local) }, { 0xB5, ("bit_ex_or", K.None) },
        };

        public static readonly Dialect Ghosts = new Dialect { Game = "Call of Duty: Ghosts", Ops = Ops, MaxStringId = 0x95A1, Func = GscNamesIw6.Func, Meth = GscNamesIw6.Meth, Token = GscNamesIw6.Token };

        /// <summary>Modern Warfare 3 (IW5, Xbox 360): the same 153 instructions, numbered 0x00..0x98 in this order (the published facts of
        /// gsc-tool's iw5 Xbox 360 opcode table, read 2026-11-27, as data); operand layouts as Ghosts.</summary>
        private const string Iw5Order =
            "End Return GetUndefined GetZero GetByte GetAnimTree GetNegByte GetUnsignedShort GetNegUnsignedShort GetInteger GetBuiltinFunction GetBuiltinMethod " +
            "GetFloat GetString GetIString GetVector GetLevelObject GetAnimObject GetSelf GetThisthread GetLevel GetGame GetAnim GetAnimation GetGameRef " +
            "GetLocalFunction GetFarFunction CreateLocalVariable RemoveLocalVariables EvalLocalVariableCached0 EvalLocalVariableCached1 EvalLocalVariableCached2 " +
            "EvalLocalVariableCached3 EvalLocalVariableCached4 EvalLocalVariableCached5 EvalLocalVariableCached EvalLocalArrayCached EvalArray " +
            "EvalLocalArrayRefCached0 EvalNewLocalArrayRefCached0 EvalLocalArrayRefCached EvalArrayRef ClearArray EmptyArray AddArray GetSelfObject " +
            "EvalLevelFieldVariable EvalAnimFieldVariable EvalSelfFieldVariable EvalFieldVariable EvalLevelFieldVariableRef EvalAnimFieldVariableRef " +
            "EvalSelfFieldVariableRef EvalFieldVariableRef ClearFieldVariable SafeCreateVariableFieldCached SafeSetVariableFieldCached0 SafeSetVariableFieldCached " +
            "SafeSetWaittillVariableFieldCached clearparams checkclearparams EvalLocalVariableRefCached0 EvalNewLocalVariableRefCached0 EvalLocalVariableRefCached " +
            "SetLevelFieldVariableField SetVariableField ClearVariableField SetAnimFieldVariableField SetSelfFieldVariableField SetLocalVariableFieldCached0 " +
            "SetNewLocalVariableFieldCached0 SetLocalVariableFieldCached ClearLocalVariableFieldCached ClearLocalVariableFieldCached0 CallBuiltin0 CallBuiltin1 " +
            "CallBuiltin2 CallBuiltin3 CallBuiltin4 CallBuiltin5 CallBuiltin CallBuiltinMethod0 CallBuiltinMethod1 CallBuiltinMethod2 CallBuiltinMethod3 " +
            "CallBuiltinMethod4 CallBuiltinMethod5 CallBuiltinMethod wait waittillFrameEnd PreScriptCall ScriptLocalFunctionCall2 ScriptLocalFunctionCall " +
            "ScriptLocalMethodCall ScriptLocalThreadCall ScriptLocalChildThreadCall ScriptLocalMethodThreadCall ScriptLocalMethodChildThreadCall " +
            "ScriptFarFunctionCall2 ScriptFarFunctionCall ScriptFarMethodCall ScriptFarThreadCall ScriptFarChildThreadCall ScriptFarMethodThreadCall " +
            "ScriptFarMethodChildThreadCall ScriptFunctionCallPointer ScriptMethodCallPointer ScriptThreadCallPointer ScriptChildThreadCallPointer " +
            "ScriptMethodThreadCallPointer ScriptMethodChildThreadCallPointer CallBuiltinPointer CallBuiltinMethodPointer DecTop CastFieldObject " +
            "EvalLocalVariableObjectCached CastBool BoolNot BoolComplement JumpOnFalse JumpOnTrue JumpOnFalseExpr JumpOnTrueExpr jump jumpback inc dec bit_or " +
            "bit_ex_or bit_and equality inequality less greater less_equal greater_equal shift_left shift_right plus minus multiply divide mod size waittillmatch " +
            "waittillmatch2 waittill notify endon voidCodepos switch endswitch vector";

        public static readonly Dialect Mw3 = new Dialect { Game = "Call of Duty: Modern Warfare 3", Ops = Renumber(Iw5Order), MaxStringId = Mw3MaxStringId, Func = GscNamesIw5.Func, Meth = GscNamesIw5.Meth, Token = GscNamesIw5.Token };
        internal const int Mw3MaxStringId = 0x8250;

        /// <summary>The Ghosts operand layouts under another game's opcode numbers (names in opcode order, from 0).</summary>
        private static Dictionary<byte, (string Name, K Kind)> Renumber(string order)
        {
            var kinds = new Dictionary<string, K>();
            foreach (var kv in Ops) kinds[kv.Value.Name] = kv.Value.Kind;
            var names = order.Split(' ');
            var o = new Dictionary<byte, (string, K)>();
            for (int i = 0; i < names.Length; i++) o[(byte)i] = (names[i], kinds[names[i]]);
            return o;
        }

        public static bool IsMethodCall(string op) => op.IndexOf("Method", StringComparison.Ordinal) >= 0;

        /// <summary>Built-in name from the game's published table, or _func_ / _meth_ with the id.</summary>
        private static string BuiltinName(Dialect g, string op, int id) => IsMethodCall(op) ? g.Meth(id) ?? "_meth_" + id.ToString("X4") : g.Func(id) ?? "_func_" + id.ToString("X4");
        /// <summary>Token (field / function / script) name from the published table, or _id_ with the id.</summary>
        public static string TokenName(int id) => TokenName(Ghosts, id);
        public static string TokenName(Dialect g, int id) { var n = g.Token(id); return string.IsNullOrEmpty(n) ? "_id_" + id.ToString("X4") : n; }

        /// <summary>A readable listing of a disassembled script (what the editor shows until the decompiler exists).</summary>
        public static string Listing(string scriptName, List<GscFunction> funcs, string game = "Call of Duty: Ghosts")
        {
            var sb = new StringBuilder();
            sb.Append("// ").Append(scriptName).Append(" - a compiled ").Append(game).Append(" script, shown as its instructions (read-only).\r\n");
            sb.Append("// Every function below decodes to exactly its stored size (the instructions, as stored).\r\n");
            sb.Append("// Names: ids such as _id_6101 / _func_0106 are names the retail game keeps only as numbers.\r\n\r\n");
            foreach (var f in funcs)
            {
                sb.Append(f.Name).Append("()  // ").Append(f.Size).Append(" bytes\r\n{\r\n");
                foreach (var op in f.Ops)
                {
                    sb.Append("    ").Append(op.Offset.ToString("X4")).Append("  ").Append(op.Name);
                    if (op.File != null) sb.Append(' ').Append(op.File).Append("::");
                    if (op.Text != null) sb.Append(op.File != null ? "" : " ").Append(op.Name == "GetString" || op.Name == "GetIString" ? Quote(op.Text) : op.Text);
                    if (op.Vector != null) sb.Append(" (").Append(string.Join(", ", Array.ConvertAll(op.Vector, v => v.ToString("0.###", CultureInfo.InvariantCulture)))).Append(')');
                    else if (op.Name == "GetFloat") sb.Append(' ').Append(op.Float.ToString("0.#####", CultureInfo.InvariantCulture));
                    else if (op.Text == null && op.File == null && op.Size > 1 && op.Target < 0 && op.Cases == null) sb.Append(' ').Append(op.Value);
                    if (op.Target >= 0) sb.Append(" -> ").Append(op.Target.ToString("X4"));
                    if (op.Cases != null) foreach (var c in op.Cases) sb.Append("  [").Append(c.Case).Append(" -> ").Append(c.Target.ToString("X4")).Append(']');
                    sb.Append("\r\n");
                }
                sb.Append("}\r\n\r\n");
            }
            return sb.ToString();
        }

        private sealed class Data
        {
            private readonly byte[] _b; public int Pos; private readonly Dialect _g;
            public Data(byte[] b, Dialect g) { _b = b; _g = g; }
            public bool More => Pos < _b.Length;
            public uint U32() { Need(4); uint v = (uint)(_b[Pos] << 24 | _b[Pos + 1] << 16 | _b[Pos + 2] << 8 | _b[Pos + 3]); Pos += 4; return v; }
            public int U16() { Need(2); int v = _b[Pos] << 8 | _b[Pos + 1]; Pos += 2; return v; }
            public string Str()
            {
                int e = Array.IndexOf(_b, (byte)0, Pos);
                if (e < 0) throw new InvalidDataException("A text in the data section is not closed.");
                string s;
                if (e > Pos && (_b[Pos] & 0xC0) == 0x80)
                {
                    var sb = new StringBuilder("_encstr_");
                    for (int i = Pos; i < e; i++) sb.Append(_b[i].ToString("X2"));
                    s = sb.ToString();
                }
                else s = Encoding.GetEncoding(1252).GetString(_b, Pos, e - Pos);
                Pos = e + 1;
                return s;
            }
            /// <summary>u16 id; 0 = a text follows.</summary>
            public string IdOrStr(string prefix) { int id = U16(); return id == 0 ? Str() : _g.Token(id) ?? prefix + id.ToString("X4"); }   // hex, like every other id name, so the compiler reads it back
            private void Need(int n) { if (Pos + n > _b.Length) throw new InvalidDataException("The data section ends early."); }
        }

        /// <summary>Decodes a whole compiled script. Throws InvalidDataException with the reason when the bytes do not fit.</summary>
        public static List<GscFunction> Disassemble(byte[] data, byte[] code) => Disassemble(data, code, Ghosts);

        public static List<GscFunction> Disassemble(byte[] data, byte[] code, Dialect g)
        {
            var funcs = new List<GscFunction>();
            var d = new Data(data, g);
            int pc = 1;                                       // byte 0 of the bytecode is not used
            string tree = null;                               // an animtree named once: its later uses in the script carry "" (measured)
            while (d.More && pc < code.Length)
            {
                var f = new GscFunction { DataOffset = d.Pos, Size = (int)d.U32() };
                int nameId = d.U16();
                f.Name = nameId == 0 ? d.Str() : TokenName(g, nameId);
                f.Offset = pc;
                int end = pc + f.Size;
                if (f.Size <= 0 || end > code.Length) throw new InvalidDataException(f.Name + ": size " + f.Size + " runs past the bytecode.");
                while (pc < end)
                {
                    int operandData = d.Pos;
                    var op = Decode(code, ref pc, d, g);
                    if (op.Name == "GetAnimation" || op.Name == "GetAnimTree")
                    {
                        string stored = op.Name == "GetAnimation" ? op.File : op.Text;
                        string resolved = stored.Length == 0 ? tree ?? "" : stored;
                        if (f.FirstTree == null)
                        {
                            f.FirstTree = resolved;
                            f.InheritsTree = stored.Length == 0;
                            f.FirstTreeDataOffset = operandData;
                        }
                        tree = f.LastTree = resolved;
                        if (op.Name == "GetAnimation") op.File = resolved;
                        else op.Text = resolved;
                    }
                    f.Ops.Add(op);
                }
                if (pc != end) throw new InvalidDataException(f.Name + ": the last instruction runs " + (pc - end) + " bytes past the function's end.");
                f.DataEnd = d.Pos;
                funcs.Add(f);
            }
            if (d.More) throw new InvalidDataException("The data section has " + (data.Length - d.Pos) + " bytes nothing used.");
            if (pc != code.Length) throw new InvalidDataException("The bytecode has " + (code.Length - pc) + " bytes after the last function.");
            return funcs;
        }

        /// <summary>Copies a function at a new script offset, keeping its instructions and fixing addresses and vector alignment.</summary>
        internal static bool TryRelocate(GscFunction function, byte[] code, Dialect dialect, int start,
            out List<byte> bytes, out List<(int At, int Target)> calls)
        {
            bytes = new List<byte>(function.Size);
            calls = new List<(int, int)>();
            var offsets = new Dictionary<int, int>(function.Ops.Count + 1);
            foreach (var op in function.Ops)
            {
                int at = bytes.Count;
                offsets.Add(op.Offset, at);
                if (dialect.Ops[op.Code].Kind == K.Vector && ((start + at) & 3) != (op.Offset & 3))
                {
                    bytes.Add(op.Code);
                    while (((start + bytes.Count) & 3) != 0) bytes.Add(0);
                    bytes.AddRange(new ArraySegment<byte>(code, (op.Offset + 4) & ~3, 12));
                }
                else bytes.AddRange(new ArraySegment<byte>(code, op.Offset, op.Size));
            }
            offsets.Add(function.Offset + function.Size, bytes.Count);

            foreach (var op in function.Ops)
            {
                int at = offsets[op.Offset];
                var kind = dialect.Ops[op.Code].Kind;
                switch (kind)
                {
                    case K.Local:
                    case K.LocalThread:
                        calls.Add((start + at, op.Target));
                        break;
                    case K.EndSwitch:
                        for (int i = 0; i < op.Cases.Count; i++)
                        {
                            int operand = at + 7 + i * 7;
                            if (!offsets.TryGetValue(op.Cases[i].Target, out int destination)) return false;
                            int delta = destination - operand;
                            if (delta < -0x200000 || delta > 0x1FFFFF) return false;
                            WriteOperand(bytes, operand, 3, (delta << 2) | (bytes[operand + 2] & 3));
                        }
                        break;
                    case K.JumpI16:
                    case K.JumpBack:
                    case K.JumpI32:
                    case K.Switch:
                        if (!offsets.TryGetValue(op.Target, out int target)) return false;
                        if (kind == K.JumpI16)
                        {
                            int delta = target - (at + 3);
                            if (delta < short.MinValue || delta > short.MaxValue) return false;
                            WriteOperand(bytes, at + 1, 2, delta);
                        }
                        else if (kind == K.JumpBack)
                        {
                            int delta = at + 3 - target;
                            if (delta < 0 || delta > ushort.MaxValue) return false;
                            WriteOperand(bytes, at + 1, 2, delta);
                        }
                        else WriteOperand(bytes, at + 1, 4, target - at - (kind == K.Switch ? 4 : 5));
                        break;
                }
            }
            return true;
        }

        private static void WriteOperand(List<byte> bytes, int at, int size, int value)
        {
            for (int i = size - 1; i >= 0; i--)
            {
                bytes[at + i] = (byte)value;
                value >>= 8;
            }
        }

        private static GscOp Decode(byte[] c, ref int pc, Data d, Dialect g)
        {
            int p = pc, at = pc;
            byte code = c[p++];
            if (!g.Ops.TryGetValue(code, out var info)) throw new InvalidDataException("Unknown opcode 0x" + code.ToString("X2") + " at 0x" + at.ToString("X"));
            var op = new GscOp { Offset = at, Code = code, Name = info.Name };
            int U8() { Need(c, p, 1); return c[p++]; }
            int U16() { Need(c, p, 2); int v = c[p] << 8 | c[p + 1]; p += 2; return v; }
            int I32() { Need(c, p, 4); int v = c[p] << 24 | c[p + 1] << 16 | c[p + 2] << 8 | c[p + 3]; p += 4; return v; }
            int Off24() { Need(c, p, 3); int v = c[p] << 16 | c[p + 1] << 8 | c[p + 2]; p += 3; if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000); return v >> 2; }
            switch (info.Kind)
            {
                case K.None: break;
                case K.U8: op.Value = U8(); break;
                case K.U16: op.Value = U16(); break;
                case K.Builtin: op.Value = U16(); op.Text = BuiltinName(g, op.Name, (int)op.Value); break;
                case K.BuiltinArgc: op.Flag = U8(); op.Value = U16(); op.Text = BuiltinName(g, op.Name, (int)op.Value); break;
                case K.Field:
                    {
                        int id = U16(); op.Value = id;
                        if (id <= g.MaxStringId) op.Text = TokenName(g, id);
                        else { int s = d.U16(); op.Text = s == 0 ? d.Str() : TokenName(g, s); }
                        break;
                    }
                case K.JumpI16: { int v = (short)U16(); op.Target = at + 3 + v; break; }
                case K.JumpBack: { int v = U16(); op.Target = at + 3 - v; break; }
                case K.JumpI32: { int v = I32(); op.Target = at + 5 + v; break; }
                case K.Switch: { int v = I32(); op.Target = at + 4 + v; break; }
                case K.EndSwitch:
                    {
                        int n = U16(); op.Cases = new List<(string, int)>();
                        for (int i = 0; i < n; i++)
                        {
                            int entry = p;
                            uint data = (uint)I32();
                            int off = Off24();
                            int target = entry + 4 + off;
                            // as MW3's loader reads it (default_mp.xex): below 0x10000 the entry is a text (the default, 0, carries "\x01"),
                            // otherwise a number stored as (value + 0x800000) & 0xFFFFFF
                            if (data == 0) { d.Str(); op.Cases.Add(("default", target)); }
                            else if (data < 0x10000) op.Cases.Add((Quote(d.Str()), target));
                            else op.Cases.Add((((int)(data & 0xFFFFFF) - 0x800000).ToString(CultureInfo.InvariantCulture), target));
                        }
                        break;
                    }
                case K.Int32: op.Value = I32(); break;
                case K.Float: { int v = I32(); op.Float = BitConverter.ToSingle(BitConverter.GetBytes(v), 0); break; }
                case K.Vector:
                    {
                        while ((p & 3) != 0) p++;              // floats start on a 4-byte boundary of the bytecode
                        op.Vector = new double[3];
                        for (int i = 0; i < 3; i++) { int v = I32(); op.Vector[i] = BitConverter.ToSingle(BitConverter.GetBytes(v), 0); }
                        break;
                    }
                case K.Str: p += 2; Need(c, p, 0); op.Text = d.Str(); break;
                case K.AnimTree: p += 1; Need(c, p, 0); op.Text = d.Str(); break;
                case K.Anim: p += 4; Need(c, p, 0); op.File = d.Str(); op.Text = d.Str(); break;
                case K.Far: p += 3; Need(c, p, 0); op.File = d.IdOrStr("_file_"); op.Text = d.IdOrStr("_id_"); break;
                case K.FarThread: p += 3; Need(c, p, 0); op.File = d.IdOrStr("_file_"); op.Text = d.IdOrStr("_id_"); op.Flag = U8(); break;
                case K.Local: { int v = Off24(); op.Target = at + 1 + v; break; }
                case K.LocalThread: { int v = Off24(); op.Target = at + 1 + v; op.Flag = U8(); break; }
                case K.Bad: throw new InvalidDataException("Opcode 0x" + code.ToString("X2") + " (" + info.Name + ") has no known size.");
            }
            op.Size = p - at;
            pc = p;
            return op;
        }

        /// <summary>A text as a GSC string literal (quotes and backslashes escaped).</summary>
        internal static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"")
            .Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t") + "\"";

        private static void Need(byte[] c, int pc, int n) { if (pc + n > c.Length) throw new InvalidDataException("An instruction runs past the end of the bytecode."); }
    }
}
