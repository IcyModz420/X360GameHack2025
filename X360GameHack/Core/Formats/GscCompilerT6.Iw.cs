using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace X360GameHack.Core.Formats
{
    /// <summary>
    /// GSC source -> a Ghosts (IW6) or Modern Warfare 3 (IW5) Xbox 360 compiled script, our own compiler sharing the parser of the
    /// Black Ops II one. Output = the data section (per function u32 code size, u16 name id or 0 + text, then the texts and ids its
    /// instructions use, in order) and the bytecode (byte 0 unused, functions back to back), with the operand layouts GscIw6 proves on
    /// every script. Encodings measured on his MW3 copy: notify marked with voidCodepos; a field the id table lacks = 0xFFFF in the code
    /// and 0 + text in the data; constant vectors stored whole (GetVector, zero padding to 4); zero-argument non-method script calls are
    /// the ...Call2 forms with no PreScriptCall; waittillmatch carries how many values it matches and is followed by waittillmatch2 and
    /// clearparams; a local's "x = undefined;" stores GetUndefined (ClearLocalVariableFieldCached is foreach's own); an animtree name is written
    /// once and "" for its later uses. Local variables are placed, made and removed the way the original does (see "variable scopes").
    /// </summary>
    public static partial class GscCompilerT6
    {
        public sealed class IwScript { public byte[] Data, Code; internal bool Unchanged; }

        /// <summary>Compiles GSC source for Ghosts or MW3 (<paramref name="dialect"/> = GscIw6.Ghosts / GscIw6.Mw3).
        /// <paramref name="functionsOf"/> gives the function names of another script ("maps/_utility"), or null when it is not known:
        /// it is what lets "#include" work - a call to a function of an included script becomes a call to path::function, as the
        /// original compiler does. Without it, a script with #include lines is refused.
        /// When editing an existing script, <paramref name="original"/> preserves its switch table order for unchanged case sets.</summary>
        public static IwScript CompileIw(string source, GscIw6.Dialect dialect, Func<string, ICollection<string>> functionsOf = null,
            IReadOnlyList<GscFunction> original = null)
            => CompileIw(source, dialect, functionsOf, original, null, null);

        internal static IwScript CompileIw(string source, GscIw6.Dialect dialect, Func<string, ICollection<string>> functionsOf,
            IReadOnlyList<GscFunction> original, byte[] originalData, byte[] originalCode)
        {
            var script = new Parser(Lex(source)).ParseScript();
            if (script.Funcs.Count == 0) throw new GscCompileException(1, "the script has no functions");
            var dup = script.Funcs.GroupBy(f => f.Name).FirstOrDefault(g => g.Count() > 1);
            if (dup != null) throw new GscCompileException(dup.Skip(1).First().Line, "function " + dup.Key + " is written twice");
            var included = new List<(string Path, ICollection<string> Funcs)>();
            foreach (var inc in script.Includes)
            {
                var fs = functionsOf?.Invoke(inc);
                if (fs == null) throw new GscCompileException(1, functionsOf == null ? "#include needs the other scripts of the game (call other scripts as path::function instead)" : "the included script " + inc.Replace('/', '\\') + " was not found among this game's scripts");
                included.Add((inc, new HashSet<string>(fs, StringComparer.OrdinalIgnoreCase)));   // names are matched as the lexer gives them: lower case
            }
            var g = new GenIw(dialect, script, included, original, source, originalData, originalCode);
            return g.Run();
        }

        private sealed class IwNames
        {
            public readonly Dictionary<string, int> Token = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), Func = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), Meth = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            public readonly Dictionary<string, byte> Op = new Dictionary<string, byte>();
            public IwNames(GscIw6.Dialect d)
            {
                for (int id = 1; id <= 0xFFFF; id++)
                {
                    // the source's names arrive in lower case (the lexer, as the original compiler: no field operand of MW3 / Ghosts has a
                    // capital); where the table spells a name two ways (suppressionTime / suppressiontime, aiSpread, playerSpread - other
                    // ids!) the scripts use the lower-case one, so that one wins
                    Add(Token, d.Token(id), id, d.Token);
                    // built-in methods are numbered from 0x8000 in the IW games
                    Add(Func, d.Func(id), id, d.Func);
                    Add(Meth, d.Meth(id), id, d.Meth);
                }
                foreach (var kv in d.Ops) Op[kv.Value.Name] = kv.Key;
            }

            private static void Add(Dictionary<string, int> map, string name, int id, Func<int, string> nameOf)
            {
                if (string.IsNullOrEmpty(name)) return;
                if (!map.TryGetValue(name, out int had)) { map[name] = id; return; }
                string before = nameOf(had);
                if (name == name.ToLowerInvariant() && before != before.ToLowerInvariant()) map[name] = id;   // the lower-case spelling's id
            }
        }

        private static readonly Dictionary<GscIw6.Dialect, IwNames> _iwNames = new Dictionary<GscIw6.Dialect, IwNames>();
        private static IwNames NamesFor(GscIw6.Dialect d) { lock (_iwNames) { if (!_iwNames.TryGetValue(d, out var n)) _iwNames[d] = n = new IwNames(d); return n; } }

        private sealed class GenIw
        {
            private readonly GscIw6.Dialect _d; private readonly IwNames _n; private readonly Script _script;
            private readonly List<byte> _code = new List<byte> { 0 };          // byte 0 of the bytecode is not used
            private readonly List<byte> _data = new List<byte>();
            private List<byte> _fdata;                                         // this function's data items, in instruction order
            private readonly Dictionary<string, int> _funcAt = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            private readonly List<(int At, string Func, int Line)> _localRefs = new List<(int, string, int)>();   // Off24 to patch
            private List<string> _locals;
            private readonly Stack<(List<int> Breaks, List<int> Continues, int ContinueTo, int Depth)> _loops = new Stack<(List<int>, List<int>, int, int)>();   // Depth: variables at the head
            private readonly Stack<(List<int> Breaks, int Depth)> _breakOnly = new Stack<(List<int>, int)>();
            private readonly Stack<bool> _breakTargets = new Stack<bool>();
            private string _tree, _lastTree;   // _lastTree: the animtree name last written to the data section (later uses of it write "")
            private readonly List<(string Path, ICollection<string> Funcs)> _included;
            private readonly Dictionary<string, GscFunction> _originalFunctions;
            private readonly Dictionary<int, string> _originalNames;
            private readonly string _source;
            private readonly byte[] _originalData, _originalCode;
            private readonly bool _canReuseUnchanged;
            private GscFunction _originalFunction;

            public GenIw(GscIw6.Dialect d, Script s, List<(string Path, ICollection<string> Funcs)> included,
                IReadOnlyList<GscFunction> original, string source, byte[] originalData, byte[] originalCode)
            {
                _d = d; _n = NamesFor(d); _script = s; _included = included;
                _originalFunctions = new Dictionary<string, GscFunction>(StringComparer.OrdinalIgnoreCase);
                if (original != null)
                    foreach (var function in original)
                        if (!_originalFunctions.ContainsKey(function.Name)) _originalFunctions.Add(function.Name, function);

                // Reusing bytecode is safe while name resolution is unchanged. A new local function or an include
                // can supersede an existing call even inside a function whose source text did not change.
                if (originalData != null && originalCode != null)
                {
                    _originalNames = original.ToDictionary(f => f.Offset, f => f.Name);
                    _source = source;
                    _originalData = originalData;
                    _originalCode = originalCode;
                    _code[0] = originalCode[0];
                    _canReuseUnchanged = included.Count == 0 && _originalFunctions.Count == original.Count
                        && s.Funcs.Count == original.Count && s.Funcs.All(f => _originalFunctions.ContainsKey(f.Name));
                }
            }

            /// <summary>The included script that has the function, or null.</summary>
            private string IncludedPath(string func)
            {
                foreach (var (path, fs) in _included) if (fs.Contains(func)) return path;
                return null;
            }

            /// <summary>The animtree operand: the name when it differs from the one last written in this script, else "" (measured on
            /// every GetAnimation / GetAnimTree of his MW3 and Ghosts copies: the game keeps using the last named tree).</summary>
            private void DTree(string tree)
            {
                if (tree == _lastTree) { DStr(""); return; }
                DStr(tree); _lastTree = tree;
            }

            private int Pos => _code.Count;
            private void B(int v) => _code.Add((byte)v);
            private void U16(int v) { B(v >> 8); B(v); }
            private void U32(uint v) { B((int)(v >> 24)); B((int)(v >> 16)); B((int)(v >> 8)); B((int)v); }
            private void Op(string name, int line = 0)
            {
                if (!_n.Op.TryGetValue(name, out byte c)) throw new GscCompileException(line, _d.Game + " has no " + name + " instruction");
                B(c);
            }
            private void DStr(string s)
            {
                if (s.StartsWith("_encstr_", StringComparison.Ordinal) && s.Length > 8 && (s.Length - 8) % 2 == 0)
                {
                    for (int k = 8; k < s.Length; k += 2) _fdata.Add(byte.Parse(s.Substring(k, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                }
                else _fdata.AddRange(Encoding.GetEncoding(1252).GetBytes(s));
                _fdata.Add(0);
            }
            private void DU16(int v) { _fdata.Add((byte)(v >> 8)); _fdata.Add((byte)v); }

            /// <summary>The id of a token name ("_id_XXXX" / "_file_XXXX" read back as the number), or -1.</summary>
            private int TokenId(string name)
            {
                if (TryHexName(name, "_id_", out int id) || TryHexName(name, "_file_", out id)) return id;
                return _n.Token.TryGetValue(name, out id) ? id : -1;
            }
            private static bool TryHexName(string s, string prefix, out int id)
            {
                id = 0;
                return s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && s.Length > prefix.Length && int.TryParse(s.Substring(prefix.Length), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id) && id > 0 && id <= 0xFFFF;
            }
            /// <summary>u16 id, or 0 and the text (data section).</summary>
            private void DIdOrStr(string name) { int id = TokenId(name); if (id > 0) DU16(id); else { DU16(0); DStr(name); } }

            public IwScript Run()
            {
                // where every function starts is only known as they are written: local calls are patched at the end
                foreach (var f in _script.Funcs)
                {
                    _fdata = new List<byte>();
                    int start = Pos;
                    _funcAt[f.Name] = start;
                    _originalFunctions.TryGetValue(f.Name, out _originalFunction);
                    if (TryEmitOriginalFunction(f)) continue;
                    if (f.KeepOriginal)
                        throw new GscCompileException(f.Line, "cannot keep " + f.Name + " from this script's original bytecode");
                    Function(f);
                    int size = Pos - start;
                    _data.Add((byte)(size >> 24)); _data.Add((byte)(size >> 16)); _data.Add((byte)(size >> 8)); _data.Add((byte)size);
                    int nameId = TokenId(f.Name);
                    if (nameId > 0) { _data.Add((byte)(nameId >> 8)); _data.Add((byte)nameId); }
                    else { _data.Add(0); _data.Add(0); _data.AddRange(Encoding.GetEncoding(1252).GetBytes(f.Name)); _data.Add(0); }
                    _data.AddRange(_fdata);
                }
                foreach (var (at, fn, line) in _localRefs)
                {
                    if (!_funcAt.TryGetValue(fn, out int target)) throw new GscCompileException(line, "function " + fn + " is not in this script (another script's function is called as path::" + fn + ")");
                    int delta = target - (at + 1);   // Off24: target = at + 1 + (stored >> 2)
                    if (delta < -0x200000 || delta > 0x1FFFFF)
                        throw new GscCompileException(line, "function " + fn + " is too far away for a local call");
                    int v = (delta << 2) | (_code[at + 3] & 3);
                    _code[at + 1] = (byte)(v >> 16); _code[at + 2] = (byte)(v >> 8); _code[at + 3] = (byte)v;
                }
                return new IwScript
                {
                    Data = _data.ToArray(),
                    Code = _code.ToArray(),
                    Unchanged = _originalCode != null && _code.SequenceEqual(_originalCode) && _data.SequenceEqual(_originalData)
                };
            }

            private bool TryEmitOriginalFunction(Func function)
            {
                if (_originalNames == null || _originalFunction == null) return false;
                var original = _originalFunction;
                if (!function.KeepOriginal)
                {
                    if (!_canReuseUnchanged || (original.FirstTree != null && function.Tree != original.FirstTree)) return false;
                    string body = GscIw6Decompiler.TryFunctionSource(original, _originalNames, false, out _);
                    if (!MatchesFunctionText(_source, function, body)) return false;
                }

                // An empty tree operand means the script's last named tree. Spell out the original name when
                // an earlier edit changed that context.
                bool restoreTree = original.InheritsTree && (_lastTree ?? "") != original.FirstTree;
                if (restoreTree && original.FirstTree.Length == 0) return false;

                if (!GscIw6.TryRelocate(original, _originalCode, _d, Pos, out var bytes, out var calls)
                    || calls.Any(call => !_originalNames.ContainsKey(call.Target))) return false;

                _code.AddRange(bytes);
                foreach (var call in calls) _localRefs.Add((call.At, _originalNames[call.Target], function.Line));
                int size = bytes.Count;
                _data.Add((byte)(size >> 24)); _data.Add((byte)(size >> 16)); _data.Add((byte)(size >> 8)); _data.Add((byte)size);
                int dataStart = original.DataOffset + 4;
                if (restoreTree)
                {
                    _data.AddRange(new ArraySegment<byte>(_originalData, dataStart, original.FirstTreeDataOffset - dataStart));
                    DStr(original.FirstTree);
                    _data.AddRange(_fdata);
                    dataStart = original.FirstTreeDataOffset + 1;
                }
                _data.AddRange(new ArraySegment<byte>(_originalData, dataStart, original.DataEnd - dataStart));
                if (original.LastTree != null) _lastTree = original.LastTree;
                return true;
            }

            private void Function(Func f)
            {
                _tree = f.Tree;
                _locals = new List<string>(f.Params);
                foreach (var p in f.Params) if (Parser.IsReserved(p)) throw new GscCompileException(f.Line, p + " cannot be a parameter name");
                for (int k = 0; k < f.Params.Count; k++) { Op("SafeCreateVariableFieldCached"); B(k); }
                Op("checkclearparams");
                Analyze(f);
                EmitList(f.Body.Body, _root, true);
                Op("End");
            }

            private List<int> OriginalSwitchOrder(SSwitch statement)
            {
                if (_originalFunction == null) return null;
                var labels = new Dictionary<string, int>(StringComparer.Ordinal);
                for (int i = 0; i < statement.Cases.Count; i++)
                {
                    var entry = statement.Cases[i];
                    string label;
                    if (entry.Default) label = "default";
                    else if (entry.Label is EStr text && !text.Localized) label = GscIw6.Quote(text.V);
                    else if (entry.Label is EInt number) label = number.V.ToString(CultureInfo.InvariantCulture);
                    else return null;
                    if (labels.ContainsKey(label)) return null;
                    labels.Add(label, i);
                }
                List<int> order = null;
                foreach (var op in _originalFunction.Ops)
                {
                    if (op.Cases == null || op.Cases.Count != labels.Count || !op.Cases.All(c => labels.ContainsKey(c.Case))) continue;
                    var candidate = op.Cases.Select(c => labels[c.Case]).ToList();
                    if (candidate.Distinct().Count() != labels.Count) continue;
                    if (candidate.Count > 0 && labels.TryGetValue("default", out int fallback) && candidate[candidate.Count - 1] != fallback) continue;
                    if (order != null && !order.SequenceEqual(candidate)) return null;
                    order = candidate;
                }
                return order;
            }

            // ---------------------------------------------------------------- variable scopes
            // What the original compiler does, measured on his MW3 copy (MW2's plain-text scripts compiled and compared with MW3's
            // compiled ones, and every MW3 script decompiled and compiled back):
            //  - the function body and the body of each if / else are scopes; loops, switches and bare { } are not;
            //  - a variable belongs to the innermost scope holding every mention of it, and lives on the stack from its first mention
            //    in that scope until the scope ends (RemoveLocalVariables N there, unless the scope ends in return);
            //  - a scope from which a break / continue leaves (towards a loop or switch outside it) cannot own variables - a jump
            //    must not leave them behind - so they belong to the scope around it;
            //  - variables of a scope get their stack places in order of first mention (a foreach: the array copy, the value, then
            //    the key); the one first mentioned by a statement directly in the scope "x = value;" is created by that store
            //    (SetNewLocalVariableFieldCached0), any other one right before the statement that first mentions it
            //    (CreateLocalVariable) - before a loop's first test, as a loop body is no scope of its own;
            //  - waittill creates its new variables between the waittill and their stores.

            private sealed class Scope
            {
                public Scope Parent; public int Depth;
                public readonly List<Inst> Own = new List<Inst>();          // its own variables (made and removed by it)
                public readonly Dictionary<string, Inst> All = new Dictionary<string, Inst>(StringComparer.Ordinal);   // every one it ever had, by name
                public readonly List<string> Shared = new List<string>();   // an if part: variables of the scope around it this part makes (see EmitIfElse)
                public readonly Dictionary<string, Stmt> FirstIn = new Dictionary<string, Stmt>(StringComparer.Ordinal);  // statement directly in it that first mentions one
                public List<string> Order;                                   // what it makes, in stack order: Shared, then its own
                public int Made;                                             // how many of Order exist now
            }

            /// <summary>One variable: a name in a scope (two sibling blocks storing "x" have one each - measured).</summary>
            private sealed class Inst
            {
                public string Name; public Scope Owner; public int Seq;     // Seq: when it was placed (first stored)
                public Inst Into;                                           // merged into another one (an if / loop / switch merge)
                public readonly List<(int Seq, List<(Scope S, Stmt Top)> Chain)> Mentions = new List<(int, List<(Scope, Stmt)>)>();
                public Inst Final { get { var i = this; while (i.Into != null) i = i.Into; return i; } }
            }

            private sealed class Frame
            {
                public readonly Scope S; public readonly Dictionary<string, Inst> Visible; public Stmt Top;
                public Frame(Scope s, Dictionary<string, Inst> visible) { S = s; Visible = new Dictionary<string, Inst>(visible, StringComparer.Ordinal); }
            }

            /// <summary>A loop or switch being walked: the variables there are at each continue / break.</summary>
            private sealed class Breakable
            {
                public bool Loop; public int BodyFrame = -1;   // the loop body's place in the frame stack
                // Continues: "if ( a ) continue;" / continue right in the body (every one must have it); Soft: a continue in a block (one is enough)
                public readonly List<Dictionary<string, Inst>> Continues = new List<Dictionary<string, Inst>>(), Soft = new List<Dictionary<string, Inst>>(), Breaks = new List<Dictionary<string, Inst>>();
            }

            /// <summary>The innermost loop, when the statement being walked is directly in its body.</summary>
            private Breakable AtLoopBodyTop()
            {
                for (int k = _breakables.Count - 1; k >= 0; k--) if (_breakables[k].Loop) return _breakables[k].BodyFrame == _frames.Count - 1 ? _breakables[k] : null;
                return null;
            }

            /// <summary>True when a continue in the statement leaves it (one inside a loop of its own goes to that loop).</summary>
            private static bool EndsInContinue(Stmt s)
            {
                switch (s)
                {
                    case null: return false;
                    case SContinue _: return true;
                    case SBlock b: return !b.Dev && b.Body.Any(EndsInContinue);
                    case SIf i: return EndsInContinue(i.Then) || EndsInContinue(i.Else);
                    case SSwitch sw: return sw.Cases.Any(c => c.Body.Any(EndsInContinue));
                }
                return false;   // loops: their continues are their own
            }

            /// <summary>A part ending in continue keeps nothing of its own: its variables go to the scope around it (measured: they are made
            /// before the loop, not removed before the jump).</summary>
            private void HandUp(Frame part, Frame parent)
            {
                foreach (var inst in part.S.Own.Where(x => x.Into == null && x.Owner == part.S).ToList())
                {
                    inst.Owner = parent.S; part.S.Own.Remove(inst); parent.S.Own.Add(inst); parent.S.All[inst.Name] = inst;
                    if (!parent.Visible.ContainsKey(inst.Name)) parent.Visible[inst.Name] = inst;
                }
            }

            private Scope _root;
            private readonly Dictionary<Stmt, Scope> _scopeOf = new Dictionary<Stmt, Scope>();   // then / else part, loop body, case -> its scope
            private readonly Dictionary<SSwitch, List<Scope>> _caseScopes = new Dictionary<SSwitch, List<Scope>>();
            private readonly Dictionary<SIf, List<string>> _sharedOf = new Dictionary<SIf, List<string>>();
            private readonly Dictionary<string, int> _nameIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            private List<Frame> _frames; private List<Breakable> _breakables; private HashSet<string> _params; private int _seq;
            private List<(string Name, int Seq, List<(Scope S, Stmt Top)> Chain)> _reads;
            private List<Inst> _insts;

            private Frame Cur => _frames[_frames.Count - 1];
            private List<(Scope S, Stmt Top)> Chain() => _frames.Select(f => (f.S, f.Top)).ToList();

            private Dictionary<Stmt, List<string>> _loopPublic; private bool _secondPass;

            /// <summary>
            /// Two walks, as the original analyses a loop twice: the first finds which variables each loop hands to the scope around it;
            /// the second has those already there when the loop starts, so a store to one inside the loop that comes before the store that
            /// made it a loop variable (an inner block reached first) is the same variable (measured: ac130_weapon_zoom has three such).
            /// </summary>
            private void Analyze(Func f)
            {
                _loopPublic = new Dictionary<Stmt, List<string>>();
                _secondPass = false;
                Walk1(f);
                var firstSeq = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var i in _insts) if (!firstSeq.TryGetValue(i.Name, out int s) || s > i.Seq) firstSeq[i.Name] = i.Seq;
                foreach (var r in _reads) if (!firstSeq.ContainsKey(r.Name)) firstSeq[r.Name] = r.Seq;   // only read: numbered where first read
                _secondPass = true;
                Walk1(f);
                Finish(f, firstSeq);
            }

            private void Walk1(Func f)
            {
                _root = new Scope(); _scopeOf.Clear(); _caseScopes.Clear(); _sharedOf.Clear();
                _params = new HashSet<string>(f.Params, StringComparer.Ordinal);
                _frames = new List<Frame> { new Frame(_root, new Dictionary<string, Inst>(StringComparer.Ordinal)) };
                _breakables = new List<Breakable>(); _reads = new List<(string, int, List<(Scope, Stmt)>)>(); _insts = new List<Inst>(); _seq = 0;
                WalkList(f.Body.Body);
            }

            private void Finish(Func f, Dictionary<string, int> firstSeq)
            {
                _nameIndex.Clear();
                // reads of a variable not placed yet where they are (it is stored later: in a loop, or further down its block): the one
                // of that name in the nearest scope around them; none at all - a variable that is only read (undefined): one of its own
                foreach (var (name, seq, chain) in _reads)
                {
                    Inst found = null;
                    for (int k = chain.Count - 1; k >= 0 && found == null; k--) if (chain[k].S.All.TryGetValue(name, out var i)) found = i;
                    if (found == null) found = Place(name, chain[chain.Count - 1].S, seq);
                    found.Mentions.Add((seq, chain));
                }
                // where each one is first mentioned, in the scope that makes it (its final owner, and each if part that shares it)
                var first = new Dictionary<(Scope, string), (int Seq, Stmt Top)>();
                foreach (var inst in _insts)
                {
                    var makers = new List<Scope>();
                    for (var x = inst; x != null; x = x.Into) if (x.Into == null || x.Owner.Shared.Contains(x.Name)) makers.Add(x.Owner);
                    foreach (var (seq, chain) in inst.Mentions)
                        foreach (var (s, top) in chain)
                            if (top != null && makers.Contains(s) && (!first.TryGetValue((s, inst.Name), out var had) || had.Seq > seq)) first[(s, inst.Name)] = (seq, top);
                }
                foreach (var kv in first) kv.Key.Item1.FirstIn[kv.Key.Item2] = kv.Value.Top;
                foreach (var sc in _scopeOf.Values.Append(_root).Concat(_caseScopes.Values.SelectMany(x => x)).Distinct())
                    sc.Order = sc.Shared.Concat(sc.Own.Where(x => x.Into == null).OrderBy(x => x.Seq).Select(x => x.Name)).ToList();
                // the operand of CreateLocalVariable / SetNewLocalVariableFieldCached0 numbers the function's variable names, in the order
                // they were first placed in the first walk (parameters first) - not the stack place (measured)
                int n = 0;
                foreach (var p in f.Params) _nameIndex[p] = n++;
                foreach (var name in _insts.Select(x => x.Name).Distinct().OrderBy(x => firstSeq.TryGetValue(x, out int s) ? s : int.MaxValue))
                    if (!_nameIndex.ContainsKey(name)) _nameIndex[name] = n++;
            }

            private Inst Place(string name, Scope s, int seq)
            {
                var inst = new Inst { Name = name, Owner = s, Seq = seq };
                s.Own.Add(inst); s.All[name] = inst; _insts.Add(inst);
                return inst;
            }

            private void Mention(string n, bool store = false)
            {
                if (Parser.IsReserved(n) || _params.Contains(n)) return;
                int seq = _seq++;
                var f = Cur;
                if (f.Visible.TryGetValue(n, out var inst)) { inst = inst.Final; f.Visible[n] = inst; inst.Mentions.Add((seq, Chain())); return; }
                if (!store) { _reads.Add((n, seq, Chain())); return; }   // a read before any store: resolved at the end
                inst = Place(n, f.S, seq);
                f.Visible[n] = inst;
                inst.Mentions.Add((seq, Chain()));
            }

            /// <summary>The target of a store: "x = ...", "x[ i ] = ..." (makes the array) and ++ / -- place x; "x.f = ..." only reads x.</summary>
            private void WalkTarget(Expr t)
            {
                switch (t)
                {
                    case EName nm: Mention(nm.Name, true); return;
                    case EIndex ix:
                        {
                            WalkExpr(ix.Index);
                            var e = ix.Obj;
                            while (e is EIndex inner) { WalkExpr(inner.Index); e = inner.Obj; }
                            if (e is EName bn) Mention(bn.Name, true); else WalkExpr(e);
                            return;
                        }
                }
                WalkExpr(t);
            }

            private void WalkExpr(Expr e)
            {
                switch (e)
                {
                    case null: return;
                    case EName nm: Mention(nm.Name); return;
                    case EField fd: WalkExpr(fd.Obj); return;
                    case EIndex ix: WalkExpr(ix.Obj); WalkExpr(ix.Index); return;
                    case ECall c: WalkExpr(c.Obj); WalkExpr(c.Pointer); foreach (var a in c.Args) WalkExpr(a); return;
                    case EBin b: WalkExpr(b.A); WalkExpr(b.B); return;
                    case EUn u: WalkExpr(u.A); return;
                    case EVec v: WalkExpr(v.X); WalkExpr(v.Y); WalkExpr(v.Z); return;
                    case EArrayLit al: foreach (var it in al.Items) WalkExpr(it); return;
                }
            }

            /// <summary>The statements directly in the current scope (a bare { } is no scope; developer blocks are not in IW retail scripts).</summary>
            private void WalkList(List<Stmt> list)
            {
                foreach (var s in list)
                {
                    if (s is SBlock b) { if (!b.Dev) WalkList(b.Body); continue; }
                    Cur.Top = s;
                    WalkStmt(s);
                }
            }

            private static List<Stmt> Statements(Stmt s) => s is SBlock b && !b.Dev ? b.Body : new List<Stmt> { s };

            /// <summary>A child scope: starts with what the scope around it sees; returns its frame as it ends.</summary>
            private Frame WalkChild(Stmt s, Action before = null)
            {
                var sc = new Scope { Parent = Cur.S, Depth = _frames.Count };
                _scopeOf[s] = sc;
                var fr = new Frame(sc, Cur.Visible);
                _frames.Add(fr);
                before?.Invoke();
                WalkList(Statements(s));
                _frames.RemoveAt(_frames.Count - 1);
                return fr;
            }

            private static bool Goes(Stmt s) => !EndsInReturn(s) && !EndsInJump(s);

            /// <summary>
            /// Names every given state has, by its own (non-parent) variables: they become ONE variable of the scope around (made before the
            /// statement, or - an if's parts - inside each part). The original's merge after an if / else, a loop and a switch.
            /// </summary>
            private List<Inst> Merge(List<Dictionary<string, Inst>> states, Scope parent, Func<Inst, bool> below)
            {
                var made = new List<Inst>();
                if (states.Count == 0) return made;
                var names = states[0].Values.Select(x => x.Final).Where(below).OrderBy(x => x.Seq).Select(x => x.Name).Distinct().ToList();
                foreach (var name in names)
                {
                    var parts = new List<Inst>();
                    bool all = true;
                    foreach (var st in states)
                    {
                        if (!st.TryGetValue(name, out var i) || !below(i.Final)) { all = false; break; }
                        if (!parts.Contains(i.Final)) parts.Add(i.Final);
                    }
                    if (!all) continue;
                    var one = new Inst { Name = name, Owner = parent, Seq = parts.Min(x => x.Seq) };
                    parent.Own.Add(one); parent.All[name] = one; _insts.Add(one);
                    foreach (var p in parts) p.Into = one;
                    made.Add(one);
                }
                return made;
            }

            private void WalkStmt(Stmt s)
            {
                switch (s)
                {
                    case null: return;
                    case SBlock b: if (!b.Dev) WalkList(b.Body); return;
                    case SExpr e: WalkExpr(e.Call); return;
                    case SAssign a: WalkExpr(a.Value); WalkTarget(a.Target); return;   // the value runs first
                    case SIncDec d: WalkTarget(d.Target); return;
                    case SIf i:
                        {
                            WalkExpr(i.Cond);
                            var p = Cur;
                            // "if ( a ) continue;" (no braces) right in a loop body: a way back to the loop's head with what is here now - a
                            // variable first stored after it is the body's own (measured: every MW3 loop body keeping variables has one)
                            if (i.Else == null && i.Then is SContinue) AtLoopBodyTop()?.Continues.Add(new Dictionary<string, Inst>(p.Visible));
                            var t = WalkChild(i.Then);
                            if (EndsInContinue(i.Then)) HandUp(t, p);
                            if (i.Else == null) return;   // an if without else hands nothing on
                            var el = WalkChild(i.Else);
                            if (EndsInContinue(i.Else)) HandUp(el, p);
                            // both parts store it (the ones that go on past the if): made inside each part, kept after the if
                            var live = new List<Frame>(); if (Goes(i.Then)) live.Add(t); if (Goes(i.Else)) live.Add(el);
                            var tsc = t.S; var esc = el.S;
                            var shared = Merge(live.Select(x => x.Visible).ToList(), p.S, x => x.Owner == tsc || x.Owner == esc);
                            if (shared.Count == 0) return;
                            foreach (var one in shared)
                            {
                                p.Visible[one.Name] = one;
                                foreach (var part in new[] { t, el })
                                {
                                    if (!part.S.All.TryGetValue(one.Name, out var pi)) continue;
                                    var pf = pi.Final;
                                    if (pf != one && pf.Owner == part.S) { pf.Into = one; pf = one; }   // a part that goes nowhere but has one of the name: the same variable
                                    if (pf == one) part.S.Shared.Add(one.Name);
                                }
                            }
                            _sharedOf[i] = shared.Select(x => x.Name).ToList();
                            return;
                        }
                    case SWhile w: WalkLoop(w, w.Cond, null, w.Body, null, true); return;
                    case SDoWhile dw: WalkLoop(dw, null, null, dw.Body, null, true); WalkExpr(dw.Cond); return;
                    case SFor fo: WalkLoop(fo, fo.Cond, fo.Init, fo.Body, fo.Step, fo.Cond != null); return;
                    case SForeach fe:
                        // array copy, then the value (made by the body's first store), the body's variables, then the key (measured)
                        WalkExpr(fe.Array); Mention(fe.TmpArray, true);
                        // the key exists before the body runs (the first key is stored before the loop): a store to it in the body is to
                        // it, not a new variable (measured: mm_get_volmod_submix_name_by_index sets its key "v5 = ..." and returns it) -
                        // but it is numbered where it is mentioned, after the body's variables (as before)
                        Inst key = null;
                        if (!Cur.Visible.ContainsKey(fe.TmpKey) && !_params.Contains(fe.TmpKey) && !Parser.IsReserved(fe.TmpKey))
                        {
                            key = Place(fe.TmpKey, Cur.S, int.MaxValue);
                            Cur.Visible[fe.TmpKey] = key;
                        }
                        WalkLoop(fe, null, null, fe.Body, null, true, () => { Cur.Top = fe; Mention(fe.Value, true); });
                        if (key != null) { key.Seq = _seq++; key.Mentions.Add((key.Seq, Chain())); }
                        else Mention(fe.TmpKey, true);
                        return;
                    case SSwitch sw:
                        {
                            WalkExpr(sw.Value);
                            var p = Cur; var bk = new Breakable { Loop = false };
                            _breakables.Add(bk);
                            var scopes = new List<Scope>(); var ends = new List<Dictionary<string, Inst>>();
                            for (int k = 0; k < sw.Cases.Count; k++)
                            {
                                var c = sw.Cases[k];
                                var holder = new SBlock { Line = c.Line, Body = c.Body };
                                var fr = WalkChild(holder);
                                scopes.Add(fr.S);
                                if (k == sw.Cases.Count - 1 && Goes(holder)) ends.Add(fr.Visible);
                            }
                            _breakables.RemoveAt(_breakables.Count - 1);
                            _caseScopes[sw] = scopes;
                            // what every way out has (no default: the no-match way has nothing new) belongs to the scope around it
                            var outs = bk.Breaks.Concat(ends).ToList();
                            if (!sw.Cases.Any(c => c.Default)) outs.Add(p.Visible);
                            foreach (var one in Merge(outs, p.S, x => scopes.Contains(x.Owner) || IsBelow(x.Owner, scopes))) p.Visible[one.Name] = one;
                            return;
                        }
                    case SBreak _: for (int k = _breakables.Count - 1; k >= 0; k--) { _breakables[k].Breaks.Add(new Dictionary<string, Inst>(Cur.Visible)); break; } return;
                    case SContinue _:
                        {
                            var top = AtLoopBodyTop();
                            if (top != null) { top.Continues.Add(new Dictionary<string, Inst>(Cur.Visible)); return; }
                            for (int k = _breakables.Count - 1; k >= 0; k--) if (_breakables[k].Loop) { _breakables[k].Soft.Add(new Dictionary<string, Inst>(Cur.Visible)); break; }
                            return;
                        }
                    case SReturn r: WalkExpr(r.Value); return;
                    case SWait w2: WalkExpr(w2.Time); return;
                    case SNotify nt: WalkExpr(nt.Obj); WalkExpr(nt.Event); foreach (var a in nt.Args) WalkExpr(a); return;
                    case SEndon en: WalkExpr(en.Obj); WalkExpr(en.Event); return;
                    case SWaittill wt: WalkExpr(wt.Obj); WalkExpr(wt.Event); foreach (var v in wt.Vars) Mention(v, true); return;
                    case SWaittillMatch wm: WalkExpr(wm.Obj); WalkExpr(wm.Event); WalkExpr(wm.Match); return;
                }
            }

            /// <summary>A loop's merge: a name any way back offers (and that every one in <paramref name="must"/> has) becomes one variable of
            /// the scope around the loop.</summary>
            private List<Inst> MergeLoop(List<Dictionary<string, Inst>> must, List<Dictionary<string, Inst>> all, Scope parent, Func<Inst, bool> below)
            {
                var made = new List<Inst>();
                if (all.Count == 0) return made;
                var names = all.SelectMany(st => st.Values.Select(x => x.Final).Where(below)).OrderBy(x => x.Seq).Select(x => x.Name).Distinct().ToList();
                foreach (var name in names)
                {
                    if (!must.All(st => st.TryGetValue(name, out var i) && below(i.Final))) continue;
                    var parts = all.Where(st => st.TryGetValue(name, out var i) && below(i.Final)).Select(st => st[name].Final).Distinct().ToList();
                    var one = new Inst { Name = name, Owner = parent, Seq = parts.Min(x => x.Seq) };
                    parent.Own.Add(one); parent.All[name] = one; _insts.Add(one);
                    foreach (var pi in parts) pi.Into = one;
                    made.Add(one);
                }
                return made;
            }

            private static bool IsBelow(Scope s, List<Scope> tops)
            {
                for (var x = s; x != null; x = x.Parent) if (tops.Contains(x)) return true;
                return false;
            }

            /// <summary>
            /// A loop: its body is a scope. A variable of the body that every way back to the head has (the body's end, each continue) is a
            /// variable of the scope around it - made before the loop; the others are the body's own: made inside, removed at its end and
            /// before a jump out. A loop with no test (for ( ;; )) also hands on what every break has.
            /// </summary>
            private void WalkLoop(Stmt loop, Expr cond, Stmt init, Stmt body, Stmt step, bool normalExit, Action before = null)
            {
                var p = Cur;
                if (init != null) WalkStmt(init);
                WalkExpr(cond);
                // second walk: what the first found this loop hands on is there before the body (see Analyze)
                if (_secondPass && _loopPublic.TryGetValue(loop, out var known))
                    foreach (var name in known) if (!p.Visible.ContainsKey(name)) p.Visible[name] = Place(name, p.S, _seq++);
                var bk = new Breakable { Loop = true, BodyFrame = _frames.Count };
                _breakables.Add(bk);
                var fr = WalkChild(body, before);
                _breakables.RemoveAt(_breakables.Count - 1);
                var bs = fr.S;
                // the ways back to the head: those every variable handed on must be in (an unbraced "if ( a ) continue;" or a continue right
                // in the body, and the body's end when it gets there), and those that only offer one (a continue inside a block) - measured
                var must = new List<Dictionary<string, Inst>>(bk.Continues);
                if (Goes(body)) must.Add(fr.Visible);
                var handed = MergeLoop(must, must.Concat(bk.Soft).ToList(), p.S, x => x.Owner == bs || IsBelow(x.Owner, new List<Scope> { bs }));
                if (!normalExit) handed.AddRange(Merge(bk.Breaks, p.S, x => x.Owner == bs || IsBelow(x.Owner, new List<Scope> { bs })));
                foreach (var one in handed) p.Visible[one.Name] = one;
                if (!_secondPass) _loopPublic[loop] = handed.OrderBy(x => x.Seq).Select(x => x.Name).ToList();
                if (step != null) { var keepTop = p.Top; WalkStmt(step); p.Top = keepTop; }
            }

            private List<string> NamesIn(Stmt s)
            {
                var keep = _locals; _locals = new List<string>();
                CollectLocals(s);
                var r = _locals; _locals = keep;
                return r;
            }
            private List<string> NamesIn(Expr e) => e == null ? new List<string>() : NamesIn(new SExpr { Call = new ECall { Func = "_", Args = new List<Expr> { e } } });

            private static bool Pending(Scope b, string n) => b != null && b.Order.IndexOf(n) >= b.Made;

            /// <summary>The highest place in <paramref name="b"/> of a variable of it not made yet that <paramref name="names"/> has, or -1.</summary>
            private static int NeedUpTo(Scope b, IEnumerable<string> names)
            {
                int m = -1;
                foreach (var n in names) if (Pending(b, n)) m = Math.Max(m, b.Order.IndexOf(n));
                return m;
            }

            /// <summary>The highest place in <paramref name="b"/> of a variable not made yet that statement <paramref name="s"/> (directly in b)
            /// mentions first, or -1.</summary>
            private static int NeedFor(Scope b, Stmt s)
            {
                int m = -1;
                if (b == null) return m;
                for (int k = b.Made; k < b.Order.Count; k++) if (b.FirstIn.TryGetValue(b.Order[k], out var t) && t == s) m = k;
                return m;
            }

            private void MadeOne(string name, int line)
            {
                if (_locals.Count > 255) throw new GscCompileException(line, "more than 255 variables at once");
                _locals.Add(name);
            }

            /// <summary>An instruction that makes a variable; its operand numbers the variable's name in the function.</summary>
            private void CreateOp(string op, string name, int line)
            {
                int k = _nameIndex.TryGetValue(name, out int ni) ? ni : _locals.Count;
                if (k > 255) throw new GscCompileException(line, "more than 256 variable names in one function");
                Op(op); B(k); MadeOne(name, line);
            }

            /// <summary>CreateLocalVariable for the variables of <paramref name="b"/> up to place <paramref name="k"/>.</summary>
            private void CreateUpTo(Scope b, int k, int line = 0)
            {
                while (b != null && b.Made <= k) { CreateOp("CreateLocalVariable", b.Order[b.Made], line); b.Made++; }
            }

            /// <summary>Stores the value on the stack into a local; a variable of <paramref name="b"/> not made yet is made by this store.</summary>
            private void StoreLocal(string name, Scope b, int line)
            {
                if (Pending(b, name))
                {
                    CreateUpTo(b, b.Order.IndexOf(name) - 1, line);
                    CreateOp("SetNewLocalVariableFieldCached0", name, line); b.Made++;
                    return;
                }
                SetLocal(name, line);
            }

            /// <summary>The statements of a scope as written: its own variables are made in it and removed at its end (unless it
            /// never gets there), and before a jump out of it (see the break / continue statements).</summary>
            /// <param name="end">0: removed at the end as usual; 1: the then part of a last if / else - removed before its End, even after a
            /// return (measured: all 15 such in MW3); 2: another part a last statement's End follows (a last if's part, a last else) - not
            /// removed: that End clears them (measured)</param>
            private void EmitBody(Stmt s, Scope c, bool last, int shared, Action before = null, int end = 0)
            {
                c.Made = 0;
                before?.Invoke();
                EmitList(Statements(s), c, last);
                if ((EndsInReturnItself(s) && end != 1) || EndsInJump(s) || end == 2) _locals.RemoveRange(_locals.Count - c.Made, c.Made);
                else
                {
                    CreateUpTo(c, shared - 1, s.Line);   // a shared variable this part did not make (should not happen): made, so every part agrees
                    int own = c.Made - shared;
                    if (own > 0) { Op("RemoveLocalVariables"); B(own); _locals.RemoveRange(_locals.Count - own, own); }
                    if (shared > 0) _locals.RemoveRange(_locals.Count - shared, shared);   // the caller puts the shared ones back
                }
                c.Made = 0;
            }

            /// <summary>RemoveLocalVariables for what was made since <paramref name="depth"/>, before a jump to a place that has only that many.</summary>
            private void RemoveDownTo(int depth)
            {
                int n = _locals.Count - depth;
                if (n > 0) { Op("RemoveLocalVariables"); B(n); }
            }

            private void EmitList(List<Stmt> list, Scope b, bool last)
            {
                int lastReal = -1;
                for (int k = list.Count - 1; k >= 0; k--) if (!(list[k] is SBlock d && d.Dev)) { lastReal = k; break; }
                for (int k = 0; k < list.Count; k++)
                {
                    bool isLast = last && k == lastReal;
                    if (list[k] is SBlock bare && !bare.Dev) EmitList(bare.Body, b, isLast);   // a bare { } is no scope
                    else EmitTop(list[k], b, isLast);
                }
            }

            /// <summary>A statement directly in scope <paramref name="b"/>: the variables of b it first mentions are made here.</summary>
            private void EmitTop(Stmt s, Scope b, bool last)
            {
                switch (s)
                {
                    case SAssign a when a.Op == "=" && a.Target is EName t && Pending(b, t.Name) && NeedUpTo(b, NamesIn(a.Value)) < b.Order.IndexOf(t.Name):
                        CreateUpTo(b, NeedUpTo(b, NamesIn(a.Value)), a.Line);   // what the value reads exists first
                        Value(a.Value);   // (a first "x = undefined;" too: stored explicitly, as the original)
                        StoreLocal(t.Name, b, a.Line);
                        return;
                    case SAssign a when a.Op == "=" && a.Target is EIndex ix && ix.Obj is EName arr && IsLocal(arr) && Pending(b, arr.Name)
                                        && NeedUpTo(b, NamesIn(a.Value).Concat(NamesIn(ix.Index))) < b.Order.IndexOf(arr.Name):
                        {
                            // "x[ i ] = v;" making x: EvalNewLocalArrayRefCached0 makes the variable and takes the element in one (measured)
                            CreateUpTo(b, NeedUpTo(b, NamesIn(a.Value).Concat(NamesIn(ix.Index))), a.Line);
                            Value(a.Value); Value(ix.Index);
                            CreateUpTo(b, b.Order.IndexOf(arr.Name) - 1, a.Line);
                            CreateOp("EvalNewLocalArrayRefCached0", arr.Name, a.Line); b.Made++;
                            Op("SetVariableField");
                            return;
                        }
                    case SWaittill w when w.Vars.Any(v => Pending(b, v)):
                        CreateUpTo(b, NeedUpTo(b, NamesIn(w.Obj).Concat(NamesIn(w.Event))), w.Line);
                        Value(w.Event); Value(w.Obj); Op("waittill");
                        foreach (var v in w.Vars)
                        {
                            if (Pending(b, v)) CreateUpTo(b, b.Order.IndexOf(v), w.Line);
                            Op("SafeSetWaittillVariableFieldCached"); B(Index(v, w.Line));
                        }
                        Op("clearparams");
                        return;
                    case SIf i when i.Else != null:
                        EmitIfElse(i, b, last);
                        return;
                    case SFor fo:
                        if (fo.Init != null) EmitTop(fo.Init, b, false);
                        CreateUpTo(b, NeedFor(b, fo), fo.Line);
                        ForLoop(fo);
                        return;
                    case SForeach fe:
                        Foreach(fe, b);
                        return;
                }
                CreateUpTo(b, NeedFor(b, s), s.Line);
                Stmt(s, last);
            }

            /// <summary>
            /// An if / else directly in scope <paramref name="b"/>. Variables that every part going on past the if (one not ending in return
            /// / break / continue) stores to are shared: each part makes them (as its first variables) and leaves them on the stack, so they
            /// exist after the if without being made before it - as the original does with "if ( a ) x = 1; else x = 2; use( x );" (also
            /// through else-if chains). Which ones, the walk found (Analyze).
            /// </summary>
            private void EmitIfElse(SIf i, Scope b, bool last)
            {
                _sharedOf.TryGetValue(i, out var shared);
                if (shared != null)
                {
                    // they take b's next stack places: one of b's ahead of them that this if mentions first is made before it
                    int lead = b.Made;
                    while (lead < b.Order.Count && !shared.Contains(b.Order[lead])) lead++;
                    for (int k = 0; k < shared.Count; k++) if (lead + k >= b.Order.Count || b.Order[lead + k] != shared[k]) { shared = null; break; }
                    if (shared != null && NeedUpTo(b, NamesIn(i.Cond)) >= lead) shared = null;   // the test reads one: it has to exist before
                    if (shared != null) CreateUpTo(b, lead - 1, i.Line);
                }
                if (shared == null) { CreateUpTo(b, NeedFor(b, i), i.Line); Stmt(i, last); return; }
                int j = CondFalse(i.Cond);
                var keep = new List<string>(_locals);
                EmitScope(i.Then, last, true, 1);
                int skip = -1;
                if (last) Op("End"); else skip = J32();
                Land16(j);
                _locals = new List<string>(keep);
                EmitScope(i.Else, last, true, 2);
                if (last) Op("End"); else Land32(skip);
                _locals = new List<string>(keep);
                foreach (var v in shared) MadeOne(v, i.Line);
                b.Made += shared.Count;
            }

            /// <summary>The then / else part of an if: its own scope, its variables removed at its end (all but the shared ones, when
            /// <paramref name="withShared"/>: otherwise those were made before the if).</summary>
            private void EmitScope(Stmt s, bool last, bool withShared = false, int end = 0)
            {
                var c = _scopeOf[s];
                var full = c.Order;
                if (!withShared) c.Order = full.Skip(c.Shared.Count).ToList();
                EmitBody(s, c, last, withShared ? c.Shared.Count : 0, null, last ? end : 0);
                c.Order = full;
            }

            private static Stmt LastReal(SBlock b)
            {
                for (int k = b.Body.Count - 1; k >= 0; k--) if (!(b.Body[k] is SBlock d && d.Dev)) return b.Body[k];
                return null;
            }

            private static bool EndsInReturn(Stmt s)
            {
                switch (s)
                {
                    case SReturn _: return true;
                    case SBlock b: return !b.Dev && EndsInReturn(LastReal(b));
                    case SIf i: return i.Else != null && EndsInReturn(i.Then) && EndsInReturn(i.Else);
                }
                return false;
            }

            /// <summary>The part's last statement is itself a return (not an if / else that returns in both parts): only then does the
            /// original leave out the RemoveLocalVariables at the part's end (measured - after such an if / else it is written, though
            /// nothing reaches it; and it keeps the stack known there for whoever reads the code again).</summary>
            private static bool EndsInReturnItself(Stmt s)
            {
                switch (s)
                {
                    case SReturn _: return true;
                    case SBlock b: return !b.Dev && EndsInReturnItself(LastReal(b));
                }
                return false;
            }

            private static bool EndsInJump(Stmt s)
            {
                switch (s)
                {
                    case SBreak _: case SContinue _: return true;
                    case SBlock b: return !b.Dev && EndsInJump(LastReal(b));
                    case SIf i: return i.Else != null && (EndsInJump(i.Then) || EndsInReturn(i.Then)) && (EndsInJump(i.Else) || EndsInReturn(i.Else)) && (EndsInJump(i.Then) || EndsInJump(i.Else));
                }
                return false;
            }

            // every variable name of the function, parameters first, in the order it first appears (as the Black Ops II back end)
            private void CollectLocals(Stmt s)
            {
                void Add(string n) { if (!Parser.IsReserved(n) && !_locals.Contains(n)) _locals.Add(n); }
                void X(Expr e)
                {
                    switch (e)
                    {
                        case null: return;
                        case EName nm: Add(nm.Name); return;
                        case EField fd: X(fd.Obj); return;
                        case EIndex ix: X(ix.Obj); X(ix.Index); return;
                        case ECall c: X(c.Obj); X(c.Pointer); foreach (var a in c.Args) X(a); return;
                        case EBin b: X(b.A); X(b.B); return;
                        case EUn u: X(u.A); return;
                        case EVec v: X(v.X); X(v.Y); X(v.Z); return;
                        case EArrayLit al: foreach (var it in al.Items) X(it); return;
                    }
                }
                switch (s)
                {
                    case null: break;
                    case SBlock b: foreach (var x in b.Body) CollectLocals(x); break;
                    case SExpr e: X(e.Call); break;
                    case SAssign a: X(a.Target); X(a.Value); break;
                    case SIncDec d: X(d.Target); break;
                    case SIf i: X(i.Cond); CollectLocals(i.Then); CollectLocals(i.Else); break;
                    case SWhile w: X(w.Cond); CollectLocals(w.Body); break;
                    case SDoWhile dw: CollectLocals(dw.Body); X(dw.Cond); break;
                    case SFor fo: CollectLocals(fo.Init); X(fo.Cond); CollectLocals(fo.Body); CollectLocals(fo.Step); break;
                    case SForeach fe: X(fe.Array); Add(fe.TmpArray); Add(fe.Value); Add(fe.TmpKey); CollectLocals(fe.Body); break;
                    case SSwitch sw: X(sw.Value); foreach (var c in sw.Cases) foreach (var x in c.Body) CollectLocals(x); break;
                    case SReturn r: X(r.Value); break;
                    case SWait w2: X(w2.Time); break;
                    case SNotify nt: X(nt.Obj); X(nt.Event); foreach (var a in nt.Args) X(a); break;
                    case SEndon en: X(en.Obj); X(en.Event); break;
                    case SWaittill wt: X(wt.Obj); X(wt.Event); foreach (var v in wt.Vars) Add(v); break;
                    case SWaittillMatch wm: X(wm.Obj); X(wm.Event); X(wm.Match); break;
                }
            }

            private int Index(string name, int line)
            {
                int k = _locals.LastIndexOf(name);
                if (k < 0) throw new GscCompileException(line, "'" + name + "' is not a variable of this function here");
                int n = _locals.Count - 1 - k;
                if (n > 255) throw new GscCompileException(line, "more than 255 variables at once");
                return n;
            }
            private bool IsLocal(Expr e) => e is EName n && !Parser.IsReserved(n.Name);

            // ---------------------------------------------------------------- statements

            private void Stmt(Stmt s, bool last = false)
            {
                switch (s)
                {
                    case null: return;
                    case SBlock b:
                        if (b.Dev) return;   // developer blocks do not exist in IW retail scripts
                        {
                            int lastReal = b.Body.FindLastIndex(x => !(x is SBlock d && d.Dev));
                            for (int k = 0; k < b.Body.Count; k++) Stmt(b.Body[k], last && k == lastReal);
                        }
                        return;
                    case SExpr e: Call(e.Call); Op("DecTop"); return;
                    case SAssign a: Assign(a); return;
                    case SIncDec d: Ref(d.Target); Op(d.Inc ? "inc" : "dec"); Op("SetVariableField"); return;
                    case SReturn r: if (r.Value == null) Op("End"); else { Value(r.Value); Op("Return"); } return;
                    case SWait w:
                        if (w.Real) throw new GscCompileException(w.Line, _d.Game + " has no waitrealtime");
                        Value(w.Time); Op("wait"); return;
                    case SWaitFrameEnd _: Op("waittillFrameEnd"); return;
                    case SNotify n:
                        Op("voidCodepos");
                        for (int k = n.Args.Count - 1; k >= 0; k--) Value(n.Args[k]);
                        Value(n.Event); Value(n.Obj); Op("notify"); return;
                    case SEndon en: Value(en.Event); Value(en.Obj); Op("endon"); return;
                    case SWaittill wt:
                        Value(wt.Event); Value(wt.Obj); Op("waittill");
                        foreach (var v in wt.Vars) { Op("SafeSetWaittillVariableFieldCached"); B(Index(v, wt.Line)); }
                        Op("clearparams");
                        return;
                    case SWaittillMatch wm:
                        // the operand counts the values to match (1, or 0 for waittillmatch( event )); always followed by clearparams (measured)
                        if (wm.Match != null) Value(wm.Match);
                        Value(wm.Event); Value(wm.Obj); Op("waittillmatch"); B(wm.Match != null ? 1 : 0); Op("waittillmatch2"); Op("clearparams");
                        return;
                    case SIf i when i.Else == null && (i.Then is SBreak || i.Then is SContinue) && (i.Then is SBreak ? _breakTargets.Count > 0 : _loops.Count > 0)
                                    && _locals.Count == (i.Then is SContinue || _breakTargets.Peek() ? _loops.Peek().Depth : _breakOnly.Peek().Depth):
                        {
                            // written without braces: one conditional jump straight to the target (how the decompiler shows such a jump) -
                            // only when nothing has to be removed before it
                            bool neg = i.Cond is EUn nu && nu.Op == "!";
                            Value(neg ? ((EUn)i.Cond).A : i.Cond);
                            string jop = neg ? "JumpOnFalse" : "JumpOnTrue";
                            if (i.Then is SBreak)
                            {
                                int j = J16(jop);
                                if (_breakTargets.Peek()) _loops.Peek().Breaks.Add(j); else _breakOnly.Peek().Breaks.Add(j);
                            }
                            else
                            {
                                var lp = _loops.Peek();
                                if (lp.ContinueTo >= 0) { int at = Pos; Op(jop); int v = lp.ContinueTo - (at + 3); if (v < short.MinValue) throw new GscCompileException(i.Line, "a loop is too long for a jump"); U16(v & 0xFFFF); }
                                else lp.Continues.Add(J16(jop));
                            }
                            return;
                        }
                    case SIf i:
                        {
                            // the last statement of the function (or of a last block): its parts end with End, not a jump to the end
                            int j = CondFalse(i.Cond);
                            EmitScope(i.Then, last, false, i.Else != null ? 1 : 2);
                            if (i.Else == null)
                            {
                                // a last if without else: its part ends with an End too, unless it already leaves (measured: about 1900 MW3
                                // functions end "...; End; End")
                                if (last && !EndsInReturn(i.Then) && !EndsInJump(i.Then)) Op("End");
                                Land16(j); return;
                            }
                            int skip = -1;
                            if (last) Op("End"); else skip = J32();
                            Land16(j);
                            EmitScope(i.Else, last, false, 2);
                            if (last) Op("End"); else Land32(skip);
                            return;
                        }
                    case SWhile w:
                        {
                            // continue = a jump to the closing jumpback, not a jump back of its own (measured: as for ( ;; ))
                            int head = Pos;
                            int exit = CondFalse(w.Cond);
                            Loop(w.Body, head, -1, exit, null);
                            return;
                        }
                    case SDoWhile dw: throw new GscCompileException(dw.Line, _d.Game + " has no do-while loops (write a while loop)");
                    case SFor fo:
                        if (fo.Init != null) Stmt(fo.Init);
                        ForLoop(fo);
                        return;
                    case SForeach fe: Foreach(fe, null); return;
                    case SSwitch sw:
                        {
                            // a value used twice: the game searches the table from the top, so the second would never run - none of MW3's or
                            // Ghosts' scripts has one (the original refuses it, as CoD's compilers do)
                            var usedCases = new HashSet<string>(StringComparer.Ordinal);
                            foreach (var c in sw.Cases)
                            {
                                string key = c.Default ? null : c.Label is EInt dupInt ? "#" + dupInt.V : c.Label is EStr dupStr ? (dupStr.Localized ? "&" : "$") + dupStr.V : null;
                                if (key != null && !usedCases.Add(key))
                                    throw new GscCompileException(c.Line, "case " + (c.Label is EStr dupText ? "\"" + dupText.V + "\"" : ((EInt)c.Label).V.ToString(CultureInfo.InvariantCulture)) + " is already used in this switch");
                            }
                            Value(sw.Value);
                            int swAt = Pos; Op("switch"); U32(0);
                            var starts = new List<int>(); var breaks = new List<int>();
                            _breakOnly.Push((breaks, _locals.Count)); _breakTargets.Push(false);
                            // each case is a scope of its own: its variables made in it, removed before its break (measured)
                            var scopes = _caseScopes.TryGetValue(sw, out var cs0) ? cs0 : null;
                            for (int k = 0; k < sw.Cases.Count; k++)
                            {
                                starts.Add(Pos);
                                var holder = new SBlock { Line = sw.Cases[k].Line, Body = sw.Cases[k].Body };
                                if (scopes != null) EmitBody(holder, scopes[k], false, 0); else foreach (var x in sw.Cases[k].Body) Stmt(x);
                            }
                            _breakOnly.Pop(); _breakTargets.Pop();
                            int es = Pos;
                            Op("endswitch");
                            { int v = es - (swAt + 4); _code[swAt + 1] = (byte)(v >> 24); _code[swAt + 2] = (byte)(v >> 16); _code[swAt + 3] = (byte)(v >> 8); _code[swAt + 4] = (byte)v; }
                            U16(sw.Cases.Count);
                            // the table: number cases from the highest down, the default last (measured: every MW3 table); text cases in source
                            // order (the original's order follows the game's string numbers, which a script does not carry). Texts go in the
                            // data section in table order. Read in MW3's own default_mp.xex: the game searches the table from the top and takes
                            // the last entry when nothing matched only if its value is 0, so the default must be last and stay 0. The loader
                            // turns every entry below 0x10000 into the id of the next data-section text, except a text that starts with byte 1 -
                            // so the default carries "\x01" (as every original does); with "" the loader would overwrite its 0 and the default
                            // would never run. A number is stored as (value + 0x800000) & 0xFFFFFF, the game's own conversion, for the numbers
                            // the game can switch on (-0x7E7000 .. 0x7FFFFF), which also keeps them clear of the texts' range.
                            var order = Enumerable.Range(0, sw.Cases.Count).ToList();
                            if (sw.Cases.All(c => c.Default || c.Label is EInt))
                                order = order.OrderBy(k => sw.Cases[k].Default ? 1 : 0).ThenByDescending(k => sw.Cases[k].Label is EInt ci2 ? ci2.V : 0).ToList();
                            else order = order.OrderBy(k => sw.Cases[k].Default ? 1 : 0).ToList();
                            foreach (int k in OriginalSwitchOrder(sw) ?? order)
                            {
                                var c = sw.Cases[k];
                                int entry = Pos;
                                if (c.Default) { U32(0); DStr("\u0001"); }
                                else if (c.Label is EStr cs && !cs.Localized) { U32(1); DStr(cs.V); }
                                else if (c.Label is EInt ci)
                                {
                                    if (ci.V < -0x7E7000 || ci.V > 0x7FFFFF) throw new GscCompileException(c.Line, "case " + ci.V + " is out of range: " + _d.Game + " switches on numbers from -8286208 to 8388607");
                                    U32((uint)((ci.V + 0x800000) & 0xFFFFFF));
                                }
                                else throw new GscCompileException(c.Line, "a case must be a number or a text");
                                int off = (starts[k] - (entry + 4)) << 2;
                                B(off >> 16); B(off >> 8); B(off);
                            }
                            foreach (var b2 in breaks) Land32OrLand16(b2);
                            return;
                        }
                    case SBreak br:
                        {
                            if (_breakTargets.Count == 0) throw new GscCompileException(br.Line, "break outside a loop or switch");
                            // what was made since the loop / switch began is removed before jumping out (measured)
                            RemoveDownTo(_breakTargets.Peek() ? _loops.Peek().Depth : _breakOnly.Peek().Depth);
                            int j = J32();
                            if (_breakTargets.Peek()) _loops.Peek().Breaks.Add(j); else _breakOnly.Peek().Breaks.Add(j);
                            return;
                        }
                    case SContinue co:
                        {
                            if (_loops.Count == 0) throw new GscCompileException(co.Line, "continue outside a loop");
                            var lp = _loops.Peek();
                            RemoveDownTo(lp.Depth);
                            if (lp.ContinueTo >= 0) JumpBack(lp.ContinueTo, co.Line); else lp.Continues.Add(J32());
                            return;
                        }
                }
                throw new GscCompileException(s.Line, "this statement is not supported for " + _d.Game);
            }

            private static bool IsTrue(Expr e) => e is EInt i && i.V != 0;

            /// <summary>A for loop after its init statement.</summary>
            private void ForLoop(SFor fo)
            {
                int head = Pos;
                int exit = fo.Cond == null ? -1 : CondFalse(fo.Cond);
                Loop(fo.Body, head, -1, exit, fo.Step);
            }

            /// <summary>foreach ( [key,] value in array ): _a = array; _k = getfirstarraykey( _a ); while ( isdefined( _k ) ) { value = _a[_k];
            /// body; _k = getnextarraykey( _a, _k ); } then _a = undefined and, when no key variable was written, _k = undefined (as the
            /// original). <paramref name="b"/>: the scope the statement is directly in (its new variables are made here), or null.</summary>
            private void Foreach(SForeach fe, Scope b)
            {
                var ln = fe.Line;
                CreateUpTo(b, NeedUpTo(b, NamesIn(fe.Array)), ln);
                Value(fe.Array); StoreLocal(fe.TmpArray, b, ln);
                CallBuiltinByName("getfirstarraykey", new List<Expr> { new EName { Name = fe.TmpArray, Line = ln } }, null, ln); StoreLocal(fe.TmpKey, b, ln);
                CreateUpTo(b, NeedFor(b, fe), ln);   // the loop's variables that belong to the scope around it, before the head
                int head = Pos;
                CallBuiltinByName("isdefined", new List<Expr> { new EName { Name = fe.TmpKey, Line = ln } }, null, ln);
                int exit = J16("JumpOnFalse");
                var bodyScope = _scopeOf.TryGetValue(fe.Body, out var bsc) ? bsc : null;
                var step = new SAssign { Line = ln, Target = new EName { Name = fe.TmpKey, Line = ln }, Value = new ECall { Line = ln, Func = "getnextarraykey", Args = new List<Expr> { new EName { Name = fe.TmpArray, Line = ln }, new EName { Name = fe.TmpKey, Line = ln } } } };
                // value = _a[_k] is the body's first statement: a value variable of the body's own is made by it
                Loop(fe.Body, head, -1, exit, step, () => { Value(new EName { Name = fe.TmpKey, Line = ln }); Op("EvalLocalArrayCached"); B(Index(fe.TmpArray, ln)); StoreLocal(fe.Value, bodyScope, ln); });
                ClearLocal(fe.TmpArray, ln);
                if (fe.Key == null) ClearLocal(fe.TmpKey, ln);
            }

            private void ClearLocal(string name, int line)
            {
                int n = Index(name, line);
                if (n == 0) Op("ClearLocalVariableFieldCached0"); else { Op("ClearLocalVariableFieldCached"); B(n); }
            }

            private void Loop(Stmt body, int head, int continueTo, int exit, Stmt step, Action beforeBody = null)
            {
                var breaks = new List<int>(); var conts = new List<int>();
                _loops.Push((breaks, conts, continueTo, _locals.Count)); _breakTargets.Push(true);
                // the body is a scope: its own variables made in it, removed at its end and before a jump out
                if (_scopeOf.TryGetValue(body, out var c)) EmitBody(body, c, false, 0, beforeBody);
                else { beforeBody?.Invoke(); Stmt(body); }
                _loops.Pop(); _breakTargets.Pop();
                foreach (var co in conts) Land32OrLand16(co);
                if (step != null) Stmt(step);
                JumpBack(head, 0);
                if (exit >= 0) Land16(exit);
                foreach (var b in breaks) Land32OrLand16(b);
            }

            // jumps: 16-bit conditional ones (JumpOnFalse / True / Expr, relative to the end of the 3-byte instruction), 32-bit jump, jumpback
            private readonly HashSet<int> _j16 = new HashSet<int>();
            private int J16(string op) { int at = Pos; Op(op); U16(0); _j16.Add(at); return at; }
            private int J32() { int at = Pos; Op("jump"); U32(0); return at; }
            private void Land16(int at) { if (at < 0) return; int v = Pos - (at + 3); if (v > short.MaxValue) throw new GscCompileException(0, "a block is too long for a conditional jump"); _code[at + 1] = (byte)(v >> 8); _code[at + 2] = (byte)v; }
            private void Land32(int at) { int v = Pos - (at + 5); _code[at + 1] = (byte)(v >> 24); _code[at + 2] = (byte)(v >> 16); _code[at + 3] = (byte)(v >> 8); _code[at + 4] = (byte)v; }
            private void Land32OrLand16(int at) { if (_j16.Contains(at)) Land16(at); else Land32(at); }
            private void JumpBack(int target, int line) { int at = Pos; Op("jumpback"); int v = (at + 3) - target; if (v > 0xFFFF) throw new GscCompileException(line, "a loop is too long for a jump back"); U16(v); }
            private int CondFalse(Expr c)
            {
                if (c is EUn u && u.Op == "!") { Value(u.A); return J16("JumpOnTrue"); }
                Value(c); return J16("JumpOnFalse");
            }

            // ---------------------------------------------------------------- assignments

            private void SetLocal(string name, int line)
            {
                int n = Index(name, line);
                if (n == 0) Op("SetLocalVariableFieldCached0"); else { Op("SetLocalVariableFieldCached"); B(n); }
            }

            private void Assign(SAssign a)
            {
                Expr value = a.Op == "=" ? a.Value : new EBin { Line = a.Line, Op = a.Op.Substring(0, a.Op.Length - 1), A = a.Target, B = a.Value };
                bool undef = value is EName un && un.Name == "undefined";
                switch (a.Target)
                {
                    case EName ln when IsLocal(ln):
                        // "x = undefined;" too stores GetUndefined: the original clears a local only at the end of a foreach (measured: all
                        // of MW3's ClearLocalVariableFieldCached are there)
                        Value(value); SetLocal(ln.Name, ln.Line); return;
                    case EField cf when undef && cf.Field != "size":
                        FieldObject(cf.Obj); Op("ClearFieldVariable"); Field(cf.Field); return;   // obj.x = undefined; - as the original
                    case EIndex ci when undef:
                        // a[ k ] = undefined; - the original REMOVES the entry: the key, the array's reference, ClearArray (measured: MW3 has
                        // 538 such clears, Ghosts 475, in every reference form Ref writes). Storing undefined instead would keep the key, so
                        // a.size and the keys would not change - "a[ a.size - 1 ] = undefined;" would never shrink the array.
                        Value(ci.Index); Ref(ci.Obj); Op("ClearArray"); return;
                    case EField f when f.Obj is EName on && (on.Name == "self" || on.Name == "level" || on.Name == "anim") && f.Field != "size":
                        Value(value); Op(on.Name == "self" ? "SetSelfFieldVariableField" : on.Name == "level" ? "SetLevelFieldVariableField" : "SetAnimFieldVariableField"); Field(f.Field); return;
                }
                Value(value); Ref(a.Target); Op("SetVariableField");
            }

            private void Ref(Expr e)
            {
                switch (e)
                {
                    case EName n when n.Name == "game": Op("GetGameRef"); return;
                    case EName n when IsLocal(n): { int k = Index(n.Name, n.Line); if (k == 0) Op("EvalLocalVariableRefCached0"); else { Op("EvalLocalVariableRefCached"); B(k); } return; }
                    case EField f:
                        if (f.Field == "size") throw new GscCompileException(f.Line, ".size cannot be assigned to");
                        if (f.Obj is EName on && on.Name == "self") { Op("EvalSelfFieldVariableRef"); Field(f.Field); return; }
                        if (f.Obj is EName on2 && on2.Name == "level") { Op("EvalLevelFieldVariableRef"); Field(f.Field); return; }
                        if (f.Obj is EName on3 && on3.Name == "anim") { Op("EvalAnimFieldVariableRef"); Field(f.Field); return; }
                        FieldObject(f.Obj); Op("EvalFieldVariableRef"); Field(f.Field); return;
                    case EIndex ix:
                        Value(ix.Index);
                        if (IsLocal(ix.Obj)) { int k = Index(((EName)ix.Obj).Name, ix.Line); if (k == 0) Op("EvalLocalArrayRefCached0"); else { Op("EvalLocalArrayRefCached"); B(k); } return; }
                        Ref(ix.Obj); Op("EvalArrayRef"); return;
                }
                throw new GscCompileException(e.Line, "this cannot be assigned to");
            }

            private void FieldObject(Expr obj)
            {
                if (obj is EName n)
                {
                    if (n.Name == "self") { Op("GetSelfObject"); return; }
                    if (n.Name == "level") { Op("GetLevelObject"); return; }
                    if (n.Name == "anim") { Op("GetAnimObject"); return; }
                    if (IsLocal(n)) { Op("EvalLocalVariableObjectCached"); B(Index(n.Name, n.Line)); return; }
                }
                Value(obj); Op("CastFieldObject");
            }

            /// <summary>A field name operand: its u16 id, or 0xFFFF with 0 + the text in the data section when the id table lacks it.</summary>
            private void Field(string name)
            {
                int id = TokenId(name);
                if (id > 0 && id <= _d.MaxStringId) { U16(id); return; }
                U16(0xFFFF);
                if (id > 0) DU16(id); else { DU16(0); DStr(name); }
            }

            // ---------------------------------------------------------------- values

            private static readonly Dictionary<string, string> BinOps = new Dictionary<string, string>
            {
                { "+", "plus" }, { "-", "minus" }, { "*", "multiply" }, { "/", "divide" }, { "%", "mod" }, { "|", "bit_or" }, { "^", "bit_ex_or" }, { "&", "bit_and" },
                { "==", "equality" }, { "!=", "inequality" }, { "<", "less" }, { ">", "greater" }, { "<=", "less_equal" }, { ">=", "greater_equal" },
                { "<<", "shift_left" }, { ">>", "shift_right" },
            };

            private void Value(Expr e)
            {
                switch (e)
                {
                    case EInt i:
                        {
                            long v = i.V;
                            if (v == 0) Op("GetZero");
                            else if (v > 0 && v <= 255) { Op("GetByte"); B((int)v); }
                            else if (v < 0 && v >= -255) { Op("GetNegByte"); B((int)-v); }
                            else if (v > 0 && v <= 0xFFFF) { Op("GetUnsignedShort"); U16((int)v); }
                            else if (v < 0 && v >= -0xFFFF) { Op("GetNegUnsignedShort"); U16((int)-v); }
                            else { if (v < int.MinValue || v > uint.MaxValue) throw new GscCompileException(e.Line, "the number is too big"); Op("GetInteger"); U32((uint)v); }
                            return;
                        }
                    case EFloat f: Op("GetFloat"); U32(BitConverter.ToUInt32(BitConverter.GetBytes((float)f.V), 0)); return;
                    case EStr s: Op(s.Localized ? "GetIString" : "GetString"); U16(0); DStr(s.V); return;
                    case EHash h: throw new GscCompileException(e.Line, _d.Game + " has no #\"hash\" values");
                    case EArray _: Op("EmptyArray"); return;
                    case EArrayLit al: Op("EmptyArray"); foreach (var it in al.Items) { Value(it); Op("AddArray"); } return;
                    case EAnimTree _:
                        if (_tree == null) throw new GscCompileException(e.Line, "#animtree needs #using_animtree( \"name\" ); before the function");
                        Op("GetAnimTree"); B(0); DTree(_tree); return;
                    case EAnim an:
                        if (_tree == null) throw new GscCompileException(e.Line, "%" + an.Name + " needs #using_animtree( \"name\" ); before the function");
                        Op("GetAnimation"); U32(0); DTree(_tree); DStr(an.Name); return;
                    case EName n:
                        switch (n.Name)
                        {
                            case "self": Op("GetSelf"); return;
                            case "level": Op("GetLevel"); return;
                            case "game": Op("GetGame"); return;
                            case "anim": Op("GetAnim"); return;
                            case "undefined": Op("GetUndefined"); return;
                            case "thisthread": Op("GetThisthread"); return;
                            case "true": Op("GetByte"); B(1); return;
                            case "false": Op("GetZero"); return;
                        }
                        {
                            int k = Index(n.Name, n.Line);
                            if (k <= 5) Op("EvalLocalVariableCached" + k); else { Op("EvalLocalVariableCached"); B(k); }
                            return;
                        }
                    case EField fd:
                        if (fd.Field == "size") { Value(fd.Obj); Op("size"); return; }
                        if (fd.Obj is EName on && on.Name == "self") { Op("EvalSelfFieldVariable"); Field(fd.Field); return; }
                        if (fd.Obj is EName on2 && on2.Name == "level") { Op("EvalLevelFieldVariable"); Field(fd.Field); return; }
                        if (fd.Obj is EName on3 && on3.Name == "anim") { Op("EvalAnimFieldVariable"); Field(fd.Field); return; }
                        FieldObject(fd.Obj); Op("EvalFieldVariable"); Field(fd.Field); return;
                    case EIndex ix:
                        Value(ix.Index);
                        if (IsLocal(ix.Obj)) { Op("EvalLocalArrayCached"); B(Index(((EName)ix.Obj).Name, ix.Line)); return; }
                        Value(ix.Obj); Op("EvalArray"); return;
                    case EVec v:
                        if (Num(v.X, out double x) && Num(v.Y, out double y) && Num(v.Z, out double z))
                        {
                            Op("GetVector");
                            while (Pos % 4 != 0) B(0);   // the floats start on a 4-byte boundary of the bytecode
                            foreach (var c in new[] { x, y, z }) U32(BitConverter.ToUInt32(BitConverter.GetBytes((float)c), 0));
                            return;
                        }
                        Value(v.X); Value(v.Y); Value(v.Z); Op("vector"); return;
                    case EFuncRef fr:
                        {
                            string path = fr.Path;
                            if (path == null)
                            {
                                if (_script.Funcs.Any(fn => string.Equals(fn.Name, fr.Func, StringComparison.OrdinalIgnoreCase))) { LocalRef("GetLocalFunction", fr.Func, fr.Line); return; }
                                path = IncludedPath(fr.Func);
                                if (path == null)
                                {
                                    if (BuiltinId(fr.Func, false, out int bf)) { Op("GetBuiltinFunction"); U16(bf); return; }
                                    if (BuiltinId(fr.Func, true, out int bm)) { Op("GetBuiltinMethod"); U16(bm); return; }
                                    throw new GscCompileException(fr.Line, "::" + fr.Func + " is not a function of this script, of an included one, nor a built-in");
                                }
                            }
                            Op("GetFarFunction"); B(0); B(0); B(0); DIdOrStr(path); DIdOrStr(fr.Func); return;
                        }
                    case EBin b:
                        if (b.Op == "&&" || b.Op == "||")
                        {
                            // the right side is cast to a boolean, as the original always does - so "a && b" is 0 / 1, never b's own value
                            Value(b.A);
                            int j = J16(b.Op == "&&" ? "JumpOnFalseExpr" : "JumpOnTrueExpr");
                            Value(b.B);
                            Op("CastBool");
                            Land16(j);
                            return;
                        }
                        if (!BinOps.TryGetValue(b.Op, out string bop)) throw new GscCompileException(b.Line, "operator " + b.Op + " is not supported");
                        Value(b.A); Value(b.B); Op(bop); return;
                    case EUn u: Value(u.A); Op(u.Op == "!" ? "BoolNot" : "BoolComplement"); return;
                    case ECall c: Call(c); return;
                }
                throw new GscCompileException(e.Line, "this value is not supported for " + _d.Game);
            }

            private static bool Num(Expr e, out double v)
            {
                if (e is EFloat f) { v = f.V; return true; }
                if (e is EInt i) { v = i.V; return true; }
                v = 0; return false;
            }

            private bool BuiltinId(string name, bool method, out int id)
            {
                if (TryHexName(name, method ? "_meth_" : "_func_", out id)) return true;
                return (method ? _n.Meth : _n.Func).TryGetValue(name, out id);
            }

            private void LocalRef(string op, string func, int line)
            {
                int at = Pos; Op(op); B(0); B(0); B(0);
                _localRefs.Add((at, func, line));
            }

            private void CallBuiltinByName(string name, List<Expr> args, Expr obj, int line)
            {
                bool method = obj != null;
                if (!BuiltinId(name, method, out int id)) throw new GscCompileException(line, name + " is not a built-in " + (method ? "method" : "function") + " of " + _d.Game);
                for (int k = args.Count - 1; k >= 0; k--) Value(args[k]);
                if (method) Value(obj);
                string pre = method ? "CallBuiltinMethod" : "CallBuiltin";
                if (args.Count <= 5) { Op(pre + args.Count); U16(id); }
                else { Op(pre); B(args.Count); U16(id); }
            }

            private void Call(ECall c)
            {
                bool method = c.Obj != null;
                if (c.Pointer != null)
                {
                    if (!c.Thread && !c.BuiltinPointer) Op("PreScriptCall");
                    for (int k = c.Args.Count - 1; k >= 0; k--) Value(c.Args[k]);
                    if (method) Value(c.Obj);
                    Value(c.Pointer);
                    if (c.BuiltinPointer)
                    {
                        if (c.Args.Count > byte.MaxValue) throw new GscCompileException(c.Line, "too many arguments for a built-in pointer");
                        Op(method ? "CallBuiltinMethodPointer" : "CallBuiltinPointer");
                        B(c.Args.Count);
                        return;
                    }
                    string op = method ? (c.Thread ? (c.Child ? "ScriptMethodChildThreadCallPointer" : "ScriptMethodThreadCallPointer") : "ScriptMethodCallPointer")
                                       : (c.Thread ? (c.Child ? "ScriptChildThreadCallPointer" : "ScriptThreadCallPointer") : "ScriptFunctionCallPointer");
                    Op(op);
                    if (c.Thread) B(c.Args.Count);
                    return;
                }
                bool local = c.Path == null && _script.Funcs.Any(fn => string.Equals(fn.Name, c.Func, StringComparison.OrdinalIgnoreCase));
                if (c.Path == null && !local)
                {
                    string inc = IncludedPath(c.Func);
                    if (inc != null) c = new ECall { Line = c.Line, Obj = c.Obj, Path = inc, Func = c.Func, Thread = c.Thread, Child = c.Child, Args = c.Args, Dev = c.Dev };
                    else
                    {
                        if (c.Thread) throw new GscCompileException(c.Line, c.Func + " is a built-in or unknown: only script functions run as threads (write path::" + c.Func + " for another script's)");
                        CallBuiltinByName(c.Func, c.Args, c.Obj, c.Line);
                        return;
                    }
                }
                string kind = (method ? "Method" : "Function");
                if (c.Thread)
                {
                    for (int k = c.Args.Count - 1; k >= 0; k--) Value(c.Args[k]);
                    if (method) Value(c.Obj);
                    string t = c.Child ? "ChildThreadCall" : "ThreadCall";
                    if (local) { LocalRef("ScriptLocal" + (method ? "Method" : "") + t, c.Func, c.Line); B(c.Args.Count); }
                    else { Op("ScriptFar" + (method ? "Method" : "") + t); B(0); B(0); B(0); DIdOrStr(c.Path); DIdOrStr(c.Func); B(c.Args.Count); }
                    return;
                }
                if (!method && c.Args.Count == 0)
                {
                    // no arguments: the ...Call2 forms, with no PreScriptCall (measured)
                    if (local) LocalRef("ScriptLocalFunctionCall2", c.Func, c.Line);
                    else { Op("ScriptFarFunctionCall2"); B(0); B(0); B(0); DIdOrStr(c.Path); DIdOrStr(c.Func); }
                    return;
                }
                Op("PreScriptCall");
                for (int k = c.Args.Count - 1; k >= 0; k--) Value(c.Args[k]);
                if (method) Value(c.Obj);
                if (local) LocalRef("ScriptLocal" + kind.Replace("Function", "Function") + "Call", c.Func, c.Line);
                else { Op("ScriptFar" + kind + "Call"); B(0); B(0); B(0); DIdOrStr(c.Path); DIdOrStr(c.Func); }
            }
        }
    }
}
