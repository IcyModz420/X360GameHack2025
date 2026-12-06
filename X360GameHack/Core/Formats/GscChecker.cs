using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace X360GameHack.Core.Formats
{
    public enum GscSeverity { Error, Warning, Info }

    public sealed class GscIssue
    {
        public int Line, Column, Offset, Length;
        public GscSeverity Severity;
        public string Message = "";
        public override string ToString() => Severity + " line " + Line + ":" + Column + " " + Message;
    }

    /// <summary>What the checker may know beyond the script itself.</summary>
    public sealed class GscCheckContext
    {
        /// <summary>Functions of other scripts by include path ("maps\_utility" - backslashes, no extension), name -> parameter count.
        /// Null when no index is known: then calls into other scripts are not judged.</summary>
        public Func<string, IReadOnlyDictionary<string, int>> Script;
        /// <summary>Every indexed script (path -> functions), for "it is in maps\_utility - add #include" hints. Optional.</summary>
        public Func<IEnumerable<KeyValuePair<string, IReadOnlyDictionary<string, int>>>> AllScripts;
        public HashSet<string> BuiltinFunctions = GscBuiltinsWaw.Functions;
        public HashSet<string> BuiltinMethods = GscBuiltinsWaw.Methods;
    }

    /// <summary>
    /// GSC / CSC syntax and logic checker (Call of Duty 4 / World at War / Black Ops script language): a full lexer and
    /// recursive-descent parser of the grammar, then checks the game's compiler makes (unknown variables, break outside a
    /// loop, duplicate functions and cases, assignment used as a test...) and mistakes that crash or freeze a game in play
    /// (a loop that never waits, unknown functions, too many arguments, code after return). Proven against every stock
    /// World at War script (the real game compiles them all, so a correct checker reports no error on any of them).
    /// </summary>
    public static class GscChecker
    {
        // ------------------------------------------------------------------ tokens

        private enum T { Ident, Path, Number, String, LocString, Op, Directive, DevBegin, DevEnd, End }

        private sealed class Tok
        {
            public T Kind; public string Text; public int Offset, Line, Col;
            public override string ToString() => Kind + " '" + Text + "'";
        }

        private static readonly string[] Ops3 = { "<<=", ">>=" };
        // "[[" / "]]" are NOT single tokens: a[b[i]] ends in "]]" too. The parser reads a function-pointer call from two
        // touching brackets where a call can start.
        private static readonly string[] Ops2 = { "::", "++", "--", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "==", "!=", "<=", ">=", "&&", "||", "<<", ">>" };

        private static List<Tok> Lex(string s, List<GscIssue> issues)
        {
            var toks = new List<Tok>();
            int i = 0, line = 1, lineStart = 0, n = s.Length;
            int nul = s.IndexOf('\0');
            if (nul >= 0) n = nul;                       // the game reads a script as C text: it ends at the first zero byte
            var starts = new List<int> { 0 };
            for (int k = 0; k < n; k++) if (s[k] == '\n') starts.Add(k + 1);
            void Add(T k, int start, int end) => toks.Add(new Tok { Kind = k, Text = s.Substring(start, end - start), Offset = start, Line = line, Col = start - lineStart + 1 });
            void Err(int at, int len, string msg)
            {
                int li = starts.BinarySearch(at); if (li < 0) li = ~li - 1;
                issues.Add(new GscIssue { Severity = GscSeverity.Error, Offset = at, Length = Math.Max(1, len), Line = li + 1, Column = at - starts[li] + 1, Message = msg });
            }
            while (i < n)
            {
                char c = s[i];
                if (c == '\n') { line++; lineStart = i + 1; i++; continue; }
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '/' && i + 1 < n && s[i + 1] == '/') { while (i < n && s[i] != '\n') i++; continue; }
                if (c == '/' && i + 1 < n && s[i + 1] == '*')
                {
                    int e = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (e < 0) { issues.Add(new GscIssue { Severity = GscSeverity.Warning, Offset = i, Length = 2, Line = line, Column = i - lineStart + 1, Message = "This /* comment is never closed with */ - everything after it is ignored." }); e = n - 2; }
                    for (int k = i; k < e + 2 && k < n; k++) if (s[k] == '\n') { line++; lineStart = k + 1; }
                    i = Math.Min(n, e + 2); continue;
                }
                if (c == '/' && i + 1 < n && s[i + 1] == '#') { Add(T.DevBegin, i, i + 2); i += 2; continue; }
                if (c == '#' && i + 1 < n && s[i + 1] == '/') { Add(T.DevEnd, i, i + 2); i += 2; continue; }
                if (c == '#')
                {
                    int e = i + 1; while (e < n && (char.IsLetterOrDigit(s[e]) || s[e] == '_')) e++;
                    if (e == i + 1) { Err(i, 1, "A lone # is not valid here."); i++; continue; }
                    Add(T.Directive, i, e); i = e; continue;
                }
                if (c == '"' || (c == '&' && i + 1 < n && s[i + 1] == '"'))
                {
                    int start = i; i += c == '&' ? 2 : 1;
                    bool closed = false;
                    while (i < n)
                    {
                        if (s[i] == '\\' && i + 1 < n) { i += 2; continue; }
                        if (s[i] == '"') { closed = true; i++; break; }
                        if (s[i] == '\n') break;
                        i++;
                    }
                    if (!closed) Err(start, i - start, "This text in quotes is never closed - add the closing \" on the same line.");
                    Add(c == '&' ? T.LocString : T.String, start, i); continue;
                }
                if (char.IsDigit(c) || (c == '.' && i + 1 < n && char.IsDigit(s[i + 1])))
                {
                    int e = i;
                    if (c == '0' && i + 1 < n && (s[i + 1] == 'x' || s[i + 1] == 'X')) { e += 2; while (e < n && Uri.IsHexDigit(s[e])) e++; }
                    else
                    {
                        while (e < n && char.IsDigit(s[e])) e++;
                        if (e < n && s[e] == '.') { e++; while (e < n && char.IsDigit(s[e])) e++; }
                        if (e < n && (s[e] == 'e' || s[e] == 'E') && e + 1 < n && (char.IsDigit(s[e + 1]) || ((s[e + 1] == '-' || s[e + 1] == '+') && e + 2 < n && char.IsDigit(s[e + 2])))) { e += 2; while (e < n && char.IsDigit(s[e])) e++; }
                        if (e < n && (s[e] == 'f')) e++;
                    }
                    if (e < n && (char.IsLetter(s[e]) || s[e] == '_')) { int b = e; while (e < n && (char.IsLetterOrDigit(s[e]) || s[e] == '_')) e++; Err(i, e - i, "\"" + s.Substring(i, e - i) + "\" is not a valid number or name (names cannot start with a digit)."); }
                    Add(T.Number, i, e); i = e; continue;
                }
                if (char.IsLetter(c) || c == '_')
                {
                    int e = i; bool path = false;
                    while (e < n && (char.IsLetterOrDigit(s[e]) || s[e] == '_' || s[e] == '\\' || (s[e] == '/' && e + 1 < n && (char.IsLetter(s[e + 1]) || s[e + 1] == '_') && path)))
                    { if (s[e] == '\\') path = true; e++; }
                    Add(path ? T.Path : T.Ident, i, e); i = e; continue;
                }
                bool op = false;
                foreach (var o in Ops3) if (string.CompareOrdinal(s, i, o, 0, 3) == 0) { Add(T.Op, i, i + 3); i += 3; op = true; break; }
                if (op) continue;
                foreach (var o in Ops2) if (string.CompareOrdinal(s, i, o, 0, 2) == 0) { Add(T.Op, i, i + 2); i += 2; op = true; break; }
                if (op) continue;
                if ("+-*/%&|^~!=<>?:;,.()[]{}".IndexOf(c) >= 0) { Add(T.Op, i, i + 1); i++; continue; }
                Err(i, 1, c == '\'' ? "Text goes in double quotes \"like this\" - GSC has no single quotes." : c == '@' || c == '$' || c == '`' ? "The character '" + c + "' is not valid in a script." : "The character '" + c + "' is not valid in a script.");
                i++;
            }
            toks.Add(new Tok { Kind = T.End, Text = "", Offset = n, Line = line, Col = n - lineStart + 1 });
            return toks;
        }

        private static int LineOf(string s, int at) { int l = 1; for (int i = 0; i < at && i < s.Length; i++) if (s[i] == '\n') l++; return l; }
        private static int ColOf(string s, int at) { int i = Math.Min(at, s.Length); int b = s.LastIndexOf('\n', Math.Max(0, i - 1)); return i - b; }

        // ------------------------------------------------------------------ syntax tree (just what the checks need)

        private sealed class Func
        {
            public string Name = ""; public Tok At; public List<string> Params = new List<string>();
            public HashSet<string> Assigned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public List<Tok> Reads = new List<Tok>();
        }

        private sealed class Call { public Tok At; public string Name = ""; public string Path; public int Args; public bool Method; public bool Pointer; public bool Dev; }

        private sealed class Parser
        {
            private readonly List<Tok> _t; private int _p; private readonly string _src;
            public readonly List<GscIssue> Issues;
            public readonly List<Func> Funcs = new List<Func>();
            public readonly List<string> Includes = new List<string>();
            public readonly List<Call> Calls = new List<Call>();
            public readonly HashSet<string> PointerRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            private Func _f; private int _loops, _switches, _dev;   // _dev > 0 inside /# #/ (developer code: stripped from retail builds)
            private bool _sawFunction;

            public Parser(List<Tok> t, string src, List<GscIssue> issues) { _t = t; _src = src; Issues = issues; }

            private Tok Cur => _t[_p];
            private Tok Peek(int k = 1) => _t[Math.Min(_t.Count - 1, _p + k)];
            private bool Is(string op)
            {
                if (op == "[[" || op == "]]") return Cur.Kind == T.Op && Cur.Text == op.Substring(1) && Peek().Kind == T.Op && Peek().Text == op.Substring(1);   // stock scripts also write [ [ f ] ]
                return Cur.Kind == T.Op && Cur.Text == op;
            }
            private void TakeDouble(string op, string what) { if (!Is(op)) Fail("Expected \"" + op + "\" " + what); Next(); Next(); }
            private bool IsWord(string w) => Cur.Kind == T.Ident && string.Equals(Cur.Text, w, StringComparison.OrdinalIgnoreCase);
            private Tok Next() { var t = Cur; if (_p < _t.Count - 1) _p++; return t; }

            private sealed class Bail : Exception { }

            public void Report(GscSeverity sev, Tok at, string msg, int len = 0)
                => Issues.Add(new GscIssue { Severity = sev, Offset = at.Offset, Length = Math.Max(1, len > 0 ? len : at.Text.Length), Line = at.Line, Column = at.Col, Message = msg });

            private void Fail(string msg) { Report(GscSeverity.Error, Cur, msg + (Cur.Kind == T.End ? " (the script ended)" : " - found \"" + Cur.Text + "\".")); throw new Bail(); }

            private void Expect(string op, string what)
            {
                if (Is(op)) { Next(); return; }
                if (op == ";") { var prev = _t[Math.Max(0, _p - 1)]; Report(GscSeverity.Error, prev, "Missing ; after this " + what + "."); throw new Bail(); }
                Fail("Expected \"" + op + "\" " + what);
            }

            public void ParseFile()
            {
                while (Cur.Kind != T.End)
                {
                    try { TopLevel(); }
                    catch (Bail) { Recover(true); }
                }
            }

            private void TopLevel()
            {
                if (Cur.Kind == T.Directive)
                {
                    var d = Next();
                    string w = d.Text.ToLowerInvariant();
                    if (w == "#include")
                    {
                        if (_sawFunction) Report(GscSeverity.Warning, d, "#include lines belong at the top of the script, before any function.");
                        if (Cur.Kind != T.Path && Cur.Kind != T.Ident) Fail("#include needs a script path like maps\\_utility");
                        Includes.Add(Next().Text);
                        Expect(";", "#include line");
                        return;
                    }
                    if (w == "#using_animtree")
                    {
                        Expect("(", "after #using_animtree"); if (Cur.Kind != T.String) Fail("#using_animtree needs the animtree name in quotes"); Next(); Expect(")", "to close #using_animtree"); Expect(";", "#using_animtree line");
                        return;
                    }
                    Report(GscSeverity.Error, d, "Unknown directive " + d.Text + " (expected #include or #using_animtree).");
                    throw new Bail();
                }
                if (Cur.Kind == T.DevBegin) { Next(); _dev++; try { while (Cur.Kind != T.DevEnd && Cur.Kind != T.End) { try { TopLevel(); } catch (Bail) { Recover(true); } } } finally { _dev--; } if (Cur.Kind == T.DevEnd) Next(); else Report(GscSeverity.Error, Cur, "A /# developer block is never closed with #/."); return; }
                if (Cur.Kind == T.DevEnd) { Report(GscSeverity.Error, Cur, "#/ without a /# before it."); Next(); return; }
                if (Is("}")) { Report(GscSeverity.Error, Cur, "This } has no { before it to close - one } too many (or a { missing above)."); Next(); return; }
                if (Cur.Kind != T.Ident) Fail("Expected a function definition like  name(params) { ... }");
                if ((IsWord("include") || IsWord("using_animtree")) && (Peek().Kind == T.Path || Peek().Kind == T.Ident || (Peek().Kind == T.Op && Peek().Text == "(")))
                { Report(GscSeverity.Error, Cur, "Did you mean #" + Cur.Text.ToLowerInvariant() + "? The # is missing."); throw new Bail(); }
                FunctionDef();
            }

            private void FunctionDef()
            {
                var f = new Func { At = Cur, Name = Next().Text };
                _sawFunction = true;
                Expect("(", "after the function name " + f.Name);
                if (!Is(")"))
                    while (true)
                    {
                        if (Cur.Kind != T.Ident) Fail("Expected a parameter name");
                        var p = Next();
                        if (f.Params.Contains(p.Text, StringComparer.OrdinalIgnoreCase)) Report(GscSeverity.Error, p, "Parameter " + p.Text + " is named twice.");
                        f.Params.Add(p.Text);
                        if (Is(",")) { Next(); continue; }
                        break;
                    }
                Expect(")", "to close the parameter list of " + f.Name);
                if (!Is("{")) Fail("Expected { to start the body of " + f.Name);
                _f = f; _loops = 0; _switches = 0;
                Funcs.Add(f);
                Block();
                _f = null;
            }

            /// <summary>
            /// Skips to a likely restart point after an error. Inside a block it stops after a ; or a whole skipped { } and
            /// never eats the } that closes the block it is in; at the top it stops at the next function name starting a line.
            /// </summary>
            private void Recover(bool topLevel)
            {
                int depth = 0;
                while (Cur.Kind != T.End)
                {
                    if (Is("{")) { depth++; Next(); continue; }
                    if (Is("}"))
                    {
                        if (depth == 0) { if (topLevel) { Next(); continue; } return; }
                        depth--; Next();
                        if (depth == 0 && !topLevel) return;
                        continue;
                    }
                    if (Is(";") && depth == 0 && !topLevel) { Next(); return; }
                    if (topLevel && depth == 0 && Cur.Kind == T.Ident && Peek().Kind == T.Op && Peek().Text == "(" && (_p == 0 || _t[_p - 1].Line < Cur.Line)) return;
                    Next();
                }
            }

            /// <summary>A statement inside a loop of statements: after an error, recover and always move on.</summary>
            private void SafeStatement()
            {
                int before = _p;
                try { Statement(); }
                catch (Bail) { Recover(false); if (_p == before) Next(); }
            }

            private bool Block()
            {
                var open = Cur;
                Expect("{", "to start a block");
                bool ended = false; Tok endedBy = null; bool warned = false;
                while (!Is("}"))
                {
                    if (Cur.Kind == T.End) { Report(GscSeverity.Error, open, "This { is never closed with }."); throw new Bail(); }
                    if (ended && !warned && Cur.Kind != T.DevEnd) { Report(GscSeverity.Warning, Cur, "This line can never run - it comes after " + endedBy.Text + "."); warned = true; }
                    var first = Cur;
                    int before = _p; bool stops = false;
                    try { stops = Statement(); }
                    catch (Bail) { Recover(false); if (_p == before) Next(); }
                    if (stops && !ended) { ended = true; endedBy = first; }
                }
                Next();
                return ended;
            }

            /// <summary>One statement. True when control never goes past it (return / break / continue).</summary>
            private bool Statement()
            {
                if (Is("{")) return Block();
                if (Is(";")) { Next(); return false; }
                if (Cur.Kind == T.DevBegin)
                {
                    var open = Next();
                    _dev++;
                    try
                    {
                        while (Cur.Kind != T.DevEnd)
                        {
                            if (Cur.Kind == T.End) { Report(GscSeverity.Error, open, "This /# developer block is never closed with #/."); throw new Bail(); }
                            SafeStatement();
                        }
                    }
                    finally { _dev--; }
                    Next();
                    return false;
                }
                if (Cur.Kind == T.Ident)
                {
                    string w = Cur.Text.ToLowerInvariant();
                    switch (w)
                    {
                        case "if":
                            {
                                Next(); Expect("(", "after if"); Condition("if"); Expect(")", "to close the if test");
                                EmptyBody("if");
                                bool a = Statement();
                                if (IsWord("else")) { Next(); EmptyBody("else"); bool b = Statement(); return a && b; }
                                return false;
                            }
                        case "else": Fail("else without an if before it"); return false;
                        case "while":
                            {
                                var at = Next(); Expect("(", "after while");
                                int condStart = _p; bool always = ConstantTrue(); Condition("while"); Expect(")", "to close the while test");
                                EmptyBody("while");
                                Loop(at, always);
                                return false;
                            }
                        case "for":
                            {
                                var at = Next(); Expect("(", "after for");
                                if (!Is(";")) SimpleList();
                                Expect(";", "first part of the for");
                                bool always = Is(";");
                                if (!Is(";")) Condition("for");
                                Expect(";", "test of the for");
                                if (!Is(")")) SimpleList();
                                Expect(")", "to close the for");
                                EmptyBody("for");
                                Loop(at, always);
                                return false;
                            }
                        case "foreach":
                            {
                                var at = Next(); Expect("(", "after foreach");
                                if (Cur.Kind != T.Ident) Fail("Expected a variable name in foreach");
                                Assign(Next().Text);
                                if (Is(",")) { Next(); if (Cur.Kind != T.Ident) Fail("Expected a variable name in foreach"); Assign(Next().Text); }
                                if (!IsWord("in")) Fail("Expected \"in\" in foreach");
                                Next(); Expr(); Expect(")", "to close the foreach");
                                Loop(at, false);
                                return false;
                            }
                        case "do":
                            {
                                var at = Next(); Loop(at, false, true);
                                if (!IsWord("while")) Fail("Expected while after the do { } block");
                                Next(); Expect("(", "after while"); Condition("while"); Expect(")", "to close the while test"); Expect(";", "do-while");
                                return false;
                            }
                        case "switch":
                            {
                                Next(); Expect("(", "after switch"); Expr(); Expect(")", "to close the switch");
                                SwitchBody();
                                return false;
                            }
                        case "case":
                        case "default":
                            Fail((w == "case" ? "case" : "default") + " outside a switch"); return false;
                        case "break":
                            {
                                var t = Next();
                                if (_loops == 0 && _switches == 0) Report(GscSeverity.Error, t, "break is only allowed inside a loop or a switch.");
                                Expect(";", "break");
                                return true;
                            }
                        case "continue":
                            {
                                var t = Next();
                                if (_loops == 0) Report(GscSeverity.Error, t, "continue is only allowed inside a loop.");
                                Expect(";", "continue");
                                return true;
                            }
                        case "return":
                            Next();
                            if (!Is(";")) Expr();
                            Expect(";", "return");
                            return true;
                        case "wait":
                            {
                                var t = Next();
                                if (Is(";")) { Report(GscSeverity.Error, t, "wait needs a time, like  wait 0.05;"); Next(); return false; }
                                Expr(); Expect(";", "wait");
                                return false;
                            }
                        case "waittillframeend":
                        case "breakpoint":
                            Next(); Expect(";", w); return false;
                    }
                }
                ExpressionStatement();
                return false;
            }

            private bool IsLineStartOf(int idx) => idx <= 0 || _t[idx - 1].Line < _t[idx].Line;

            private void EmptyBody(string what)
            {
                if (Is(";")) Report(GscSeverity.Warning, Cur, "The ; right after " + what + " ends it - the block below runs every time. Remove this ;.");
            }

            private void SwitchBody()
            {
                Expect("{", "to start the switch");
                _switches++;
                var seen = new HashSet<string>(); bool hasDefault = false;
                while (!Is("}"))
                {
                    if (Cur.Kind == T.End) { Report(GscSeverity.Error, Cur, "The switch is never closed with }."); throw new Bail(); }
                    if (IsWord("case"))
                    {
                        var at = Next();
                        int start = _p; Expr();
                        string key = string.Join(" ", _t.Skip(start).Take(_p - start).Select(x => x.Text));
                        if (!seen.Add(key)) Report(GscSeverity.Error, at, "case " + key + " appears twice in this switch.");
                        Expect(":", "after the case value");
                        continue;
                    }
                    if (IsWord("default"))
                    {
                        var at = Next();
                        if (hasDefault) Report(GscSeverity.Error, at, "This switch has two default: parts.");
                        hasDefault = true;
                        Expect(":", "after default");
                        continue;
                    }
                    SafeStatement();
                }
                Next();
                _switches--;
            }

            private bool ConstantTrue()
            {
                var a = Cur; var b = Peek();
                if (b.Kind == T.Op && b.Text == ")")
                    return (a.Kind == T.Number && a.Text != "0" && a.Text != "0.0") || (a.Kind == T.Ident && string.Equals(a.Text, "true", StringComparison.OrdinalIgnoreCase));
                return false;
            }

            private void Loop(Tok at, bool always, bool doBlock = false)
            {
                int callsBefore = Calls.Count, start = _p;
                _loops++;
                if (doBlock) Block(); else Statement();
                _loops--;
                if (!always) return;
                bool waits = false, exits = false, calls = Calls.Count > callsBefore;
                int depth = 0;
                for (int k = start; k < _p; k++)
                {
                    var t = _t[k];
                    if (t.Kind != T.Ident) continue;
                    string w = t.Text.ToLowerInvariant();
                    if (w == "wait" || w == "waittill" || w == "waittillmatch" || w == "waittillframeend" || w == "waittill_any" || w == "waittill_either" || w.StartsWith("waittill_", StringComparison.Ordinal)) waits = true;
                    if (w == "return") exits = true;
                    if (w == "break" && depth == 0) exits = true;
                }
                if (waits) return;
                if (!calls && !exits) Report(GscSeverity.Error, at, "This loop runs forever and never waits - the game stops with \"potential infinite loop in script\". Add a wait (for example  wait 0.05;) inside it.");
                else if (!exits) Report(GscSeverity.Warning, at, "This loop runs forever and nothing in it waits directly - unless a function it calls waits, the game freezes (\"potential infinite loop in script\"). Add a wait inside it.");
            }

            private void Condition(string what)
            {
                int start = _p;
                var e = Expr(allowAssign: true);
                if (e == "assign") Report(GscSeverity.Error, _t[start], "A single = sets a value; to compare inside this " + what + " use ==.");
            }

            private void SimpleList()
            {
                while (true) { SimpleStatement(); if (Is(",")) { Next(); continue; } break; }
            }

            private static readonly string[] StatementWords = { "if", "else", "while", "for", "foreach", "switch", "case", "default", "break", "continue", "return", "wait", "waittillframeend", "thread", "childthread" };
            public static readonly string[] KeywordList = { "thread", "childthread", "return", "wait", "break", "continue", "self", "level", "undefined" };

            private void ExpressionStatement()
            {
                var first = Cur;
                // a misspelled keyword at the start of a line: "retrun x;", "whlie(x) {", "brake;"
                if (first.Kind == T.Ident && !IsKeyword(first.Text) && first.Text.Length >= 3)
                {
                    string near = Closest(first.Text, StatementWords, 2);
                    var nx = Peek(); var nx2 = Peek(2);
                    // normal code that starts with a name: obj method(), obj thread f(), obj [[f]](), x = .., x.f, x[i], x++, path::f()
                    bool methodCall = (nx.Kind == T.Ident || nx.Kind == T.Path) && ((nx2.Kind == T.Op && (nx2.Text == "(" || nx2.Text == "::")) || string.Equals(nx.Text, "thread", StringComparison.OrdinalIgnoreCase) || string.Equals(nx.Text, "childthread", StringComparison.OrdinalIgnoreCase));
                    bool code = methodCall || (nx.Kind == T.Op && nx.Text != ";" && nx.Text != "(" && nx.Text != "{" && nx.Text != ":");
                    if (near != null && !code)
                    {
                        bool flag = true;
                        if (nx.Kind == T.Op && nx.Text == "(")
                        {
                            // whlie(x) { ... } - a call shape is only a typo when a { block follows it
                            int save = _p;
                            try { SimpleStatement(); flag = Is("{") && (near == "if" || near == "while" || near == "for" || near == "foreach" || near == "switch"); }
                            catch (Bail) { flag = false; }
                            _p = save;
                        }
                        if (flag) { Report(GscSeverity.Error, first, "\"" + first.Text + "\" is not a GSC word - did you mean " + near + "?"); throw new Bail(); }
                    }
                }
                SimpleStatement();
                if (Is("{")) { Report(GscSeverity.Error, Cur, "A { block cannot follow a call - if this was meant to be an if / while / for, check its spelling."); throw new Bail(); }
                Expect(";", "line");
            }

            /// <summary>An assignment, a call, or ++ / --. Anything else does nothing and the game's compiler refuses it.</summary>
            private void SimpleStatement()
            {
                var first = Cur;
                int callsBefore = Calls.Count;
                string kind = Expr(allowAssign: true, statement: true);
                if (kind == "assign" || kind == "incdec" || kind == "call") return;
                if (kind == "compare") { Report(GscSeverity.Error, first, "This line only compares (==) and then throws the answer away - did you mean = to set the value?"); return; }
                Report(GscSeverity.Error, first, "This line does nothing - a line must set a value, call a function, or use ++ / --.");
            }

            // ---------------- expressions; returns the kind of the top node: "assign", "incdec", "call" or "value"

            private string Expr(bool allowAssign = false, bool statement = false)
            {
                int start = _p;
                string kind = Or();
                if (Cur.Kind == T.Op && (Cur.Text == "=" || Cur.Text.Length >= 2 && Cur.Text.EndsWith("=", StringComparison.Ordinal) && Cur.Text != "==" && Cur.Text != "!=" && Cur.Text != "<=" && Cur.Text != ">="))
                {
                    var op = Next();
                    if (!allowAssign) Report(GscSeverity.Error, op, "A value cannot be set (" + op.Text + ") inside an expression.");
                    // the target: a variable, a field, or an array element
                    var target = _t[start];
                    if (target.Kind == T.Ident && !IsGlobalWord(target.Text))
                    {
                        if (op.Text == "=" && _p - start == 1) Assign(target.Text);
                        else { Assign(target.Text); }
                        if (_p - 1 - start == 1 && op.Text != "=") Read(target);   // a += needs a value already
                    }
                    else if (kind != "lvalue" && !(target.Kind == T.Ident)) Report(GscSeverity.Error, target, "The left side of " + op.Text + " cannot hold a value.");
                    Expr();
                    return "assign";
                }
                if (kind == "lvalue") kind = "value";
                if (Is("?")) { Next(); Expr(); Expect(":", "in the ? : choice"); Expr(); kind = "value"; }
                return kind;
            }

            private string Or() { string k = And(); while (Is("||")) { Next(); And(); k = "value"; } return k; }
            private string And() { string k = BitOr(); while (Is("&&")) { Next(); BitOr(); k = "value"; } return k; }
            private string BitOr() { string k = BitXor(); while (Is("|")) { Next(); BitXor(); k = "value"; } return k; }
            private string BitXor() { string k = BitAnd(); while (Is("^")) { Next(); BitAnd(); k = "value"; } return k; }
            private string BitAnd() { string k = Equality(); while (Is("&")) { Next(); Equality(); k = "value"; } return k; }
            private string Equality() { string k = Relational(); while (Is("==") || Is("!=")) { bool eq = Is("=="); Next(); Relational(); k = eq ? "compare" : "value"; } return k; }
            private string Relational() { string k = Shift(); while (Is("<") || Is(">") || Is("<=") || Is(">=")) { Next(); Shift(); k = "value"; } return k; }
            private string Shift() { string k = Additive(); while (Is("<<") || Is(">>")) { Next(); Additive(); k = "value"; } return k; }
            private string Additive() { string k = Multiplicative(); while (Is("+") || Is("-")) { Next(); Multiplicative(); k = "value"; } return k; }
            private string Multiplicative() { string k = Unary(); while (Is("*") || Is("/") || Is("%")) { Next(); Unary(); k = "value"; } return k; }

            private string Unary()
            {
                if (Is("!") || Is("~") || Is("-")) { Next(); Unary(); return "value"; }
                if (Is("++") || Is("--")) { Next(); Postfix(); return "incdec"; }
                return Postfix();
            }

            private string Postfix()
            {
                string k = Primary();
                while (true)
                {
                    if (Is("[[")) { CallAfterObject(); k = "call"; continue; }          // obj [[ ptr ]](args) before obj[ index ]
                    if (Is("[")) { Next(); Expr(); Expect("]", "to close the [ ] index"); k = "lvalue"; continue; }
                    if (Is(".")) { Next(); if (Cur.Kind != T.Ident) Fail("Expected a field name after ."); Next(); k = "lvalue"; continue; }
                    if (Is("++") || Is("--")) { Next(); k = "incdec"; continue; }
                    // method call: <object> [thread|childthread] name(args) / path::name(args) / [[ptr]](args)
                    if (StartsCall())
                    {
                        // "foo()" then "bar();" on the next line with no ; between them is legal GSC - bar runs ON what foo
                        // returned - but it is almost always a forgotten ;. Same for "x = a" / "wait 1" followed by a call line.
                        var before = _t[_p - 1];
                        if (before.Line < Cur.Line && !(before.Kind == T.Ident && IsGlobalWord(before.Text) && before.Line == Cur.Line - 1 && IsLineStartOf(_p - 1)))
                            Report(GscSeverity.Warning, before, "Missing ; at the end of line " + before.Line + "? Without it, line " + Cur.Line + " is read as part of line " + before.Line + " (it runs on what line " + before.Line + " gives back). The game accepts that, but it is almost always a forgotten ; - Treyarch's own ber2_event1.gsc ships with this mistake.");
                        CallAfterObject(); k = "call"; continue;
                    }
                    break;
                }
                return k;
            }

            private bool StartsCall()
            {
                if (Cur.Kind == T.Ident && (IsWord("thread") || IsWord("childthread"))) return true;
                if (Is("[[")) return true;
                if ((Cur.Kind == T.Ident || Cur.Kind == T.Path) && Peek().Kind == T.Op && (Peek().Text == "(" || Peek().Text == "::") && !IsKeyword(Cur.Text)) return true;
                return false;
            }

            private void CallAfterObject()
            {
                if (IsWord("thread") || IsWord("childthread")) Next();
                CallTail(true);
            }

            /// <summary>name(args) / path::name(args) / ::name(args) / [[ptr]](args) - the name part at Cur.</summary>
            private void CallTail(bool method)
            {
                var c = new Call { At = Cur, Method = method, Dev = _dev > 0 };
                if (Is("[["))
                {
                    TakeDouble("[[", "to start a function pointer call"); Expr(); TakeDouble("]]", "to close the [[ function pointer ]]"); c.Pointer = true;
                }
                else
                {
                    if (Cur.Kind == T.Path || (Cur.Kind == T.Ident && Peek().Kind == T.Op && Peek().Text == "::"))
                    {
                        var path = Next(); Expect("::", "after the script path"); c.Path = path.Text;
                    }
                    else if (Is("::")) Next();
                    if (Cur.Kind != T.Ident) Fail("Expected a function name");
                    c.At = Cur; c.Name = Next().Text;
                }
                Expect("(", "to start the arguments");
                bool fillsVars = !c.Pointer && string.Equals(c.Name, "waittill", StringComparison.OrdinalIgnoreCase);
                if (!Is(")"))
                    while (true)
                    {
                        // waittill("event", a, b) SETS a and b to what the notify sent
                        if (fillsVars && c.Args > 0 && Cur.Kind == T.Ident && Peek().Kind == T.Op && (Peek().Text == "," || Peek().Text == ")") && !IsGlobalWord(Cur.Text))
                            Assign(Next().Text);
                        else Expr();
                        c.Args++;
                        if (Is(",")) { Next(); continue; }
                        if (!Is(")") && (Cur.Kind == T.Ident || Cur.Kind == T.Number || Cur.Kind == T.String || Cur.Kind == T.LocString))
                        { Report(GscSeverity.Error, Cur, "Missing , between the arguments of " + (c.Pointer ? "this call" : c.Name) + "."); throw new Bail(); }
                        break;
                    }
                Expect(")", "to close the arguments of " + (c.Pointer ? "this call" : c.Name));
                Calls.Add(c);
            }

            private string Primary()
            {
                var t = Cur;
                switch (t.Kind)
                {
                    case T.Number: Next(); return "value";
                    case T.String: case T.LocString: Next(); return "value";
                    case T.Directive:
                        if (string.Equals(t.Text, "#animtree", StringComparison.OrdinalIgnoreCase)) { Next(); return "value"; }
                        Fail("Unexpected " + t.Text); return "value";
                    case T.Path:
                        if (Peek().Kind == T.Op && Peek().Text == "::")
                        {
                            // path::name - a call or a function pointer
                            if (Peek(2).Kind == T.Ident && Peek(3).Kind == T.Op && Peek(3).Text == "(") { CallTail(false); return "call"; }
                            var path = Next(); Next(); if (Cur.Kind != T.Ident) Fail("Expected a function name after ::"); PointerRefs.Add(Next().Text); return "value";
                        }
                        Fail("A script path is only used with ::"); return "value";
                    case T.Op:
                        if (t.Text == "(")
                        {
                            Next(); Expr();
                            if (Is(",")) { Next(); Expr(); Expect(",", "in the ( x, y, z ) vector"); Expr(); }
                            Expect(")", "to close the ( )");
                            return "value";
                        }
                        if (Is("[[")) { CallTail(false); return "call"; }
                        if (t.Text == "[") { Next(); Expect("]", "- an empty array is written []"); return "value"; }
                        if (t.Text == "%") { Next(); if (Cur.Kind != T.Ident && Cur.Kind != T.Path) Fail("Expected an animation name after %"); Next(); return "value"; }
                        if (t.Text == "::") { Next(); if (Cur.Kind != T.Ident) Fail("Expected a function name after ::"); var fp = Next(); PointerRefs.Add(fp.Text); return "value"; }
                        Fail("Expected a value"); return "value";
                    case T.Ident:
                        {
                            string w = t.Text.ToLowerInvariant();
                            if (w == "thread" || w == "childthread") { Next(); CallTail(false); return "call"; }
                            if (IsKeyword(w) && w != "self" && w != "level" && w != "game" && w != "anim" && w != "undefined" && w != "true" && w != "false")
                                Fail("\"" + t.Text + "\" cannot be used here");
                            if (Peek().Kind == T.Op && (Peek().Text == "(" || Peek().Text == "::")) { CallTail(false); return "call"; }
                            Next();
                            if (!IsGlobalWord(w)) { Read(t); return "lvalue"; }
                            return w == "self" || w == "level" || w == "game" || w == "anim" ? "lvalue" : "value";
                        }
                    default:
                        Fail("Expected a value"); return "value";
                }
            }

            private void Assign(string name) { if (_f != null && !IsGlobalWord(name)) _f.Assigned.Add(name); }
            private void Read(Tok t) { if (_f != null && _dev == 0) _f.Reads.Add(t); }
        }

        /// <summary>Calls the compiler itself turns into instructions - they are in no builtin table of the game.</summary>
        private static readonly HashSet<string> Intrinsics = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "notify", "endon", "waittill", "waittillmatch", "isdefined", "prof_begin", "prof_end" };

        private static readonly HashSet<string> Keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "if", "else", "while", "for", "foreach", "in", "do", "switch", "case", "default", "break", "continue", "return", "wait", "waittillframeend",
          "thread", "childthread", "self", "level", "game", "anim", "undefined", "true", "false", "breakpoint" };
        private static bool IsKeyword(string w) => Keywords.Contains(w);
        private static bool IsGlobalWord(string w) { w = w.ToLowerInvariant(); return w == "self" || w == "level" || w == "game" || w == "anim" || w == "undefined" || w == "true" || w == "false"; }

        // ------------------------------------------------------------------ public API

        /// <summary>The functions a script defines (name -> parameter count) - for building an index of a game's scripts.</summary>
        public static Dictionary<string, int> DefinedFunctions(string text)
        {
            var issues = new List<GscIssue>();
            var p = new Parser(Lex(text ?? "", issues), text ?? "", issues);
            p.ParseFile();
            var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in p.Funcs) d[f.Name] = f.Params.Count;
            return d;
        }

        /// <summary>Checks a script. Issues are sorted by position; errors are what the game's compiler would refuse.</summary>
        public static List<GscIssue> Check(string text, GscCheckContext ctx = null)
        {
            text = text ?? "";
            ctx = ctx ?? new GscCheckContext();
            var issues = new List<GscIssue>();
            var toks = Lex(text, issues);
            var p = new Parser(toks, text, issues);
            p.ParseFile();

            // functions defined twice
            var defined = new Dictionary<string, Func>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in p.Funcs)
            {
                if (defined.ContainsKey(f.Name)) p.Report(GscSeverity.Error, f.At, "The function " + f.Name + " is defined twice in this script.");
                else defined[f.Name] = f;
            }

            // what this script can call: its own functions, its #includes, the game's built-ins (also used for "did you mean")
            var includes = p.Includes.Select(i => i.Replace('/', '\\')).ToList();
            var includeIndex = new List<(string Path, IReadOnlyDictionary<string, int> Funcs)>();
            bool includesKnown = ctx.Script != null;
            if (includesKnown)
                foreach (var inc in includes)
                {
                    var fs = ctx.Script(inc);
                    if (fs == null) { includesKnown = false; continue; }
                    includeIndex.Add((inc, fs));
                }
            HashSet<string> callable = null;
            HashSet<string> Callable()
            {
                if (callable != null) return callable;
                callable = new HashSet<string>(defined.Keys, StringComparer.OrdinalIgnoreCase);
                foreach (var x in includeIndex) callable.UnionWith(x.Funcs.Keys);
                if (ctx.BuiltinFunctions != null) callable.UnionWith(ctx.BuiltinFunctions);
                if (ctx.BuiltinMethods != null) callable.UnionWith(ctx.BuiltinMethods);
                callable.UnionWith(Intrinsics);
                return callable;
            }

            // variables never given a value in their function
            foreach (var f in p.Funcs)
            {
                var known = new HashSet<string>(f.Params, StringComparer.OrdinalIgnoreCase);
                known.UnionWith(f.Assigned);
                var told = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var r in f.Reads)
                    if (!known.Contains(r.Text) && told.Add(r.Text))
                    {
                        string near = Closest(r.Text, known, 2) ?? Closest(r.Text, Parser.KeywordList, 2);
                        string hint = near != null ? " Did you mean " + near + "?"
                                    : Callable().Contains(r.Text) ? " " + r.Text + " is a function - did you mean " + r.Text + "()?"
                                    : " Set it first, or pass it in as a parameter.";
                        p.Report(GscSeverity.Error, r, "\"" + r.Text + "\" is never given a value in " + f.Name + " - the game's compiler stops with \"uninitialised variable\"." + hint);
                    }
            }
            foreach (var c in p.Calls)
            {
                if (c.Pointer || c.Dev) continue;   // developer-only code is not compiled into retail games
                if (c.Path != null)
                {
                    if (ctx.Script == null) continue;
                    var fs = ctx.Script(c.Path.Replace('/', '\\'));
                    if (fs == null) { p.Report(GscSeverity.Warning, c.At, "The script " + c.Path + " was not found in this game's fastfiles."); continue; }
                    if (!fs.TryGetValue(c.Name, out int pc)) p.Report(GscSeverity.Warning, c.At, c.Path + " has no function " + c.Name + " in this game's fastfiles - the game stops with \"unknown function\" if it loads this script.");
                    else if (c.Args > pc) p.Report(GscSeverity.Info, c.At, Extra(c.Name, pc, c.Args));
                    continue;
                }
                if (Intrinsics.Contains(c.Name)) continue;
                if (defined.TryGetValue(c.Name, out var local))
                {
                    if (c.Args > local.Params.Count) p.Report(GscSeverity.Info, c.At, Extra(c.Name, local.Params.Count, c.Args));
                    continue;
                }
                bool builtin = (ctx.BuiltinFunctions != null && ctx.BuiltinFunctions.Contains(c.Name)) || (c.Method && ctx.BuiltinMethods != null && ctx.BuiltinMethods.Contains(c.Name));
                if (!builtin && ctx.BuiltinMethods != null && ctx.BuiltinMethods.Contains(c.Name)) builtin = true;   // a method called without an object still exists
                var inc = includeIndex.FirstOrDefault(x => x.Funcs.ContainsKey(c.Name));
                if (inc.Funcs != null)
                {
                    int pc = inc.Funcs[c.Name];
                    if (c.Args > pc) p.Report(GscSeverity.Info, c.At, Extra(c.Name + " (from " + inc.Path + ")", pc, c.Args));
                    continue;
                }
                if (builtin) continue;
                // hints: which script of the game has it (a missing #include), or a close spelling
                string home = null;
                if (ctx.AllScripts != null)
                    foreach (var kv in ctx.AllScripts())
                        if (kv.Value.ContainsKey(c.Name) && !includes.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)) { home = kv.Key; break; }
                string spelled = home == null ? Closest(c.Name, Callable(), 2) : null;
                string tip = home != null ? " It is in " + home + " - add  #include " + home + ";  at the top."
                           : spelled != null ? " Did you mean " + spelled + "?" : "";
                if (includesKnown) p.Report(GscSeverity.Error, c.At, "Unknown function " + c.Name + ": it is not in this script, its #includes, or the game's built-in functions." + tip);
                else p.Report(GscSeverity.Info, c.At, c.Name + " is not in this script or the game's built-ins - it has to come from an #include." + tip);
            }

            return issues.OrderBy(i => i.Offset).ThenBy(i => i.Severity).ToList();
        }

        /// <summary>The closest name within <paramref name="max"/> edits (case ignored), or null. Short names allow 1 edit.</summary>
        internal static string Closest(string word, IEnumerable<string> names, int max)
        {
            string best = null; int bestD = int.MaxValue;
            string w = word.ToLowerInvariant();
            int limit = w.Length <= 4 ? Math.Min(1, max) : max;
            foreach (var n in names)
            {
                if (n == null || Math.Abs(n.Length - w.Length) > limit || string.Equals(n, word, StringComparison.OrdinalIgnoreCase)) continue;
                int d = Distance(w, n.ToLowerInvariant(), limit);
                if (d <= limit && d < bestD) { bestD = d; best = n; }
            }
            return best;
        }

        /// <summary>Edit distance (insert / delete / change / swap of two neighbours), stopping early past <paramref name="cap"/>.</summary>
        private static int Distance(string a, string b, int cap)
        {
            var d = new int[a.Length + 1, b.Length + 1];
            for (int i = 0; i <= a.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= b.Length; j++) d[0, j] = j;
            for (int i = 1; i <= a.Length; i++)
            {
                int rowMin = int.MaxValue;
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    int v = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                    if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) v = Math.Min(v, d[i - 2, j - 2] + 1);
                    d[i, j] = v; if (v < rowMin) rowMin = v;
                }
                if (rowMin > cap) return cap + 1;
            }
            return d[a.Length, b.Length];
        }

        // Stock scripts pass extra arguments in many places and the game runs them, so this is only a note.
        private static string Extra(string name, int takes, int gets)
            => name + " takes " + takes + " argument" + (takes == 1 ? "" : "s") + " but is given " + gets + " - the extra " + (gets - takes == 1 ? "one is" : "ones are") + " ignored.";
    }
}
