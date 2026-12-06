using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace X360GameHack.Core.Formats
{
    /// <summary>
    /// Turns a disassembled Ghosts (IW6) script back into GSC source. Our own design: the value stack of the script machine
    /// is simulated to rebuild expressions, statements are cut where a value is discarded or an action happens, and the
    /// jumps are rebuilt into if / else, while / for(;;), break / continue, && / || and switch. Self-check: the stack must
    /// be empty at every statement; a function that does not decompile cleanly is shown as its instruction listing instead,
    /// so nothing is ever shown wrong without saying so. Names the retail game keeps only as numbers stay as _id_ / _func_.
    /// </summary>
    public static class GscIw6Decompiler
    {
        public sealed class Result { public string Text = ""; public int Functions, Clean; }

        internal const string KeepOriginalDirective = "#keep_original_function";
        internal static string KeepFunction(string name) => KeepOriginalDirective + " " + GscIw6.Quote(name) + ";";

        public static Result Decompile(string scriptName, List<GscFunction> funcs, string game = "Call of Duty: Ghosts", bool t6 = false,
            bool keepOriginalFunctions = false)
        {
            var byOffset = funcs.ToDictionary(f => f.Offset, f => f.Name);
            var sb = new StringBuilder();
            sb.Append("// ").Append(scriptName).Append(" - ").Append(game).Append(" script, decompiled by X360GameHack (Save compiles it back).\r\n");
            sb.Append(t6 ? "// Function, variable and file names are the script's own (Black Ops II keeps them); #\"name\" is a dvar name kept as a hash.\r\n\r\n"
                         : "// Names such as _id_6101 / _func_0106 / p0 / v1 are names the retail game keeps only as numbers.\r\n\r\n");
            var res = new Result { Functions = funcs.Count };
            foreach (var f in funcs)
            {
                var body = TryFunctionSource(f, byOffset, t6, out string error);
                if (body == null)
                {
                    var one = GscIw6.Listing(f.Name, new List<GscFunction> { f }, game);
                    var listing = one.Substring(one.IndexOf(f.Name + "()", StringComparison.Ordinal));
                    if (keepOriginalFunctions)
                    {
                        body = KeepFunction(f.Name) + "\r\n// Keeping the original bytecode. " + error + "\r\n// "
                            + listing.TrimEnd().Replace("\r\n", "\r\n// ") + "\r\n";
                    }
                    else body = "// (not decompiled: " + error + " - shown as instructions)\r\n" + listing;
                }
                else res.Clean++;
                sb.Append(body).Append("\r\n");
            }
            res.Text = sb.ToString();
            return res;
        }

        internal static string TryFunctionSource(GscFunction function, Dictionary<int, string> names, bool t6, out string error)
        {
            try { error = null; return new Fn(function, names, t6).Run(); }
            catch (Exception e) when (e is InvalidDataException || e is InvalidOperationException || e is ArgumentOutOfRangeException || e is KeyNotFoundException)
            {
                error = e.Message;
                return null;
            }
        }

        private sealed class Fn
        {
            private readonly GscFunction _f;
            private readonly Dictionary<int, string> _names;
            private readonly List<GscOp> _ops;
            private readonly Dictionary<int, int> _index = new Dictionary<int, int>();
            private readonly List<string> _locals = new List<string>();
            private readonly List<string> _params = new List<string>();
            private int _newVar;
            private readonly List<string> _stack = new List<string>();
            private string _obj = "self", _ref, _incDec;
            private readonly StringBuilder _out = new StringBuilder();
            private readonly Stack<(int Head, int Exit, int Cont)> _loops = new Stack<(int, int, int)>();   // Cont: where continue goes (-1: not known yet)
            private int _switchExit = -1;
            private const string CallMark = "\u0001call", VoidMark = "\u0001void";

            private readonly bool _t6;   // Black Ops II: calls with an argument count may still have a call marker under their arguments

            public Fn(GscFunction f, Dictionary<int, string> names, bool t6 = false)
            {
                _f = f; _names = names; _ops = f.Ops; _t6 = t6;
                for (int i = 0; i < _ops.Count; i++) _index[_ops[i].Offset] = i;
                _index[f.Offset + f.Size] = _ops.Count;
            }

            private int Idx(int offset) { if (!_index.TryGetValue(offset, out int i)) throw new InvalidDataException("a jump lands inside an instruction (0x" + offset.ToString("X") + ")"); return i; }

            public string Run()
            {
                // parameters: the SafeCreateVariableFieldCached run before checkclearparams
                int i = 0;
                while (i < _ops.Count && _ops[i].Name == "SafeCreateVariableFieldCached") { var n = _ops[i].Text ?? "p" + _params.Count; _params.Add(n); _locals.Add(n); i++; }
                // the End every function finishes with is not part of its body (an End right before it is a return of its own)
                bool endsWithEnd = _ops.Count > 0 && _ops[_ops.Count - 1].Name == "End";
                Block(i, endsWithEnd ? _ops.Count - 1 : _ops.Count, 1, endsWithEnd);
                if (_stack.Count != 0) throw new InvalidDataException("values left on the stack at the end");
                string text = _out.ToString();
                if (!endsWithEnd && text.EndsWith("\treturn;\r\n", StringComparison.Ordinal)) text = text.Substring(0, text.Length - "\treturn;\r\n".Length);
                return _f.Name + "(" + string.Join(", ", _params) + ")\r\n{\r\n" + text + "}\r\n";
            }

            private string Pop() { if (_stack.Count == 0) throw new InvalidDataException("stack underflow"); var v = _stack[_stack.Count - 1]; _stack.RemoveAt(_stack.Count - 1); if (v == CallMark || v == VoidMark) throw new InvalidDataException("a call marker was used as a value"); return v; }
            private void Push(string v) => _stack.Add(v);
            private void Emit(int depth, string line) { _out.Append('\t', depth).Append(line).Append("\r\n"); }
            private void Statement(int depth, string line) { if (_stack.Count != 0) throw new InvalidDataException("values left on the stack before a statement (" + string.Join(" | ", _stack).Replace("\u0001", "#") + " | then: " + line + ")"); Emit(depth, line); }
            private string Local(long n) { int k = _locals.Count - 1 - (int)n; if (k < 0 || k >= _locals.Count) throw new InvalidDataException("local variable " + n + " is not there"); return _locals[k]; }
            private string NewLocal(string name = null)
            {
                // an else part making a variable where its then part left one (an if / else that both store it): the same variable
                var v = name ?? (_hints != null && _locals.Count >= _hintFrom && _locals.Count < _hints.Count ? _hints[_locals.Count] : "v" + _newVar++);
                if (name != null && _locals.Contains(v)) v = v + "_" + (++_dup);   // (never seen: two at once with one number)
                _locals.Add(v); return v;
            }
            private List<string> _hints; private int _hintFrom, _dup;

            /// <summary>Ghosts / MW3: the name of the variable an instruction makes - its operand numbers the function's variable names
            /// (parameters first), so the same source variable made in two places gets the same name. Black Ops II: its own name.</summary>
            private string NameFor(GscOp o)
            {
                if (_t6) return o.Text;
                int k = (int)o.Value - _params.Count;
                return k >= 0 ? "v" + k.ToString(CultureInfo.InvariantCulture) : null;
            }
            /// <summary>Black Ops II only: drops a call marker left right under a counted call's arguments.</summary>
            private void DropMarkT6() { if (_t6 && _stack.Count > 0 && _stack[_stack.Count - 1] == CallMark) _stack.RemoveAt(_stack.Count - 1); }
            private static string Str(string s) => GscIw6.Quote(s);

            /// <summary>
            /// A 32-bit float as the fewest digits that read back - as the compiler reads a number (double, then 32 bits) - as exactly the
            /// same float, without an exponent and always with a decimal point (so it stays a float, not an integer). Seven fixed decimals
            /// were not enough: 1/60 (0.0166666675) came back as 0.0166667 = another float, and anything below 0.00000005 as 0.0.
            /// </summary>
            internal static string FloatText(double value)
            {
                float f = (float)value;
                if (float.IsNaN(f) || float.IsInfinity(f)) return f.ToString(CultureInfo.InvariantCulture);   // not writable in GSC: shown as is
                string best = null;
                for (int p = 1; p <= 9 && best == null; p++)
                {
                    string g = f.ToString("G" + p, CultureInfo.InvariantCulture);
                    if ((float)double.Parse(g, NumberStyles.Float, CultureInfo.InvariantCulture) == f) best = g;
                }
                if (best == null) best = f.ToString("G9", CultureInfo.InvariantCulture);
                float mag = Math.Abs(f);
                if (mag != 0 && (mag < 1e-15f || mag > 1e15f)) return best.Contains(".") || best.Contains("E") ? best : best + ".0";   // far out of any script's range: the exponent form the compiler also reads
                return decimal.Parse(best, NumberStyles.Float, CultureInfo.InvariantCulture).ToString("0.0############################", CultureInfo.InvariantCulture);
            }

            private string FuncName(int target) => _names.TryGetValue(target, out var n) ? n : "_func_at_" + target.ToString("X4");
            /// <summary>GSC writes script paths with backslashes: maps\mp\_utility::name.</summary>
            private static string GscPath(string p) => p == null ? "" : p.Replace('/', '\\');
            /// <summary>!e, without stacking !( !x ) on a lone negation.</summary>
            private static string Not(string e) => e.StartsWith("!", StringComparison.Ordinal) && IsUnit(e.Substring(1)) ? e.Substring(1) : "!" + Wrap(e);
            /// <summary>True for a name, call or fully bracketed expression (no top-level operator).</summary>
            private static bool IsUnit(string e)
            {
                if (e.IndexOf(' ') < 0) return true;
                if (!e.StartsWith("(", StringComparison.Ordinal) || !e.EndsWith(")", StringComparison.Ordinal)) return false;
                int depth = 0;
                for (int k = 0; k < e.Length; k++)
                {
                    if (e[k] == '"') { k++; while (k < e.Length && e[k] != '"') { if (e[k] == '\\') k++; k++; } continue; }
                    if (e[k] == '(') depth++; else if (e[k] == ')') { depth--; if (depth == 0 && k < e.Length - 1) return false; }
                }
                return true;
            }
            /// <summary>e in brackets unless it already is one unit - "(a) || (b)" starts and ends with a bracket but is NOT one, so it gets
            /// wrapped (without that, a && (b || c) came out as a && b || c, which GSC reads as (a && b) || c).</summary>
            private static string Wrap(string e) => e.IndexOf(' ') >= 0 && !IsUnit(e) ? "(" + e + ")" : e;

            private List<string> ArgsToMark()
            {
                var args = new List<string>();
                while (true)
                {
                    if (_stack.Count == 0) throw new InvalidDataException("call without its marker");
                    var v = _stack[_stack.Count - 1]; _stack.RemoveAt(_stack.Count - 1);
                    if (v == CallMark || v == VoidMark) break;
                    args.Add(v);
                }
                return args;
            }

            private List<string> Args(int n) { var a = new List<string>(); for (int i = 0; i < n; i++) a.Add(Pop()); return a; }

            /// <summary>Decompiles ops [from, to) at the given indent.</summary>
            private void Block(int from, int to, int depth, bool last = false)
            {
                int i = from;
                while (i < to)
                {
                    // Black Ops II developer block: DevblockBegin jumps over code that only runs in developer builds - written as /# ... #/
                    if (_ops[i].Name == "DevblockBegin" && _stack.Count == 0)
                    {
                        int end = Idx(_ops[i].Target);
                        if (end <= i || end > to) throw new InvalidDataException("a developer block ends outside its block");
                        Emit(depth, "/#");
                        Block(i + 1, end, depth);
                        Emit(depth, "#/");
                        i = end;
                        continue;
                    }
                    // a loop starts here when a later jumpback (inside this block) comes back to this instruction
                    int back = -1;
                    for (int k = to - 1; k > i; k--) if (_ops[k].Name == "jumpback" && _ops[k].Target == _ops[i].Offset) { back = k; break; }
                    if (back > 0 && _stack.Count == 0) { i = Loop(i, back, depth); continue; }
                    // foreach ( [key,] value in array ) - the original's expansion of it, written back as the statement (after the loop test:
                    // a loop whose body starts with a foreach starts where the foreach does)
                    if (!_t6 && _stack.Count == 0 && _pendingLogic.Count == 0)
                    {
                        int fe = TryForeach(i, to, depth);
                        if (fe > 0) { i = fe; continue; }
                    }
                    // Black Ops II do { } while ( cond ); - a later conditional jump comes back to this instruction
                    int dw = -1;
                    for (int k = to - 1; k > i; k--) if (IsCondJump(_ops[k]) && _ops[k].Target == _ops[i].Offset) { dw = k; break; }
                    if (dw > 0 && _stack.Count == 0) { i = DoWhile(i, dw, depth); continue; }
                    i = Step(i, to, depth, last);
                }
            }

            private int Loop(int head, int back, int depth)
            {
                int exitIdx = back + 1;
                // while (cond): the condition is evaluated at the head and jumps past the jumpback when false
                int j = head; string cond = null;
                int save = _stack.Count;
                var probe = new List<string>(_stack);
                int scan = head;
                while (scan < back && !IsCondJump(_ops[scan]) && !IsStatementOp(_ops[scan])) scan++;
                if (scan < back && IsCondJump(_ops[scan]) && _ops[scan].Target == OffsetOf(exitIdx))
                {
                    for (j = head; j < scan; j++) Expr(j);
                    Settle(scan);
                    cond = Pop();
                    if (_ops[scan].Name == "JumpOnTrue") cond = "!" + Wrap(cond);
                    if (_stack.Count != 0) throw new InvalidDataException("values left after a loop test");
                    j = scan + 1;
                }
                else j = head;
                // what exists at the head is what exists after the loop: every way out (its test, a break) has removed what the body
                // made - a body ending in return never removes its own, and keeping those named the next variables wrong
                // (get_blended_difficulty read v0 after its loop, shown as v6)
                var atHead = new List<string>(_locals);
                _loops.Push((head, exitIdx, -1));
                // a for loop: when a jump in the body goes to the step at its end (a continue), the step must stay in the for header -
                // written as a while loop, a recompiled continue would skip the step
                int stepAt = -1;
                for (int k = j; k < back && stepAt < 0; k++)
                {
                    var jo = _ops[k];
                    // the step starts where a statement starts (a jump into the middle of one is something else)
                    // (the body may end in an if whose test jumps to the step: "if ( !x ) continue;" or one with nothing left in it)
                    if ((jo.Name == "jump" || IsCondJump(jo)) && _index.TryGetValue(jo.Target, out int t) && t > j && t < back && t > k && (IsStatementOp(_ops[t - 1]) || (!_t6 && IsCondJump(_ops[t - 1])) || (_t6 && (_ops[t - 1].Name == "inc" || _ops[t - 1].Name == "dec"))) && IsContinuePoint(t)) stepAt = t;
                }
                string step = null;
                if (stepAt > 0)
                {
                    // the step's text is read ahead of the body on a copy of the state (locals the body creates or removes must keep their
                    // order); the step itself runs again in its real place after the body
                    int mark = _out.Length;
                    var keep = new List<string>(_stack); var keepRef = _ref; var keepObj = _obj; var keepLocals = new List<string>(_locals); int keepNew = _newVar;
                    try
                    {
                        Block(stepAt, back, 0);
                        step = _out.ToString(mark, _out.Length - mark).Trim();
                        if (step.IndexOf('\n') >= 0 || !step.EndsWith(";", StringComparison.Ordinal)) throw new InvalidDataException("a for loop step that is not one simple statement");
                        step = step.Substring(0, step.Length - 1);
                    }
                    catch (InvalidDataException) when (!_t6)
                    {
                        // Ghosts / MW3 (read-only so far): show it as a while loop with the step at the end of its body
                        step = null; stepAt = -1;
                    }
                    finally
                    {
                        _out.Length = mark;
                        _stack.Clear(); _stack.AddRange(keep); _ref = keepRef; _obj = keepObj; _locals.Clear(); _locals.AddRange(keepLocals); _newVar = keepNew;
                    }
                }
                _loops.Pop(); _loops.Push((head, exitIdx, step != null ? stepAt : back));   // without a step, continue jumps to the closing jumpback
                if (step != null) Emit(depth, "for ( ; " + (cond ?? "") + "; " + step + " )");
                else if (cond != null) Emit(depth, "while ( " + cond + " )");
                else Emit(depth, "for ( ;; )");
                Emit(depth, "{");
                Block(j, step != null ? stepAt : back, depth + 1);
                if (step != null)
                {
                    // the step in its real place (its text is already in the header): keeps the locals in order
                    int mark = _out.Length;
                    Block(stepAt, back, 0);
                    _out.Length = mark;
                }
                _loops.Pop();
                Emit(depth, "}");
                if (!_t6) { _locals.Clear(); _locals.AddRange(atHead); }
                return exitIdx;
            }

            /// <summary>do { body } while ( test ); - the test is the run of value instructions right before the jump back.</summary>
            private int DoWhile(int head, int condJump, int depth)
            {
                int exitIdx = condJump + 1;
                int c = condJump;
                while (c > head && !IsStatementOp(_ops[c - 1]) && !IsCondJump(_ops[c - 1])) c--;
                if (c <= head) throw new InvalidDataException("a do-while loop without a body");
                _loops.Push((c, exitIdx, c));   // continue goes to the test
                Emit(depth, "do");
                Emit(depth, "{");
                Block(head, c, depth + 1);
                Emit(depth, "}");
                _loops.Pop();
                for (int k = c; k < condJump; k++) Expr(k);
                Settle(condJump);
                string v = Pop();
                if (_stack.Count != 0) throw new InvalidDataException("values left after a loop test");
                Emit(depth, "while ( " + (_ops[condJump].Name == "JumpOnTrue" ? v : Not(v)) + " );");
                return exitIdx;
            }

            private static bool IsLocalStore(GscOp o) => o.Name == "SetNewLocalVariableFieldCached0" || o.Name == "SetLocalVariableFieldCached0" || o.Name == "SetLocalVariableFieldCached";
            private static bool IsLocalEval(GscOp o) => o.Name.StartsWith("EvalLocalVariableCached", StringComparison.Ordinal);
            private static bool IsLocalClear(GscOp o) => o.Name == "ClearLocalVariableFieldCached0" || o.Name == "ClearLocalVariableFieldCached";
            private static int EvalIndex(GscOp o) => o.Name == "EvalLocalVariableCached" ? (int)o.Value : o.Name[o.Name.Length - 1] - '0';
            private static int StoreIndex(GscOp o) => o.Name == "SetLocalVariableFieldCached" ? (int)o.Value : 0;
            private static int ClearIndex(GscOp o) => o.Name == "ClearLocalVariableFieldCached" ? (int)o.Value : 0;

            /// <summary>
            /// foreach as the IW compilers expand it: array; store A; A getfirstarraykey; store K (CreateLocalVariable around it for the
            /// value and the body's variables); head: isdefined( K ) JumpOnFalse exit; V = A[K]; body; K = getnextarraykey( A, K );
            /// jumpback head; exit: A = undefined; and K = undefined when the key is the statement's own. Written back as
            /// foreach ( V in array ) / foreach ( K, V in array ). Returns the index after it, or -1 (nothing changed) when it is not one.
            /// </summary>
            private int TryForeach(int i, int to, int depth)
            {
                int s1 = i;
                while (s1 < to && !IsStatementOp(_ops[s1]) && !IsCondJump(_ops[s1]) && _ops[s1].Name != "CreateLocalVariable" && _ops[s1].Name != "RemoveLocalVariables" && _ops[s1].Name != "switch") s1++;
                if (s1 == i || s1 + 2 >= to || !IsLocalStore(_ops[s1]) || !IsLocalEval(_ops[s1 + 1]) || _ops[s1 + 2].Name != "CallBuiltin1" || _ops[s1 + 2].Text != "getfirstarraykey") return -1;
                int s2 = s1 + 3; while (s2 < to && _ops[s2].Name == "CreateLocalVariable") s2++;
                if (s2 >= to || !IsLocalStore(_ops[s2])) return -1;
                int h = s2 + 1; while (h < to && _ops[h].Name == "CreateLocalVariable") h++;
                if (h + 6 >= to || !IsLocalEval(_ops[h]) || _ops[h + 1].Name != "CallBuiltin1" || _ops[h + 1].Text != "isdefined" || _ops[h + 2].Name != "JumpOnFalse") return -1;
                if (!_index.TryGetValue(_ops[h + 2].Target, out int exit) || exit <= h + 6 || exit >= to) return -1;
                if (_ops[exit - 1].Name != "jumpback" || _ops[exit - 1].Target != _ops[h].Offset) return -1;
                int st = exit - 5;
                if (st < h + 6 || !IsLocalEval(_ops[st]) || !IsLocalEval(_ops[st + 1]) || _ops[st + 2].Name != "CallBuiltin2" || _ops[st + 2].Text != "getnextarraykey" || !IsLocalStore(_ops[st + 3])) return -1;
                if (!IsLocalEval(_ops[h + 3]) || _ops[h + 4].Name != "EvalLocalArrayCached" || !IsLocalStore(_ops[h + 5]) || !IsLocalClear(_ops[exit])) return -1;
                // the real thing on the live state, put back when something does not fit
                int mark = _out.Length; var keepLocals = new List<string>(_locals); int keepNew = _newVar; var keepRef = _ref; var keepObj = _obj; var keepLogic = new List<(int, string, string)>(_pendingLogic);
                var keepHints = _hints; int keepHintFrom = _hintFrom, keepSwitch = _switchExit; var keepIncDec = _incDec;
                try
                {
                    for (int k = i; k < s1; k++) Expr(k);
                    Settle(s1);
                    string arr = Pop();
                    if (_stack.Count != 0 || _out.Length != mark) throw new InvalidDataException("not a foreach");   // (a statement went by: waittillmatch ...)
                    string A = _ops[s1].Name == "SetNewLocalVariableFieldCached0" ? NewLocal(NameFor(_ops[s1])) : Local(StoreIndex(_ops[s1]));
                    if (Local(EvalIndex(_ops[s1 + 1])) != A) throw new InvalidDataException("not a foreach");
                    for (int k = s1 + 3; k < s2; k++) NewLocal(NameFor(_ops[k]));
                    string K = _ops[s2].Name == "SetNewLocalVariableFieldCached0" ? NewLocal(NameFor(_ops[s2])) : Local(StoreIndex(_ops[s2]));
                    for (int k = s2 + 1; k < h; k++) NewLocal(NameFor(_ops[k]));
                    if (K == A || Local(EvalIndex(_ops[h])) != K || Local(EvalIndex(_ops[h + 3])) != K || Local(_ops[h + 4].Value) != A) throw new InvalidDataException("not a foreach");
                    var head = new List<string>(_locals);
                    string V = _ops[h + 5].Name == "SetNewLocalVariableFieldCached0" ? NewLocal(NameFor(_ops[h + 5])) : Local(StoreIndex(_ops[h + 5]));
                    if (V == A || V == K) throw new InvalidDataException("not a foreach");
                    Emit(depth, "{");
                    int bodyAt = _out.Length;
                    _loops.Push((h, exit, st));
                    try { Block(h + 6, st, depth + 1); } finally { _loops.Pop(); }
                    string body = _out.ToString(bodyAt, _out.Length - bodyAt);
                    Emit(depth, "}");
                    _locals.Clear(); _locals.AddRange(head);   // a value made inside the body was removed there (or the body never gets here)
                    if (Local(EvalIndex(_ops[st])) != K || Local(EvalIndex(_ops[st + 1])) != A || Local(StoreIndex(_ops[st + 3])) != K || Local(ClearIndex(_ops[exit])) != A)
                        throw new InvalidDataException("not a foreach");
                    if (System.Text.RegularExpressions.Regex.IsMatch(body, @"\b" + A + @"\b")) throw new InvalidDataException("not a foreach");
                    bool keyCleared = exit + 1 < to && IsLocalClear(_ops[exit + 1]) && Local(ClearIndex(_ops[exit + 1])) == K;
                    bool usesKey = System.Text.RegularExpressions.Regex.IsMatch(body, @"\b" + K + @"\b");
                    bool own = keyCleared && !usesKey;   // the key is the statement's own: not written
                    _out.Insert(mark, new string('\t', depth) + "foreach ( " + (own ? "" : K + ", ") + V + " in " + arr + " )\r\n");
                    return own ? exit + 2 : exit + 1;
                }
                catch (Exception e) when (e is InvalidDataException || e is ArgumentOutOfRangeException || e is KeyNotFoundException || e is InvalidOperationException)
                {
                    _out.Length = mark; _locals.Clear(); _locals.AddRange(keepLocals); _newVar = keepNew; _ref = keepRef; _obj = keepObj;
                    _stack.Clear(); _pendingLogic.Clear(); _pendingLogic.AddRange(keepLogic);
                    _hints = keepHints; _hintFrom = keepHintFrom; _switchExit = keepSwitch; _incDec = keepIncDec;
                    return -1;
                }
            }

            private int OffsetOf(int idx) => idx < _ops.Count ? _ops[idx].Offset : _f.Offset + _f.Size;
            private static bool IsCondJump(GscOp o) => o.Name == "JumpOnFalse" || o.Name == "JumpOnTrue";
            private static bool IsStatementOp(GscOp o) => o.Name == "DecTop" || o.Name == "wait" || o.Name == "notify" || o.Name == "endon" || o.Name == "waittill" || o.Name.StartsWith("Set", StringComparison.Ordinal) || o.Name == "Return" || o.Name == "End" || o.Name == "jump" || o.Name == "jumpback";

            /// <summary>One instruction (or a whole if / switch it starts). Returns the next index.</summary>
            private int Step(int i, int to, int depth, bool lastBlock = false)
            {
                Settle(i);
                var o = _ops[i];
                switch (o.Name)
                {
                    case "JumpOnFalse":
                    case "JumpOnTrue":
                        {
                            string v = Pop();
                            string cond = o.Name == "JumpOnTrue" ? Not(v) : v;     // the if's condition (the jump skips its block)
                            if (_stack.Count != 0) throw new InvalidDataException("values left after an if test");
                            int target = Idx(o.Target);
                            // if ( x ) break; / continue; - the test jumps straight out of (or back into) the loop or switch when x holds -
                            // unless the code it skips ends by jumping there too: then it is "if ( !x ) { ...; continue; }" (as written: the
                            // variables of such a block belong to the loop, which the compiler takes from the block form)
                            string neg = o.Name == "JumpOnTrue" ? v : Not(v);
                            bool outTarget = (_loops.Count > 0 && (target == _loops.Peek().Exit || target == _loops.Peek().Head || IsContinuePoint(target))) || (_switchExit >= 0 && target == _switchExit);
                            bool sameEnd = !_t6 && outTarget && target - 1 > i + 1 && target - 1 < _ops.Count && _ops[target - 1].Name == "jump" && _ops[target - 1].Target == o.Target;
                            if (!sameEnd)
                            {
                                if (_loops.Count > 0 && target == _loops.Peek().Exit) { Statement(depth, "if ( " + neg + " )"); Emit(depth + 1, "break;"); return i + 1; }
                                if (_switchExit >= 0 && target == _switchExit) { Statement(depth, "if ( " + neg + " )"); Emit(depth + 1, "break;"); return i + 1; }
                                if (_loops.Count > 0 && (target == _loops.Peek().Head || IsContinuePoint(target))) { Statement(depth, "if ( " + neg + " )"); Emit(depth + 1, "continue;"); return i + 1; }
                            }
                            if (target <= i) throw new InvalidDataException("a conditional jump goes backwards");
                            if (target > to && target == _ops.Count - 1 && _ops[target].Name == "End")
                            {
                                Statement(depth, "if ( " + neg + " )");
                                Emit(depth + 1, "return;");
                                return i + 1;
                            }
                            if (target > to) throw new InvalidDataException("an if reaches past its block");
                            int thenEnd = target; int elseEnd = -1, next = -1; bool lastForm = false;
                            var last = target - 1 > i ? _ops[target - 1] : null;
                            // a jump closing the then part skips an else - unless something inside the then part also jumps to where the
                            // else would start: then that jump is the then part's own continue / break ("if ( a ) { if ( b ) continue; }")
                            bool innerToTarget = false;
                            if (last != null && last.Name == "jump")
                                for (int k = i + 1; k < target - 1 && !innerToTarget; k++)
                                    if ((IsCondJump(_ops[k]) || _ops[k].Name == "jump") && _ops[k].Target == o.Target) innerToTarget = true;
                            // "if ( a ) { continue; }" / "{ break; }": a then part that is only a jump out of the loop is no else
                            if (!_t6 && last != null && last.Name == "jump" && target - 1 == i + 1 && (IsLoopJump(last) || IsContinuePoint(Idx(last.Target)) || (_switchExit >= 0 && Idx(last.Target) == _switchExit))) innerToTarget = true;
                            // (a jump to right after itself skips an empty else - its code was developer-only: written "else { }" so it compiles back)
                            if (last != null && last.Name == "jump" && !innerToTarget && !sameEnd && (_t6 ? Idx(last.Target) > target : Idx(last.Target) >= target) && Idx(last.Target) <= to && !IsLoopJump(last)) { elseEnd = Idx(last.Target); thenEnd = target - 1; next = elseEnd; }
                            else if (!_t6 && last != null && last.Name == "End" && target - 2 > i && _ops[target - 2].Name == "RemoveLocalVariables" && target < to - 1 && _ops[to - 1].Name == "End" && StaysWithin(i + 1, target - 1))
                            {
                                // the last statement of a function (or of a last block) as an if / else: the original ends both parts with End
                                // instead of jumping to the end - the then part's variables removed right before it shows which form it was
                                lastForm = true; thenEnd = target - 1; elseEnd = to - 1; next = to;
                            }
                            else if (!_t6 && lastBlock && last != null && last.Name == "End" && target - 1 > i + 1 && target < to - 1 && _ops[to - 1].Name == "End" && !Makes(i + 1, target - 1) && StaysWithin(i + 1, target - 1) && StaysWithin(target, to - 1))
                            {
                                // the same in a last block without that sign, when the then part makes no variables: "if ( a ) { x; return; } y;
                                // return;" and the if / else are the same bytes, and only the if / else keeps an enclosing last if's End
                                lastForm = true; thenEnd = target - 1; elseEnd = to - 1; next = to;
                            }
                            else if (!_t6 && lastBlock && target == to && last != null && last.Name == "End" && target - 1 > i + 1
                                && _ops[target - 2].Name != "Return" && StaysWithin(i + 1, target - 1))
                            {
                                // the last statement of a last block as an if without else: its part ends with an End of its own too (the same
                                // bytes as a return there) - left out, so a last if / else inside it gets its own End, not this one.
                                // Keep it after a value return: the compiler does not add an implicit End after that return.
                                lastForm = true; thenEnd = target - 1;
                            }
                            Emit(depth, "if ( " + cond + " )");
                            var before = new List<string>(_locals);
                            var hints = _hints; int hintFrom = _hintFrom;
                            Emit(depth, "{"); Block(i + 1, thenEnd, depth + 1, lastForm); Emit(depth, "}");
                            // a part that ends in return / break / continue never reaches the code after it: its variables were never removed
                            bool thenOn = lastForm || !Aborts(i + 1, thenEnd);
                            var afterThen = new List<string>(_locals);
                            if (elseEnd > 0)
                            {
                                _locals.Clear(); _locals.AddRange(before);
                                if (thenOn) { _hints = afterThen; _hintFrom = before.Count; }
                                Emit(depth, "else"); Emit(depth, "{"); Block(target, elseEnd, depth + 1, lastForm); Emit(depth, "}");
                                _hints = hints; _hintFrom = hintFrom;
                                bool elseOn = !Aborts(target, elseEnd);
                                var afterElse = new List<string>(_locals);
                                _locals.Clear(); _locals.AddRange(thenOn ? afterThen : elseOn ? afterElse : before);
                                return next;
                            }
                            if (!thenOn) { _locals.Clear(); _locals.AddRange(before); }
                            return target;
                        }
                    case "jump":
                        {
                            if (_loops.Count > 0 && Idx(o.Target) == _loops.Peek().Exit) { Statement(depth, "break;"); return i + 1; }
                            if (_switchExit >= 0 && Idx(o.Target) == _switchExit) { Statement(depth, "break;"); return i + 1; }
                            if (_loops.Count > 0 && (Idx(o.Target) == _loops.Peek().Head || IsContinuePoint(Idx(o.Target)))) { Statement(depth, "continue;"); return i + 1; }
                            throw new InvalidDataException("a jump that is not an if / loop / switch exit");
                        }
                    case "jumpback":
                        {
                            if (_loops.Count > 0 && Idx(o.Target) == _loops.Peek().Head) { Statement(depth, "continue;"); return i + 1; }
                            throw new InvalidDataException("a jump back outside its loop");
                        }
                    case "switch":
                        {
                            string value = Pop();
                            int table = Idx(o.Target);
                            var es = _ops[table];
                            if (es.Name != "endswitch") throw new InvalidDataException("switch without its table");
                            int exit = table + 1;
                            Emit(depth, "switch ( " + value + " )"); Emit(depth, "{");
                            var cases = es.Cases.Select(c => (c.Case, Idx(c.Target))).OrderBy(c => c.Item2).ToList();
                            int outer = _switchExit; _switchExit = exit;
                            // every case starts with the variables the switch started with (one ending in return never removed its own); after
                            // the switch: what a case leaving by its break has (variables every case made stay - as an if / else's shared ones)
                            var atSwitch = new List<string>(_locals); List<string> afterSwitch = null;
                            for (int c = 0; c < cases.Count; c++)
                            {
                                int start = cases[c].Item2, end = c + 1 < cases.Count ? cases[c + 1].Item2 : table;
                                if (c + 1 < cases.Count && cases[c + 1].Item2 == start) { Emit(depth + 1, cases[c].Case == "default" ? "default:" : "case " + cases[c].Case + ":"); continue; }
                                Emit(depth + 1, cases[c].Case == "default" ? "default:" : "case " + cases[c].Case + ":");
                                if (!_t6) { _locals.Clear(); _locals.AddRange(atSwitch); }
                                Block(start, end, depth + 2);
                                if (!_t6 && end > start)
                                {
                                    var lastOp = _ops[end - 1];
                                    bool toExit = (lastOp.Name == "jump" && Idx(lastOp.Target) == exit) || (end == table && lastOp.Name != "End" && lastOp.Name != "Return" && lastOp.Name != "jump" && lastOp.Name != "jumpback");
                                    if (toExit && afterSwitch == null) afterSwitch = new List<string>(_locals);
                                }
                            }
                            if (!_t6) { _locals.Clear(); _locals.AddRange(afterSwitch ?? atSwitch); }
                            _switchExit = outer;
                            Emit(depth, "}");
                            return exit;
                        }
                    case "endswitch": return i + 1;
                }
                Expr(i, depth);
                return i + 1;
            }

            /// <summary>True when instruction t is where a for loop's step starts: from t to the loop's jump back there is only one
            /// simple statement (x++, x--, x = ...), so a jump to t is a continue.</summary>
            private bool IsContinuePoint(int t)
            {
                if (_loops.Count == 0) return false;
                var lp = _loops.Peek();
                if (_t6)
                {
                    // Black Ops II (measured on its own scripts, unchanged): one simple store from t to the jump back
                    int b6 = lp.Exit - 1;
                    if (t <= lp.Head || t >= b6) return false;
                    int sets = 0;
                    for (int k = t; k < b6; k++)
                    {
                        var n6 = _ops[k].Name;
                        if (IsCondJump(_ops[k]) || n6 == "jump" || n6 == "jumpback" || n6.StartsWith("Script", StringComparison.Ordinal) || n6 == "wait" || n6 == "notify") return false;
                        if (n6 == "SetVariableField" || n6.StartsWith("SetLocal", StringComparison.Ordinal) || n6.StartsWith("SetSelf", StringComparison.Ordinal) || n6.StartsWith("SetLevel", StringComparison.Ordinal) || n6 == "inc" || n6 == "dec") sets++;
                    }
                    return sets == 1;
                }
                // known: exactly there (a for loop's step, a foreach's getnextarraykey, a while / for ( ;; ) loop's closing jumpback - measured,
                // about 3000 MW3 continues jump to that one). Anything else is an if's end: "if ( a ) { ... } x delete(); [step]" is not a continue
                if (lp.Cont >= 0) return t == lp.Cont;
                // still finding a for loop's step: it is the one statement right before the jump back
                int back = lp.Exit - 1;
                if (t <= lp.Head || t >= back) return false;
                // right after a jump to the jump back it is the else part of an if (that jump skips it): a step is never skipped so
                if (_ops[t - 1].Name == "jump" && _index.TryGetValue(_ops[t - 1].Target, out int jt) && jt == back) return false;
                int statements = 0;
                for (int k = t; k < back; k++)
                {
                    var o = _ops[k]; var n = o.Name;
                    if (IsCondJump(o) || n == "jump" || n == "jumpback" || n == "switch" || n.EndsWith("Expr", StringComparison.Ordinal)) return false;
                    if (n == "RemoveLocalVariables" || n == "CreateLocalVariable") return false;   // a block's end / start, not a step
                    if (IsStatementOp(o) || (_t6 && (n == "inc" || n == "dec"))) statements++;   // (Black Ops II: i++ stores by itself)
                }
                // and a store (x = ..., x++): a step is written "for ( ; ; step )", which takes no wait / notify / plain call
                var endOp = _ops[back - 1].Name;
                bool store = endOp == "SetVariableField" || endOp.StartsWith("SetLocal", StringComparison.Ordinal) || endOp.StartsWith("SetSelf", StringComparison.Ordinal)
                             || endOp.StartsWith("SetLevel", StringComparison.Ordinal) || endOp.StartsWith("SetAnim", StringComparison.Ordinal) || (_t6 && (endOp == "inc" || endOp == "dec"));
                return statements == 1 && store;
            }

            private bool IsLoopJump(GscOp jump) => _loops.Count > 0 && (Idx(jump.Target) == _loops.Peek().Exit || Idx(jump.Target) == _loops.Peek().Head);

            /// <summary>True when no jump in ops [from, to) goes past <paramref name="to"/> (they could be one block ending there).</summary>
            private bool StaysWithin(int from, int to)
            {
                for (int k = from; k < to; k++)
                {
                    var o = _ops[k];
                    bool isBranch = IsCondJump(o) || o.Name == "jump" || o.Name == "JumpOnFalseExpr" || o.Name == "JumpOnTrueExpr" || o.Name == "switch";
                    if (isBranch && _index.TryGetValue(o.Target, out int t) && t > to && !(_loops.Count > 0 && (t == _loops.Peek().Exit || IsContinuePoint(t)))) return false;
                }
                return true;
            }

            /// <summary>True when ops [from, to) make a variable.</summary>
            private bool Makes(int from, int to)
            {
                for (int k = from; k < to; k++) { var n = _ops[k].Name; if (n == "CreateLocalVariable" || n == "SetNewLocalVariableFieldCached0" || n == "EvalNewLocalArrayRefCached0") return true; }
                return false;
            }

            /// <summary>True when ops [from, to) end by leaving: return, or a jump out (break / continue).</summary>
            private bool Aborts(int from, int to)
            {
                if (to <= from) return false;
                var n = _ops[to - 1].Name;
                if (!(n == "End" || n == "Return" || n == "jump" || n == "jumpback")) return false;
                // ... unconditionally: a jump in the range to its end means the last statement can be skipped ("x = 1; if ( a ) return;" goes
                // on) - taking such a part as leaving dropped its variables from the stack and named later ones wrong (entrance_to_enemy_zone)
                int end = OffsetOf(to);
                for (int k = from; k < to - 1; k++)
                {
                    var o = _ops[k];
                    // (not a jump nothing reaches: "return x; jump" - the compiler's jump over an else after a part that returned)
                    if (o.Target == end && (IsCondJump(o) || o.Name == "jump" || o.Name.EndsWith("Expr", StringComparison.Ordinal)) && !Unreachable(k)) return false;
                }
                return true;
            }

            /// <summary>An instruction nothing reaches: right after a return / End / unconditional jump, and no jump or case lands on it.
            /// (Our own compiled code leaves out a RemoveLocalVariables nothing reaches that the original writes; taking the jump before
            /// it as a way on kept a part's variable on the stack and named the next ones wrong - getstanddeathanim's v0 read as v1.)</summary>
            private bool Unreachable(int k)
            {
                if (k == 0) return false;
                string p = _ops[k - 1].Name;
                if (!(p == "Return" || p == "End" || p == "jump" || p == "jumpback")) return false;
                int at = OffsetOf(k);
                foreach (var o in _ops)
                {
                    if (o.Target == at) return false;
                    if (o.Cases != null) foreach (var c in o.Cases) if (c.Target == at) return false;
                }
                return true;
            }

            private readonly List<(int At, string Op, string Left)> _pendingLogic = new List<(int, string, string)>();

            /// <summary>Applies one instruction to the stack; statements are emitted at <paramref name="depth"/>.</summary>
            /// <summary>Finishes the && / || whose right side ends at instruction i.</summary>
            private void Settle(int i)
            {
                int at = OffsetOf(i);
                for (int k = _pendingLogic.Count - 1; k >= 0; k--)
                    if (_pendingLogic[k].At == at) { var p = _pendingLogic[k]; _pendingLogic.RemoveAt(k); Push(Wrap(p.Left) + " " + p.Op + " " + Wrap(Pop())); }
            }

            private static readonly Dictionary<string, string> Binary = new Dictionary<string, string>
            {
                { "plus", "+" }, { "minus", "-" }, { "multiply", "*" }, { "divide", "/" }, { "mod", "%" }, { "bit_or", "|" }, { "bit_and", "&" }, { "bit_ex_or", "^" },
                { "shift_left", "<<" }, { "shift_right", ">>" }, { "equality", "==" }, { "inequality", "!=" }, { "less", "<" }, { "greater", ">" },
                { "less_equal", "<=" }, { "greater_equal", ">=" }
            };

            private void Expr(int i, int depth = 0)
            {
                Settle(i);
                var o = _ops[i];
                string n = o.Name;
                switch (n)
                {
                    case "End": Statement(depth, "return;"); return;
                    case "Return": { var v = Pop(); Statement(depth, "return " + v + ";"); return; }
                    case "checkclearparams": case "clearparams": case "CastBool": return;
                    case "PreScriptCall": Push(CallMark); return;
                    case "voidCodepos": Push(VoidMark); return;
                    case "SafeCreateVariableFieldCached": NewLocal(o.Text); return;
                    case "CreateLocalVariable": NewLocal(NameFor(o)); return;
                case "Nop": return;
                case "GetHash": Push(o.Text); return;
                case "RealWait": { var t = Pop(); Statement(depth, "waitrealtime( " + t + " );"); return; }
                    case "RemoveLocalVariables": { int c = (int)o.Value; if (c > _locals.Count - _params.Count) throw new InvalidDataException("removes more locals than there are"); _locals.RemoveRange(_locals.Count - c, c); return; }
                    case "GetUndefined": Push("undefined"); return;
                    case "GetZero": Push("0"); return;
                    case "GetByte": case "GetUnsignedShort": case "GetInteger": Push(o.Value.ToString(CultureInfo.InvariantCulture)); return;
                    case "GetNegByte": case "GetNegUnsignedShort": Push("-" + o.Value.ToString(CultureInfo.InvariantCulture)); return;
                    case "GetFloat": Push(FloatText(o.Float)); return;
                    case "GetVector": Push("( " + string.Join(", ", o.Vector.Select(FloatText)) + " )"); return;
                    case "GetString": Push(Str(o.Text)); return;
                    case "GetIString": Push("&" + Str(o.Text)); return;
                    case "GetAnimation": Push("%" + o.Text); return;
                    case "GetAnimTree": Push("#animtree"); return;
                    case "GetSelf": Push("self"); return;
                    case "GetLevel": Push("level"); return;
                    case "GetGame": Push("game"); return;
                    case "GetAnim": Push("anim"); return;
                    case "GetThisthread": Push("thisthread"); return;
                    case "GetGameRef": _ref = "game"; return;
                    case "EmptyArray": Push("[]"); return;
                    case "GetLocalFunction": Push("::" + FuncName(o.Target)); return;
                    case "GetFarFunction": Push(GscPath(o.File) + "::" + o.Text); return;
                    case "GetBuiltinFunction": case "GetBuiltinMethod": Push("::" + o.Text); return;
                    case "GetSelfObject": _obj = "self"; return;
                    case "GetLevelObject": _obj = "level"; return;
                    case "GetAnimObject": _obj = "anim"; return;
                    case "CastFieldObject": _obj = Pop(); return;
                    case "EvalLocalVariableObjectCached": _obj = Local(o.Value); return;
                    case "EvalSelfFieldVariable": Push("self." + o.Text); return;
                    case "EvalLevelFieldVariable": Push("level." + o.Text); return;
                    case "EvalAnimFieldVariable": Push("anim." + o.Text); return;
                    case "EvalFieldVariable": Push(_obj + "." + o.Text); return;
                    case "EvalSelfFieldVariableRef": _ref = "self." + o.Text; return;
                    case "EvalLevelFieldVariableRef": _ref = "level." + o.Text; return;
                    case "EvalAnimFieldVariableRef": _ref = "anim." + o.Text; return;
                    case "EvalFieldVariableRef": _ref = _obj + "." + o.Text; return;
                    case "EvalLocalVariableCached0": case "EvalLocalVariableCached1": case "EvalLocalVariableCached2": case "EvalLocalVariableCached3": case "EvalLocalVariableCached4": case "EvalLocalVariableCached5":
                        Push(Local(n[n.Length - 1] - '0')); return;
                    case "EvalLocalVariableCached": Push(Local(o.Value)); return;
                    case "EvalLocalVariableRefCached0": _ref = Local(0); return;
                    case "EvalLocalVariableRefCached": _ref = Local(o.Value); return;
                    case "EvalLocalArrayRefCached0": _ref = Local(0) + "[" + Pop() + "]"; return;
                    case "EvalLocalArrayRefCached": _ref = Local(o.Value) + "[" + Pop() + "]"; return;
                    case "EvalNewLocalArrayRefCached0": { var v = NewLocal(NameFor(o)); _ref = v + "[" + Pop() + "]"; return; }
                    case "EvalLocalArrayCached": Push(Local(o.Value) + "[" + Pop() + "]"); return;
                    case "EvalArray": { var arr = Pop(); var key = Pop(); Push(arr + "[" + key + "]"); return; }
                    case "EvalArrayRef": { if (_ref == null) throw new InvalidDataException("array without its variable"); _ref = _ref + "[" + Pop() + "]"; return; }
                    case "ClearArray": { if (_ref == null) throw new InvalidDataException("array clear without its variable"); var key = Pop(); Statement(depth, _ref + "[" + key + "] = undefined;"); return; }
                    case "AddArray":
                        {
                            // an array literal is EmptyArray then one AddArray per element: written [ a, b, c ]
                            var v = Pop(); var arr = Pop();
                            if (arr == "[]") Push("[ " + v + " ]");
                            else if (arr.StartsWith("[ ", StringComparison.Ordinal) && arr.EndsWith(" ]", StringComparison.Ordinal)) Push(arr.Substring(0, arr.Length - 2) + ", " + v + " ]");
                            else throw new InvalidDataException("an array element added to something that is not an array literal");
                            return;
                        }
                    case "SetVariableField": { if (_incDec != null && _ref != null) { Statement(depth, _ref + _incDec + ";"); _ref = null; _incDec = null; return; } if (_ref == null) throw new InvalidDataException("assignment without its variable at 0x" + o.Offset.ToString("X4") + " after " + (i > 0 ? _ops[i - 1].Name : "") + "/" + (i > 1 ? _ops[i - 2].Name : "")); var v = Pop(); Statement(depth, _ref + " = " + v + ";"); _ref = null; return; }
                    case "SetLocalVariableFieldCached0": { var v = Pop(); Statement(depth, Local(0) + " = " + v + ";"); return; }
                    case "SetLocalVariableFieldCached": case "SafeSetVariableFieldCached": { var v = Pop(); Statement(depth, Local(o.Value) + " = " + v + ";"); return; }
                    case "SafeSetVariableFieldCached0": { var v = Pop(); Statement(depth, Local(0) + " = " + v + ";"); return; }
                    case "SetNewLocalVariableFieldCached0": { var v = Pop(); Statement(depth, NewLocal(NameFor(o)) + " = " + v + ";"); return; }
                    case "SetSelfFieldVariableField": { var v = Pop(); Statement(depth, "self." + o.Text + " = " + v + ";"); return; }
                    case "SetLevelFieldVariableField": { var v = Pop(); Statement(depth, "level." + o.Text + " = " + v + ";"); return; }
                    case "SetAnimFieldVariableField": { var v = Pop(); Statement(depth, "anim." + o.Text + " = " + v + ";"); return; }
                    case "ClearFieldVariable": Statement(depth, _obj + "." + o.Text + " = undefined;"); return;
                    case "ClearLocalVariableFieldCached0": Statement(depth, Local(0) + " = undefined;"); return;
                    case "ClearLocalVariableFieldCached": Statement(depth, Local(o.Value) + " = undefined;"); return;
                    // x++ compiles to: <reference> inc SetVariableField
                    case "inc": if (_ref == null) throw new InvalidDataException("++ without its variable"); if (_t6) { Statement(depth, _ref + "++;"); _ref = null; return; } _incDec = "++"; return;   // Black Ops II: Inc stores by itself
                    case "dec": if (_ref == null) throw new InvalidDataException("-- without its variable"); if (_t6) { Statement(depth, _ref + "--;"); _ref = null; return; } _incDec = "--"; return;
                    case "size": Push(Wrap(Pop()) + ".size"); return;
                    case "BoolNot": Push("!" + Wrap(Pop())); return;
                    case "BoolComplement": Push("~" + Wrap(Pop())); return;
                    case "vector": { var z = Pop(); var y = Pop(); var x = Pop(); Push("( " + x + ", " + y + ", " + z + " )"); return; }
                    case "JumpOnFalseExpr": case "JumpOnTrueExpr":
                        _pendingLogic.Add((o.Target, n == "JumpOnFalseExpr" ? "&&" : "||", Pop())); return;
                    case "DecTop": Statement(depth, Pop() + ";"); return;
                    case "wait": { var t = Pop(); Statement(depth, "wait " + t + ";"); return; }
                    case "waittillFrameEnd": Statement(depth, "waittillframeend;"); return;
                    case "notify": { var who = Pop(); var ev = Pop(); var args = ArgsToMark(); Statement(depth, who + " notify( " + string.Join(", ", new[] { ev }.Concat(args)) + " );"); return; }
                    case "endon": { var who = Pop(); var ev = Pop(); Statement(depth, who + " endon( " + ev + " );"); return; }
                    case "waittill":
                        {
                            var who = Pop(); var ev = Pop();
                            var vars = new List<string>();
                            int k = i + 1;
                            // the variables may be created right there (CreateLocalVariable between the waittill and its stores): name them the
                            // way the creates that follow will (they still run as normal instructions after this statement)
                            var ahead = new List<string>(_locals); int made = 0;
                            while (k < _ops.Count && (_ops[k].Name == "SafeSetWaittillVariableFieldCached" || _ops[k].Name == "CreateLocalVariable"))
                            {
                                if (_ops[k].Name == "CreateLocalVariable") ahead.Add(NameFor(_ops[k]) ?? "v" + (_newVar + made++));
                                else { int at = ahead.Count - 1 - (int)_ops[k].Value; if (at < 0 || at >= ahead.Count) throw new InvalidDataException("local variable " + _ops[k].Value + " is not there"); vars.Add(ahead[at]); }
                                k++;
                            }
                            Statement(depth, who + " waittill( " + string.Join(", ", new[] { ev }.Concat(vars)) + " );");
                            return;
                        }
                    case "SafeSetWaittillVariableFieldCached": return;   // written with its waittill
                    case "waittillmatch":
                        {
                            var who = Pop(); var ev = Pop();
                            if (!_t6 && o.Value == 0) { Statement(depth, who + " waittillmatch( " + ev + " );"); return; }   // nothing to match
                            var m = Pop(); Statement(depth, who + " waittillmatch( " + ev + ", " + m + " );"); return;
                        }
                    case "waittillmatch2": return;
                }
                if (Binary.TryGetValue(n, out var sym)) { var b = Pop(); var a = Pop(); Push(Wrap(a) + " " + sym + " " + Wrap(b)); return; }
                if (n.StartsWith("CallBuiltin", StringComparison.Ordinal))
                {
                    bool method = n.StartsWith("CallBuiltinMethod", StringComparison.Ordinal), pointer = n.EndsWith("Pointer", StringComparison.Ordinal);
                    int argc = pointer || n == "CallBuiltin" || n == "CallBuiltinMethod" ? (pointer ? (int)o.Value : o.Flag) : n[n.Length - 1] - '0';
                    string fn = pointer ? "[[ #builtin " + Pop() + " ]]" : o.Text;
                    string who = method ? Pop() + " " : "";
                    var bargs = Args(argc);
                    if (n == "CallBuiltin" || n == "CallBuiltinMethod") DropMarkT6();
                    Push(who + fn + "( " + string.Join(", ", bargs) + " )");
                    return;
                }
                if (n.StartsWith("Script", StringComparison.Ordinal))
                {
                    bool method = n.Contains("Method"), thread = n.Contains("Thread"), child = n.Contains("ChildThread"), pointer = n.EndsWith("Pointer", StringComparison.Ordinal);
                    string fn;
                    if (pointer) fn = "[[ " + Pop() + " ]]";
                    else if (n.Contains("Far")) fn = o.File == null ? o.Text : GscPath(o.File) + "::" + o.Text;   // no script = a function of this script
                    else fn = FuncName(o.Target);
                    string who = method ? Pop() + " " : "";
                    List<string> args;
                    if (thread) { args = Args(pointer ? (int)o.Value : o.Flag); DropMarkT6(); }
                    else if (n.EndsWith("2", StringComparison.Ordinal)) args = new List<string>();
                    else args = ArgsToMark();
                    Push(who + (thread ? (child ? "childthread " : "thread ") : "") + fn + "( " + string.Join(", ", args) + " )");
                    return;
                }
                throw new InvalidDataException("no rule yet for " + n);
            }
        }
    }
}
