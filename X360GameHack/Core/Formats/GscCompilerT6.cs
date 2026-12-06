using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace X360GameHack.Core.Formats
{
    /// <summary>A GSC source error: line and what is wrong.</summary>
    public sealed class GscCompileException : Exception
    {
        public int Line { get; }
        public GscCompileException(int line, string message) : base("line " + line + ": " + message) { Line = line; }
    }

    /// <summary>
    /// GSC source -> a Black Ops II (T6) Xbox 360 compiled script, our own compiler. It writes what the game's loader reads (the layout
    /// measured on his BO2 files: header, string pool from 0x40 with the script's name first, includes, code - functions 4-aligned, each
    /// followed by alignment and a zero word - then exports {CRC32 of the function's bytes, offset, name, params, flags}, imports
    /// {name, space, count, argument count, kind (1 ref, 2 call, 3 thread, 4 method, 5 method thread, +0x10 inside /# #/)} with the code
    /// positions that use them, animtrees and string fixups (type 0 = text values, 1 = names)). Instruction choices follow the
    /// original compiler as seen through GscT6; proven by decoding what it writes and comparing with the original instructions.
    /// </summary>
    public static partial class GscCompilerT6
    {
        // ------------------------------------------------------------------ syntax tree

        private abstract class Node { public int Line; }
        private abstract class Expr : Node { }
        private sealed class EInt : Expr { public long V; }
        private sealed class EFloat : Expr { public double V; }
        private sealed class EStr : Expr { public string V; public bool Localized; }
        private sealed class EHash : Expr { public uint V; }
        private sealed class EName : Expr { public string Name; }                // local, self, level, game, anim, undefined
        private sealed class EField : Expr { public Expr Obj; public string Field; }
        private sealed class EIndex : Expr { public Expr Obj, Index; }
        private sealed class ECall : Expr { public Expr Obj, Pointer; public string Path, Func; public bool Thread, Child, BuiltinPointer; public List<Expr> Args = new List<Expr>(); public bool Dev; }
        private sealed class EFuncRef : Expr { public string Path, Func; public bool Dev; }
        private sealed class EBin : Expr { public string Op; public Expr A, B; }
        private sealed class EUn : Expr { public string Op; public Expr A; }
        private sealed class EVec : Expr { public Expr X, Y, Z; }
        private sealed class EArray : Expr { }
        private sealed class EArrayLit : Expr { public List<Expr> Items = new List<Expr>(); }
        private sealed class EAnimTree : Expr { }
        private sealed class EAnim : Expr { public string Name; }

        private abstract class Stmt : Node { }
        private sealed class SExpr : Stmt { public ECall Call; }
        private sealed class SAssign : Stmt { public Expr Target, Value; public string Op = "="; }
        private sealed class SIncDec : Stmt { public Expr Target; public bool Inc; }
        private sealed class SIf : Stmt { public Expr Cond; public Stmt Then, Else; }
        private sealed class SWhile : Stmt { public Expr Cond; public Stmt Body; }
        private sealed class SDoWhile : Stmt { public Expr Cond; public Stmt Body; }
        private sealed class SFor : Stmt { public Stmt Init, Step; public Expr Cond; public Stmt Body; }
        private sealed class SForeach : Stmt { public string Key, Value; public Expr Array; public Stmt Body; public string TmpArray, TmpKey; }
        private sealed class SSwitch : Stmt { public Expr Value; public List<(Expr Label, bool Default, List<Stmt> Body, int Line)> Cases = new List<(Expr, bool, List<Stmt>, int)>(); }
        private sealed class SBreak : Stmt { }
        private sealed class SContinue : Stmt { }
        private sealed class SReturn : Stmt { public Expr Value; }
        private sealed class SWait : Stmt { public Expr Time; public bool Real; }
        private sealed class SWaitFrameEnd : Stmt { }
        private sealed class SNotify : Stmt { public Expr Obj, Event; public List<Expr> Args; public bool Dev; }
        private sealed class SEndon : Stmt { public Expr Obj, Event; }
        private sealed class SWaittill : Stmt { public Expr Obj, Event; public List<string> Vars = new List<string>(); }
        private sealed class SWaittillMatch : Stmt { public Expr Obj, Event, Match; }
        private sealed class SBlock : Stmt { public List<Stmt> Body = new List<Stmt>(); public bool Dev; }
        private sealed class Func : Node { public string Name, Tree; public int Start, End; public bool KeepOriginal; public List<string> Params = new List<string>(); public SBlock Body; }

        private sealed class Script { public List<string> Includes = new List<string>(); public List<string> AnimTrees = new List<string>(); public List<Func> Funcs = new List<Func>(); }

        private static bool MatchesFunctionText(string source, Func function, string original)
            => original != null && SameSource(source.Substring(function.Start, function.End - function.Start), original);

        internal static bool SameSource(string source, string original)
        {
            if (string.Equals(source.TrimEnd().Replace("\r\n", "\n"), original.TrimEnd().Replace("\r\n", "\n"), StringComparison.Ordinal))
                return true;
            try
            {
                var edited = Lex(source);
                var saved = Lex(original);
                return edited.Count == saved.Count && edited.Zip(saved, (a, b) => a.K == b.K && a.S == b.S).All(equal => equal);
            }
            catch (Exception ex) when (ex is GscCompileException || ex is FormatException || ex is OverflowException)
            {
                return false;
            }
        }

        // ------------------------------------------------------------------ lexer

        private enum TK { Ident, Int, Float, Str, IStr, Hash, Punct, Dir, End }
        private sealed class Tok { public TK K; public string S; public long I; public double F; public int Line, Pos, EndPos; public override string ToString() => K + " " + S; }

        private static readonly string[] Puncts = { "<<=", ">>=", "::", "==", "!=", "<=", ">=", "&&", "||", "<<", ">>", "++", "--", "+=", "-=", "*=", "/=", "%=", "|=", "&=", "^=", "/#", "#/" };

        private static List<Tok> Lex(string s)
        {
            var o = new List<Tok>(); int i = 0, line = 1, n = s.Length;
            while (i < n)
            {
                char c = s[i];
                if (c == '\n') { line++; i++; continue; }
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '/' && i + 1 < n && s[i + 1] == '/') { while (i < n && s[i] != '\n') i++; continue; }
                if (c == '/' && i + 1 < n && s[i + 1] == '*') { i += 2; while (i + 1 < n && !(s[i] == '*' && s[i + 1] == '/')) { if (s[i] == '\n') line++; i++; } i += 2; continue; }
                int start = i;
                if (c == '"' || ((c == '&' || c == '#') && i + 1 < n && s[i + 1] == '"'))
                {
                    var kind = c == '&' ? TK.IStr : c == '#' ? TK.Hash : TK.Str;
                    if (c != '"') i++;
                    i++; var sb = new StringBuilder();
                    while (i < n && s[i] != '"')
                    {
                        if (s[i] == '\\' && i + 1 < n)
                        {
                            char e = s[i + 1]; i += 2;
                            sb.Append(e == 'n' ? '\n' : e == 't' ? '\t' : e == 'r' ? '\r' : e);
                            continue;
                        }
                        if (s[i] == '\n') throw new GscCompileException(line, "a text is not closed on its line");
                        sb.Append(s[i++]);
                    }
                    if (i >= n) throw new GscCompileException(line, "a text is not closed");
                    i++;
                    o.Add(new Tok { K = kind, S = sb.ToString(), Line = line, Pos = start, EndPos = i });
                    continue;
                }
                if (char.IsDigit(c) || (c == '.' && i + 1 < n && char.IsDigit(s[i + 1])))
                {
                    if (c == '0' && i + 1 < n && (s[i + 1] == 'x' || s[i + 1] == 'X'))
                    {
                        i += 2; int h = i; while (i < n && Uri.IsHexDigit(s[i])) i++;
                        o.Add(new Tok { K = TK.Int, I = long.Parse(s.Substring(h, i - h), NumberStyles.HexNumber, CultureInfo.InvariantCulture), Line = line, Pos = start, EndPos = i });
                        continue;
                    }
                    bool isFloat = false;
                    while (i < n && (char.IsDigit(s[i]) || s[i] == '.' || ((s[i] == 'e' || s[i] == 'E') && i + 1 < n && (char.IsDigit(s[i + 1]) || s[i + 1] == '-' || s[i + 1] == '+'))))
                    {
                        if (s[i] == '.' || s[i] == 'e' || s[i] == 'E') isFloat = true;
                        if ((s[i] == 'e' || s[i] == 'E') && (s[i + 1] == '-' || s[i + 1] == '+')) i++;
                        i++;
                    }
                    string num = s.Substring(start, i - start);
                    if (isFloat) o.Add(new Tok { K = TK.Float, F = double.Parse(num, CultureInfo.InvariantCulture), S = num, Line = line, Pos = start, EndPos = i });
                    else o.Add(new Tok { K = TK.Int, I = long.Parse(num, CultureInfo.InvariantCulture), S = num, Line = line, Pos = start, EndPos = i });
                    continue;
                }
                if (char.IsLetter(c) || c == '_')
                {
                    while (i < n && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                    o.Add(new Tok { K = TK.Ident, S = s.Substring(start, i - start).ToLowerInvariant(), Line = line, Pos = start, EndPos = i });
                    continue;
                }
                if (c == '#' && i + 1 < n && char.IsLetter(s[i + 1]))
                {
                    i++; while (i < n && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                    o.Add(new Tok { K = TK.Dir, S = s.Substring(start, i - start).ToLowerInvariant(), Line = line, Pos = start, EndPos = i });
                    continue;
                }
                string p = null;
                foreach (var q in Puncts) if (string.CompareOrdinal(s, i, q, 0, q.Length) == 0) { p = q; break; }
                if (p == null) p = c.ToString();
                i += p.Length;
                o.Add(new Tok { K = TK.Punct, S = p, Line = line, Pos = start, EndPos = i });
            }
            o.Add(new Tok { K = TK.End, S = "", Line = line, Pos = n, EndPos = n });
            return o;
        }

        // ------------------------------------------------------------------ parser

        private sealed class Parser
        {
            private readonly List<Tok> _t; private int _p; private int _dev; private int _tmp;
            public Parser(List<Tok> t) { _t = t; }
            private Tok Cur => _t[_p];
            private Tok Peek(int k = 1) => _t[Math.Min(_p + k, _t.Count - 1)];
            private bool Is(string s) => Cur.K == TK.Punct && Cur.S == s;
            private bool IsId(string s) => Cur.K == TK.Ident && Cur.S == s;
            private GscCompileException Err(string m) => new GscCompileException(Cur.Line, m + (Cur.K == TK.End ? " (at the end of the file)" : " (at '" + Cur.S + "')"));
            private void Expect(string s) { if (!Is(s)) throw Err("'" + s + "' expected"); _p++; }
            private string Ident() { if (Cur.K != TK.Ident) throw Err("a name expected"); return _t[_p++].S; }

            public Script ParseScript()
            {
                var sc = new Script(); string tree = null;
                while (Cur.K != TK.End)
                {
                    if (Cur.K == TK.Dir && Cur.S == "#include") { _p++; sc.Includes.Add(Path()); Expect(";"); continue; }
                    if (Cur.K == TK.Dir && Cur.S == "#using_animtree") { _p++; Expect("("); if (Cur.K != TK.Str) throw Err("an animtree name expected"); tree = _t[_p++].S; if (!sc.AnimTrees.Contains(tree)) sc.AnimTrees.Add(tree); Expect(")"); Expect(";"); continue; }
                    if (Cur.K == TK.Dir && Cur.S == GscIw6Decompiler.KeepOriginalDirective)
                    {
                        int line = Cur.Line;
                        _p++;
                        if (Cur.K != TK.Str) throw Err("the original function name must be in quotes");
                        string name = _t[_p++].S.ToLowerInvariant();
                        Expect(";");
                        sc.Funcs.Add(new Func { Line = line, Name = name, Tree = tree, KeepOriginal = true });
                        continue;
                    }
                    if (Cur.K == TK.Dir) throw Err("this directive is not supported");
                    var fn = Function(); fn.Tree = tree;   // #using_animtree holds for the functions after it
                    sc.Funcs.Add(fn);
                }
                return sc;
            }

            /// <summary>a\b\c (GSC script paths are written with backslashes).</summary>
            private string Path()
            {
                var sb = new StringBuilder(Ident());
                while (Is("\\") || Is("/")) { _p++; sb.Append('/').Append(Ident()); }
                return sb.ToString();
            }

            private Func Function()
            {
                var f = new Func { Line = Cur.Line, Start = Cur.Pos, Name = Ident() };
                Expect("(");
                if (!Is(")")) { f.Params.Add(Ident()); while (Is(",")) { _p++; f.Params.Add(Ident()); } }
                Expect(")");
                f.Body = Block();
                f.End = _t[_p - 1].EndPos;
                return f;
            }

            private SBlock Block()
            {
                var b = new SBlock { Line = Cur.Line };
                Expect("{");
                while (!Is("}")) { if (Cur.K == TK.End) throw Err("'}' expected"); var s = Statement(); if (s != null) b.Body.Add(s); }
                _p++;
                return b;
            }

            private Stmt Statement()
            {
                int line = Cur.Line;
                if (Is("{")) return Block();
                if (Is(";")) { _p++; return null; }
                if (Is("/#"))
                {
                    _p++; _dev++;
                    var b = new SBlock { Line = line, Dev = true };
                    while (!Is("#/")) { if (Cur.K == TK.End) throw Err("'#/' expected"); var s = Statement(); if (s != null) b.Body.Add(s); }
                    _p++; _dev--;
                    return b;
                }
                if (Cur.K == TK.Ident)
                {
                    switch (Cur.S)
                    {
                        case "if":
                            {
                                _p++; Expect("("); var c = Expression(); Expect(")");
                                var st = new SIf { Line = line, Cond = c, Then = Statement() ?? new SBlock() };
                                if (IsId("else")) { _p++; st.Else = Statement() ?? new SBlock(); }
                                return st;
                            }
                        case "while": { _p++; Expect("("); var c = Expression(); Expect(")"); return new SWhile { Line = line, Cond = c, Body = Statement() ?? new SBlock() }; }
                        case "do":
                            {
                                _p++; var body = Statement() ?? new SBlock();
                                if (!IsId("while")) throw Err("'while' expected after a do block");
                                _p++; Expect("("); var c = Expression(); Expect(")"); Expect(";");
                                return new SDoWhile { Line = line, Cond = c, Body = body };
                            }
                        case "for":
                            {
                                _p++; Expect("(");
                                var st = new SFor { Line = line };
                                if (!Is(";")) st.Init = Simple();
                                Expect(";");
                                if (!Is(";")) st.Cond = Expression();
                                Expect(";");
                                if (!Is(")")) st.Step = Simple();
                                Expect(")");
                                st.Body = Statement() ?? new SBlock();
                                return st;
                            }
                        case "foreach":
                            {
                                _p++; Expect("(");
                                var st = new SForeach { Line = line };
                                string a = Ident();
                                if (Is(",")) { _p++; st.Key = a; st.Value = Ident(); } else st.Value = a;
                                if (!IsId("in")) throw Err("'in' expected");
                                _p++; st.Array = Expression(); Expect(")");
                                _tmp++; st.TmpArray = "_a" + line + "_" + _tmp; st.TmpKey = st.Key ?? "_k" + line + "_" + _tmp;
                                st.Body = Statement() ?? new SBlock();
                                return st;
                            }
                        case "switch":
                            {
                                _p++; Expect("("); var v = Expression(); Expect(")"); Expect("{");
                                var st = new SSwitch { Line = line, Value = v };
                                while (!Is("}"))
                                {
                                    int cl = Cur.Line;
                                    if (IsId("case")) { _p++; var lab = Expression(); Expect(":"); st.Cases.Add((lab, false, new List<Stmt>(), cl)); continue; }
                                    if (IsId("default")) { _p++; Expect(":"); st.Cases.Add((null, true, new List<Stmt>(), cl)); continue; }
                                    if (st.Cases.Count == 0) throw Err("'case' expected");
                                    var s = Statement(); if (s != null) st.Cases[st.Cases.Count - 1].Body.Add(s);
                                }
                                _p++;
                                // a second default: no game's script has one (a value used twice is the IW back end's to refuse - Black
                                // Ops II's own scripts have a few, so its compiler took them)
                                if (st.Cases.Count(c => c.Default) > 1) throw new GscCompileException(st.Cases.Where(c => c.Default).Skip(1).First().Line, "this switch already has a default");
                                return st;
                            }
                        case "break": _p++; Expect(";"); return new SBreak { Line = line };
                        case "continue": _p++; Expect(";"); return new SContinue { Line = line };
                        case "return": { _p++; Expr v = null; if (!Is(";")) v = Expression(); Expect(";"); return new SReturn { Line = line, Value = v }; }
                        case "wait": { _p++; var v = Expression(); Expect(";"); return new SWait { Line = line, Time = v }; }
                        case "waittillframeend": _p++; Expect(";"); return new SWaitFrameEnd { Line = line };
                        case "waitrealtime": { _p++; var v = Expression(); Expect(";"); return new SWait { Line = line, Time = v, Real = true }; }
                    }
                }
                var stmt = Simple();
                Expect(";");
                return stmt;
            }

            /// <summary>An assignment, ++ / --, or a call used as a statement.</summary>
            private Stmt Simple()
            {
                int line = Cur.Line;
                var e = Expression();
                if (Is("++") || Is("--")) { bool inc = Cur.S == "++"; _p++; return new SIncDec { Line = line, Target = LValue(e), Inc = inc }; }
                if (Cur.K == TK.Punct && (Cur.S == "=" || (Cur.S.Length >= 2 && Cur.S.EndsWith("=") && "+-*/%|&^<>".IndexOf(Cur.S[0]) >= 0 && Cur.S != "==" && Cur.S != "<=" && Cur.S != ">=")))
                {
                    string op = Cur.S; _p++;
                    var v = Expression();
                    return new SAssign { Line = line, Target = LValue(e), Value = v, Op = op };
                }
                if (e is ECall c)
                {
                    // the event statements are written like method calls
                    if (c.Obj != null && c.Pointer == null && c.Path == null && !c.Thread)
                    {
                        switch (c.Func)
                        {
                            case "notify": if (c.Args.Count < 1) throw new GscCompileException(line, "notify needs an event"); return new SNotify { Line = line, Obj = c.Obj, Event = c.Args[0], Args = c.Args.Skip(1).ToList(), Dev = c.Dev };
                            case "endon": if (c.Args.Count != 1) throw new GscCompileException(line, "endon takes one event"); return new SEndon { Line = line, Obj = c.Obj, Event = c.Args[0] };
                            case "waittill":
                                {
                                    if (c.Args.Count < 1) throw new GscCompileException(line, "waittill needs an event");
                                    var w = new SWaittill { Line = line, Obj = c.Obj, Event = c.Args[0] };
                                    foreach (var a in c.Args.Skip(1)) { if (!(a is EName nm) || IsReserved(nm.Name)) throw new GscCompileException(line, "waittill's extra arguments must be variable names"); w.Vars.Add(nm.Name); }
                                    return w;
                                }
                            case "waittillmatch": if (c.Args.Count < 1 || c.Args.Count > 2) throw new GscCompileException(line, "waittillmatch takes an event and a value"); return new SWaittillMatch { Line = line, Obj = c.Obj, Event = c.Args[0], Match = c.Args.Count > 1 ? c.Args[1] : null };
                        }
                    }
                    return new SExpr { Line = line, Call = c };
                }
                throw new GscCompileException(line, "this line does nothing (a statement must call, assign, or ++ / --)");
            }

            private Expr LValue(Expr e)
            {
                if (e is EName n && !IsReserved(n.Name) || e is EField || e is EIndex || (e is EName g && g.Name == "game")) return e;
                throw new GscCompileException(e.Line, "this cannot be assigned to");
            }

            public static bool IsReserved(string n) => n == "self" || n == "level" || n == "game" || n == "anim" || n == "undefined" || n == "true" || n == "false" || n == "thisthread";

            private static readonly string[][] Levels = { new[] { "||" }, new[] { "&&" }, new[] { "|" }, new[] { "^" }, new[] { "&" }, new[] { "==", "!=" }, new[] { "<", ">", "<=", ">=" }, new[] { "<<", ">>" }, new[] { "+", "-" }, new[] { "*", "/", "%" } };

            public Expr Expression() => Binary(0);

            private Expr Binary(int level)
            {
                if (level >= Levels.Length) return Unary();
                var a = Binary(level + 1);
                while (Cur.K == TK.Punct && Array.IndexOf(Levels[level], Cur.S) >= 0)
                {
                    // %name right after an operator is an animation, not a modulus
                    if (Cur.S == "%" && Peek().K == TK.Ident && Peek().Pos == Cur.EndPos && level < Levels.Length - 1) break;
                    int line = Cur.Line; string op = _t[_p++].S;
                    var b = Binary(level + 1);
                    a = new EBin { Line = line, Op = op, A = a, B = b };
                }
                return a;
            }

            private Expr Unary()
            {
                int line = Cur.Line;
                if (Is("!") || Is("~")) { string op = _t[_p++].S; return new EUn { Line = line, Op = op, A = Unary() }; }
                if (Is("-"))
                {
                    _p++;
                    if (Cur.K == TK.Int) { var v = _t[_p++].I; return Postfix(new EInt { Line = line, V = -v }); }
                    if (Cur.K == TK.Float) { var v = _t[_p++].F; return Postfix(new EFloat { Line = line, V = -v }); }
                    return new EBin { Line = line, Op = "-", A = new EInt { Line = line, V = 0 }, B = Unary() };
                }
                return Postfix(Primary());
            }

            private Expr Primary()
            {
                int line = Cur.Line; var t = Cur;
                switch (t.K)
                {
                    case TK.Int: _p++; return new EInt { Line = line, V = t.I };
                    case TK.Float: _p++; return new EFloat { Line = line, V = t.F };
                    case TK.Str: _p++; return new EStr { Line = line, V = t.S };
                    case TK.IStr: _p++; return new EStr { Line = line, V = t.S, Localized = true };
                    case TK.Hash: _p++; return new EHash { Line = line, V = HashOf(t.S, line) };
                    case TK.Dir:
                        if (t.S == "#animtree") { _p++; return new EAnimTree { Line = line }; }
                        throw Err("unexpected directive");
                }
                if (Is("%") && Peek().K == TK.Ident) { _p++; return new EAnim { Line = line, Name = Ident() }; }
                if (Is("("))
                {
                    _p++; var a = Expression();
                    if (Is(",")) { _p++; var y = Expression(); Expect(","); var z = Expression(); Expect(")"); return new EVec { Line = line, X = a, Y = y, Z = z }; }
                    Expect(")");
                    return a;
                }
                if (Is("[") && Peek().K == TK.Punct && Peek().S == "]") { _p += 2; return new EArray { Line = line }; }
                if (Is("[") && Peek().K == TK.Punct && Peek().S == "[" && IsPointerCall()) return CallAfterObject(null, false, line);
                if (Is("["))
                {
                    // an array literal [ a, b, c ]
                    _p++; var lit = new EArrayLit { Line = line };
                    lit.Items.Add(Expression()); while (Is(",")) { _p++; lit.Items.Add(Expression()); }
                    Expect("]");
                    return lit;
                }
                if (Is("::")) { _p++; var fn = Ident(); return new EFuncRef { Line = line, Func = fn, Dev = _dev > 0 }; }
                if (IsId("thread")) { _p++; return CallAfterObject(null, true, line); }
                if (IsId("childthread")) { _p++; var cc = CallAfterObject(null, true, line); cc.Child = true; return cc; }
                if (t.K == TK.Ident)
                {
                    // path::name (far call or reference)
                    if (Peek().K == TK.Punct && (Peek().S == "\\" || Peek().S == "::"))
                    {
                        int save = _p;
                        var path = Path();
                        if (Is("::"))
                        {
                            _p++; var fn = Ident();
                            if (Is("(")) { var c = new ECall { Line = line, Path = path, Func = fn, Dev = _dev > 0 }; Args(c); return c; }
                            return new EFuncRef { Line = line, Path = path, Func = fn, Dev = _dev > 0 };
                        }
                        _p = save;
                    }
                    if (Peek().K == TK.Punct && Peek().S == "(")
                    {
                        var c = new ECall { Line = line, Func = Ident(), Dev = _dev > 0 };
                        Args(c);
                        return c;
                    }
                    _p++;
                    return new EName { Line = line, Name = t.S };
                }
                throw Err("a value expected");
            }

            /// <summary>"[[ f ]]( ... )" - a pointer call - rather than a nested array literal "[ [ 1, 2 ], ... ]": the bracket that closes the
            /// outer one is preceded by "]" and followed by "(".</summary>
            private bool IsPointerCall()
            {
                int depth = 0;
                for (int k = _p; k < _t.Count; k++)
                {
                    var tk = _t[k];
                    if (tk.K != TK.Punct) continue;
                    if (tk.S == "[") depth++;
                    else if (tk.S == "]" && --depth == 0)
                        return k > 0 && _t[k - 1].K == TK.Punct && _t[k - 1].S == "]" && k + 1 < _t.Count && _t[k + 1].K == TK.Punct && _t[k + 1].S == "(";
                }
                return false;
            }

            private void Args(ECall c)
            {
                Expect("(");
                if (!Is(")")) { c.Args.Add(Expression()); while (Is(",")) { _p++; c.Args.Add(Expression()); } }
                Expect(")");
            }

            /// <summary>After an object (or none): [thread] name(args) / path::name(args) / [[ f ]](args).</summary>
            private ECall CallAfterObject(Expr obj, bool thread, int line)
            {
                bool child = false;
                if (IsId("thread")) { _p++; thread = true; }
                else if (IsId("childthread")) { _p++; thread = true; child = true; }
                var c = new ECall { Line = line, Obj = obj, Thread = thread, Child = child, Dev = _dev > 0 };
                if (Is("[") && Peek().K == TK.Punct && Peek().S == "[")
                {
                    _p += 2;
                    if (Cur.K == TK.Dir && Cur.S == "#builtin")
                    {
                        if (thread) throw Err("built-in pointers cannot be called as threads");
                        c.BuiltinPointer = true;
                        _p++;
                    }
                    c.Pointer = Expression();
                    Expect("]"); Expect("]");
                }
                else
                {
                    if (Cur.K != TK.Ident) throw Err("a function name expected");
                    if (Peek().K == TK.Punct && (Peek().S == "\\" || Peek().S == "::")) { c.Path = Path(); Expect("::"); c.Func = Ident(); }
                    else c.Func = Ident();
                }
                Args(c);
                return c;
            }

            private Expr Postfix(Expr e)
            {
                while (true)
                {
                    int line = Cur.Line;
                    if (Is(".")) { _p++; var f = Ident(); e = new EField { Line = line, Obj = e, Field = f }; continue; }
                    if (Is("[") && !(Peek().K == TK.Punct && Peek().S == "[")) { _p++; var i = Expression(); Expect("]"); e = new EIndex { Line = line, Obj = e, Index = i }; continue; }
                    // a method call: obj name(...), obj thread name(...), obj path::name(...), obj [[ f ]](...)
                    bool methodStart = (Cur.K == TK.Ident && Cur.S != "in" && (Peek().K == TK.Punct && (Peek().S == "(" || Peek().S == "\\" || Peek().S == "::") || Cur.S == "thread" || Cur.S == "childthread"))
                                       || (Is("[") && Peek().K == TK.Punct && Peek().S == "[");
                    if (methodStart && !(e is EInt) && !(e is EFloat) && !(e is EStr)) { e = CallAfterObject(e, false, line); continue; }
                    return e;
                }
            }

            private static uint HashOf(string s, int line)
            {
                if (s.StartsWith("hash_", StringComparison.OrdinalIgnoreCase) && s.Length == 13 && uint.TryParse(s.Substring(5), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint h)) return h;
                var known = GscHashesT6.Find(s);
                if (known.HasValue) return known.Value;
                throw new GscCompileException(line, "#\"" + s + "\" is not a dvar name this version knows; write #\"hash_XXXXXXXX\" with its hash");
            }
        }

        // ------------------------------------------------------------------ code generation

        private sealed class Import { public string Name, Space; public int Params, Flags; public List<int> Refs = new List<int>(); }

        private sealed class Gen
        {
            public readonly List<byte> Out = new List<byte>();
            public int Base;                                            // file position of Out[0]
            public readonly Dictionary<string, int> Pool;              // string -> offset in the file
            public readonly Dictionary<(string, int), List<int>> StrRefs = new Dictionary<(string, int), List<int>>();
            public readonly Dictionary<(string, string, int, int), Import> Imports = new Dictionary<(string, string, int, int), Import>();
            public readonly List<(string Tree, List<int> Refs, List<(string Anim, int Ref)> Anims)> Trees = new List<(string, List<int>, List<(string, int)>)>();
            public readonly HashSet<string> Strings = new HashSet<string>();   // first pass: every text the script needs
            public string Own;
            public bool StripDev;   // leave out /# #/ developer blocks (the retail game never runs them)
            private string _tree;

            private List<string> _locals;
            private readonly Stack<(List<int> Breaks, List<int> Continues, int ContinueTo, bool Direct)> _loops = new Stack<(List<int>, List<int>, int, bool)>();
            private readonly Stack<List<int>> _breakOnly = new Stack<List<int>>();
            private readonly Stack<bool> _breakTargets = new Stack<bool>();   // true = loop, false = switch
            private int _dev;

            public Gen(Dictionary<string, int> pool, string own, string tree) { Pool = pool; Own = own; _tree = tree; }

            public int Pos => Base + Out.Count;
            private void B(int v) => Out.Add((byte)v);
            private void U16(int v) { B(v >> 8); B(v); }
            private void U32(uint v) { B((int)(v >> 24)); B((int)(v >> 16)); B((int)(v >> 8)); B((int)v); }
            private void Align(int n) { while (Pos % n != 0) B(0); }
            private void Patch16(int at, int v) { Out[at - Base] = (byte)(v >> 8); Out[at - Base + 1] = (byte)v; }
            private void Patch32(int at, int v) { Out[at - Base] = (byte)(v >> 24); Out[at - Base + 1] = (byte)(v >> 16); Out[at - Base + 2] = (byte)(v >> 8); Out[at - Base + 3] = (byte)v; }
            private int StrOff(string s) { Strings.Add(s); return Pool != null && Pool.TryGetValue(s, out int o) ? o : 0; }
            private void StrRef(string s, int type) { Align(2); var key = (s, type); if (!StrRefs.TryGetValue(key, out var l)) StrRefs[key] = l = new List<int>(); l.Add(Pos); U16(StrOff(s)); }

            /// <summary>The opcode number - and its position is remembered, because an import points at the instruction that uses it.</summary>
            private int Op(string name) { int i = Array.IndexOf(T6Names, name); if (i < 0) throw new InvalidOperationException("no T6 opcode " + name); LastOp = Pos; return i; }

            public int Function(Func f, out uint crc, out int end)
            {
                while (Pos % 4 != 0) B(0x5F);
                int start = Pos;
                _tree = f.Tree;
                _locals = new List<string>(f.Params);
                foreach (var p in f.Params) if (Parser.IsReserved(p)) throw new GscCompileException(f.Line, p + " cannot be a parameter name");
                CollectLocals(f.Body);
                if (_locals.Count > 0)
                {
                    B(Op("SafeCreateLocalVariables")); B(_locals.Count);
                    foreach (var l in _locals) StrRef(l, 1);
                }
                else B(Op("CheckClearParams"));
                Stmt(f.Body);
                B(Op("End"));
                end = Pos;
                crc = Crc32(Out, start - Base, end - start);
                return start;
            }

            public int CopyOriginal(GscT6.Script script, GscFunction function)
            {
                while (Pos % 4 != 0) B(0x5F);
                int start = Pos;
                int oldStart = function.Offset, oldEnd = oldStart + function.Size;
                int delta = start - oldStart;
                Out.AddRange(new ArraySegment<byte>(script.Original, oldStart, function.Size));
                // The original string pool keeps its offsets. Code-relative branches and operands stay
                // byte-identical, and the loader's fixup tables point at their relocated use sites.
                foreach (var fixup in script.StringFixups)
                {
                    if (fixup.Key < oldStart || fixup.Key >= oldEnd) continue;
                    var key = (fixup.Value.Text, fixup.Value.Kind);
                    if (!StrRefs.TryGetValue(key, out var refs)) StrRefs[key] = refs = new List<int>();
                    refs.Add(fixup.Key + delta);
                    StrOff(fixup.Value.Text);
                }
                foreach (var fixup in script.Imports)
                {
                    if (fixup.Key < oldStart || fixup.Key >= oldEnd) continue;
                    var item = fixup.Value;
                    RecordImport(item.Name, item.Space, item.Params, item.Flags, fixup.Key + delta);
                }
                foreach (var fixup in script.Trees)
                    if (fixup.Key >= oldStart && fixup.Key < oldEnd)
                        TreeEntry(fixup.Value).Refs.Add(fixup.Key + delta);
                foreach (var fixup in script.Animations)
                    if (fixup.Key >= oldStart && fixup.Key < oldEnd)
                    {
                        TreeEntry(fixup.Value.Tree).Anims.Add((fixup.Value.Name, fixup.Key + delta));
                        StrOff(fixup.Value.Name);
                    }
                return start;
            }

            // locals: parameters first, then every variable name of the function in the order it first appears in the source (read or
            // written - the original compiler declares a variable that is only read, too)
            private void CollectLocals(Stmt s)
            {
                void Add(string n) { if (!Parser.IsReserved(n) && !_locals.Contains(n)) _locals.Add(n); }
                void X(Expr e)
                {
                    switch (e)
                    {
                        case null: return;
                        case EName n: Add(n.Name); return;
                        case EField f: X(f.Obj); return;
                        case EIndex ix: X(ix.Obj); X(ix.Index); return;
                        case ECall c: X(c.Obj); X(c.Pointer); foreach (var a in c.Args) X(a); return;
                        case EBin b: X(b.A); X(b.B); return;
                        case EUn u: X(u.A); return;
                        case EVec v: X(v.X); X(v.Y); X(v.Z); return;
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
                    case SDoWhile dwl: CollectLocals(dwl.Body); X(dwl.Cond); break;
                    case SFor fo: CollectLocals(fo.Init); X(fo.Cond); CollectLocals(fo.Body); CollectLocals(fo.Step); break;
                    case SForeach fe: X(fe.Array); Add(fe.TmpArray); Add(fe.TmpKey); Add(fe.Value); CollectLocals(fe.Body); break;
                    case SSwitch sw: X(sw.Value); foreach (var c in sw.Cases) foreach (var x in c.Body) CollectLocals(x); break;
                    case SReturn r: X(r.Value); break;
                    case SWait w2: X(w2.Time); break;
                    case SNotify n: X(n.Obj); X(n.Event); foreach (var a in n.Args) X(a); break;
                    case SEndon en: X(en.Obj); X(en.Event); break;
                    case SWaittill wt: X(wt.Obj); X(wt.Event); foreach (var v in wt.Vars) Add(v); break;
                    case SWaittillMatch wm: X(wm.Obj); X(wm.Event); X(wm.Match); break;
                }
            }

            private int LocalIndex(string n, int line)
            {
                int k = _locals.IndexOf(n);
                if (k < 0) throw new GscCompileException(line, "'" + n + "' is not a parameter and is never given a value in this function");
                return _locals.Count - 1 - k;
            }

            // ---- statements

            private void Stmt(Stmt s)
            {
                switch (s)
                {
                    case null: return;
                    case SBlock b:
                        if (b.Dev && StripDev) return;
                        if (b.Dev)
                        {
                            B(Op("DevblockBegin")); Align(2); int at = Pos; U16(0);
                            _dev++; foreach (var x in b.Body) Stmt(x); _dev--;
                            Patch16(at, Pos - (at + 2));
                            return;
                        }
                        foreach (var x in b.Body) Stmt(x);
                        return;
                    case SExpr e: Call(e.Call); B(Op("DecTop")); return;
                    case SAssign a:
                        if (a.Op == "=" && a.Value is EName un && un.Name == "undefined" && a.Target is EField cf && cf.Field != "size")
                        {
                            FieldObject(cf.Obj); B(Op("ClearFieldVariable")); StrRef(cf.Field, 1);   // obj.x = undefined;
                            return;
                        }
                        if (a.Op == "=" && a.Value is EName un2 && un2.Name == "undefined" && a.Target is EIndex clr)
                        {
                            Value(clr.Index); Ref(clr.Obj); B(Op("ClearArray"));   // a[i] = undefined;
                            return;
                        }
                        if (a.Op == "=") Value(a.Value);
                        else Value(new EBin { Line = a.Line, Op = a.Op.Substring(0, a.Op.Length - 1), A = a.Target, B = a.Value });
                        Ref(a.Target);
                        B(Op("SetVariableField"));
                        return;
                    case SIncDec d: Ref(d.Target); B(Op(d.Inc ? "Inc" : "Dec")); return;
                    case SReturn r: if (r.Value == null) B(Op("End")); else { Value(r.Value); B(Op("Return")); } return;
                    case SWait w: Value(w.Time); B(Op(w.Real ? "RealWait" : "Wait")); return;
                    case SWaitFrameEnd _: B(Op("WaitTillFrameEnd")); return;
                    case SNotify n:
                        B(Op("VoidCodePos"));   // the original marks notify's arguments with VoidCodePos, not PreScriptCall
                        for (int k = n.Args.Count - 1; k >= 0; k--) Value(n.Args[k]);
                        Value(n.Event); Value(n.Obj); B(Op("Notify")); return;
                    case SEndon en: Value(en.Event); Value(en.Obj); B(Op("EndOn")); return;
                    case SWaittill wt:
                        Value(wt.Event); Value(wt.Obj); B(Op("WaitTill"));
                        foreach (var v in wt.Vars) { B(Op("SafeSetWaittillVariableFieldCached")); B(LocalIndex(v, wt.Line)); }
                        B(Op("ClearParams"));
                        return;
                    case SWaittillMatch wm: if (wm.Match == null) throw new GscCompileException(wm.Line, "waittillmatch needs a value to match here"); Value(wm.Match); Value(wm.Event); Value(wm.Obj); B(Op("WaitTillMatch")); B(1); B(Op("ClearParams")); return;
                    // (only forward: the original writes a continue back to a while loop's head as a normal if around a jump back)
                    // written WITHOUT braces, "if ( x ) break;" / "if ( x ) continue;" is one conditional jump straight to the target - that is how the
                    // decompiler shows such a jump; with braces, "if ( x ) { break; }" is a normal if around a jump (both forms occur in the originals)
                    case SIf i when i.Else == null && (i.Then is SBreak || i.Then is SContinue) && (i.Then is SBreak ? _breakTargets.Count > 0 : _loops.Count > 0) && LoneJump(i.Then) is Stmt lone:
                        {
                            // one conditional jump to the break / continue target
                            bool neg = i.Cond is EUn nu && nu.Op == "!";
                            Value(neg ? ((EUn)i.Cond).A : i.Cond);
                            string jop = neg ? "JumpOnFalse" : "JumpOnTrue";
                            if (lone is SBreak)
                            {
                                int j = JumpCode(jop);
                                if (_breakTargets.Peek()) _loops.Peek().Breaks.Add(j); else _breakOnly.Peek().Add(j);
                            }
                            else
                            {
                                var lp = _loops.Peek();
                                if (lp.ContinueTo >= 0) { B(Op(jop)); Align(2); int at = Pos; U16((lp.ContinueTo - (at + 2)) & 0xFFFF); }
                                else lp.Continues.Add(JumpCode(jop));
                            }
                            return;
                        }
                    case SIf i:
                        {
                            int j = CondJumpFalse(i.Cond);
                            Stmt(i.Then);
                            if (i.Else == null) { Land(j); return; }
                            int skip = Jump();
                            Land(j);
                            Stmt(i.Else);
                            Land(skip);
                            return;
                        }
                    case SWhile w:
                        {
                            int head = Pos;
                            int exit = CondJumpFalse(w.Cond);
                            Loop(w.Body, head, head, exit);
                            return;
                        }
                    case SDoWhile dw:
                        {
                            // do { body } while ( test ); - the test, then JumpOnTrue back to the top (a negated test keeps its BoolNot, as the original)
                            int head = Pos;
                            var breaks = new List<int>(); var conts = new List<int>();
                            _loops.Push((breaks, conts, -1, false)); _breakTargets.Push(true);
                            Stmt(dw.Body);
                            _loops.Pop(); _breakTargets.Pop();
                            foreach (var c in conts) Land(c);
                            Value(dw.Cond);
                            B(Op("JumpOnTrue")); Align(2); { int at = Pos; int v = head - (at + 2); if (v < short.MinValue) throw new GscCompileException(dw.Line, "a loop is too long for a jump"); U16(v & 0xFFFF); }
                            foreach (var b2 in breaks) Land(b2);
                            return;
                        }
                    case SFor fo:
                        {
                            if (fo.Init != null) Stmt(fo.Init);
                            int head = Pos;
                            int exit = fo.Cond != null ? CondJumpFalse(fo.Cond) : -1;
                            var breaks = new List<int>(); var conts = new List<int>();
                            bool eachLike = fo.Step is SAssign fs && fs.Value is ECall fsc && fsc.Func == "getnextarraykey";   // a foreach written out as a for loop
                            _loops.Push((breaks, conts, -1, eachLike)); _breakTargets.Push(true);
                            Stmt(fo.Body);
                            _loops.Pop(); _breakTargets.Pop();
                            foreach (var c in conts) Land(c);
                            if (fo.Step != null) Stmt(fo.Step);
                            JumpBackTo(head);
                            if (exit >= 0) Land(exit);
                            foreach (var b2 in breaks) Land(b2);
                            return;
                        }
                    case SForeach fe:
                        {
                            // _a = array; _k = getfirstarraykey( _a ); while ( isdefined( _k ) ) { v = _a[_k]; body; _k = getnextarraykey( _a, _k ); }
                            Value(fe.Array); B(Op("EvalLocalVariableRefCached")); B(LocalIndex(fe.TmpArray, fe.Line)); B(Op("SetVariableField"));
                            B(Op("EvalLocalVariableCached")); B(LocalIndex(fe.TmpArray, fe.Line)); B(Op("FirstArrayKey"));
                            B(Op("EvalLocalVariableRefCached")); B(LocalIndex(fe.TmpKey, fe.Line)); B(Op("SetVariableField"));
                            int head = Pos;
                            B(Op("EvalLocalVariableCached")); B(LocalIndex(fe.TmpKey, fe.Line)); B(Op("IsDefined"));
                            int exit = JumpCode("JumpOnFalse");
                            B(Op("EvalLocalVariableCached")); B(LocalIndex(fe.TmpKey, fe.Line)); B(Op("EvalLocalVariableCached")); B(LocalIndex(fe.TmpArray, fe.Line)); B(Op("EvalArray"));
                            B(Op("EvalLocalVariableRefCached")); B(LocalIndex(fe.Value, fe.Line)); B(Op("SetVariableField"));
                            var breaks = new List<int>(); var conts = new List<int>();
                            _loops.Push((breaks, conts, -1, true)); _breakTargets.Push(true);
                            Stmt(fe.Body);
                            _loops.Pop(); _breakTargets.Pop();
                            foreach (var c in conts) Land(c);
                            B(Op("EvalLocalVariableCached")); B(LocalIndex(fe.TmpKey, fe.Line)); B(Op("EvalLocalVariableCached")); B(LocalIndex(fe.TmpArray, fe.Line)); B(Op("NextArrayKey"));
                            B(Op("EvalLocalVariableRefCached")); B(LocalIndex(fe.TmpKey, fe.Line)); B(Op("SetVariableField"));
                            JumpBackTo(head);
                            Land(exit);
                            foreach (var b2 in breaks) Land(b2);
                            return;
                        }
                    case SSwitch sw:
                        {
                            Value(sw.Value);
                            B(Op("Switch")); Align(4); int at = Pos; U32(0);
                            var starts = new List<int>();
                            var breaks = new List<int>();
                            _breakOnly.Push(breaks); _breakTargets.Push(false);
                            foreach (var c in sw.Cases) { starts.Add(Pos); foreach (var x in c.Body) Stmt(x); }
                            _breakOnly.Pop(); _breakTargets.Pop();
                            int es = Pos;
                            B(Op("EndSwitch")); Align(4);
                            Patch32(at, Pos - (at + 4));
                            U32((uint)sw.Cases.Count);
                            // the table is sorted as the original writes it: texts, then numbers ascending, the default last
                            var order = Enumerable.Range(0, sw.Cases.Count)
                                .OrderBy(k => sw.Cases[k].Default ? 2 : sw.Cases[k].Label is EInt ? 1 : 0)
                                .ThenBy(k => sw.Cases[k].Label is EInt ei ? ei.V : 0)
                                .ThenBy(k => sw.Cases[k].Label is EStr es ? es.V : "", StringComparer.Ordinal).ToList();
                            foreach (int k in order)
                            {
                                var c = sw.Cases[k];
                                if (c.Default) U32(0);
                                else if (c.Label is EStr cs && !cs.Localized) { int vAt = Pos; U16(0); var key = (cs.V, 0); if (!StrRefs.TryGetValue(key, out var l)) StrRefs[key] = l = new List<int>(); l.Add(Pos); U16(StrOff(cs.V)); }
                                else if (c.Label is EInt ci)
                                {
                                    // stored as (value + 0x800000) & 0xFFFFFF: outside this range a number would wrap into the default (0) or the texts (below 0x40000)
                                    if (ci.V < -0x7C0000 || ci.V > 0x7FFFFF) throw new GscCompileException(c.Line, "case " + ci.V + " is out of range: a case number must be from -8126464 to 8388607");
                                    U32((uint)((ci.V + 0x800000) & 0xFFFFFF));
                                }
                                else throw new GscCompileException(c.Line, "a case must be a number or a text");
                                int offAt = Pos; U32(0);
                                Patch32(offAt, starts[k] - (offAt + 4));
                            }
                            foreach (var b2 in breaks) Land(b2);
                            return;
                        }
                    case SBreak br:
                        {
                            if (_breakTargets.Count == 0) throw new GscCompileException(br.Line, "break outside a loop or switch");
                            int j = Jump();
                            if (_breakTargets.Peek()) _loops.Peek().Breaks.Add(j); else _breakOnly.Peek().Add(j);
                            return;
                        }
                    case SContinue co:
                        {
                            if (_loops.Count == 0) throw new GscCompileException(co.Line, "continue outside a loop");
                            var lp = _loops.Peek();
                            if (lp.ContinueTo >= 0) JumpBackTo(lp.ContinueTo); else lp.Continues.Add(Jump());
                            return;
                        }
                }
                throw new GscCompileException(s.Line, "this statement is not supported yet");
            }

            /// <summary>The break / continue that is the whole of a then-branch, or null.</summary>
            private static Stmt LoneJump(Stmt s)
            {
                while (s is SBlock b && !b.Dev && b.Body.Count == 1) s = b.Body[0];
                return s is SBreak || s is SContinue ? s : null;
            }

            private void Loop(Stmt body, int head, int continueTo, int exit)
            {
                var breaks = new List<int>(); var conts = new List<int>();
                _loops.Push((breaks, conts, continueTo, false)); _breakTargets.Push(true);
                Stmt(body);
                _loops.Pop(); _breakTargets.Pop();
                JumpBackTo(head);
                Land(exit);
                foreach (var b in breaks) Land(b);
            }

            private int JumpCode(string op) { B(Op(op)); Align(2); int at = Pos; U16(0); return at; }
            private int Jump() => JumpCode("Jump");
            private void Land(int at) { if (at < 0) return; Patch16(at, Pos - (at + 2)); }
            private void JumpBackTo(int target) { B(Op("Jump")); Align(2); int at = Pos; int v = target - (at + 2); if (v < short.MinValue) throw new GscCompileException(0, "a loop is too long for a jump"); U16(v & 0xFFFF); }
            /// <summary>Jumps when the condition is false - "if ( !x )" as one JumpOnTrue, the way the original compiler writes it.</summary>
            private int CondJumpFalse(Expr c)
            {
                if (c is EUn u && u.Op == "!") { Value(u.A); return JumpCode("JumpOnTrue"); }
                Value(c); return JumpCode("JumpOnFalse");
            }

            // ---- expressions

            private static readonly Dictionary<string, string> BinOps = new Dictionary<string, string>
            {
                { "+", "Plus" }, { "-", "Minus" }, { "*", "Multiply" }, { "/", "Divide" }, { "%", "Modulus" }, { "|", "Bit_Or" }, { "^", "Bit_Xor" }, { "&", "Bit_And" },
                { "==", "Equal" }, { "!=", "NotEqual" }, { "<", "LessThan" }, { ">", "GreaterThan" }, { "<=", "LessThanOrEqualTo" }, { ">=", "GreaterThanOrEqualTo" },
                { "<<", "ShiftLeft" }, { ">>", "ShiftRight" },
            };

            /// <summary>Built-ins the T6 machine runs as instructions of their own.</summary>
            private static readonly Dictionary<string, (string Op, int Argc)> OpBuiltins = new Dictionary<string, (string, int)>
            {
                { "isdefined", ("IsDefined", 1) }, { "vectorscale", ("VectorScale", 2) }, { "anglestoup", ("AnglesToUp", 1) }, { "anglestoright", ("AnglesToRight", 1) },
                { "anglestoforward", ("AnglesToForward", 1) }, { "angleclamp180", ("AngleClamp180", 1) }, { "vectortoangles", ("VectorToAngles", 1) }, { "abs", ("Abs", 1) },
                { "gettime", ("GetTime", 0) }, { "getdvar", ("GetDvar", 1) }, { "getdvarint", ("GetDvarInt", 1) }, { "getdvarfloat", ("GetDvarFloat", 1) },
                { "getdvarvector", ("GetDvarVector", 1) }, { "getdvarcolorred", ("GetDvarColorRed", 1) }, { "getdvarcolorgreen", ("GetDvarColorGreen", 1) },
                { "getdvarcolorblue", ("GetDvarColorBlue", 1) }, { "getdvarcoloralpha", ("GetDvarColorAlpha", 1) }, { "getfirstarraykey", ("FirstArrayKey", 1) },
                { "getnextarraykey", ("NextArrayKey", 2) },
            };

            private void Value(Expr e)
            {
                switch (e)
                {
                    case EInt i:
                        {
                            long v = i.V;
                            if (v == 0) B(Op("GetZero"));
                            else if (v > 0 && v <= 255) { B(Op("GetByte")); B((int)v); }
                            else if (v < 0 && v >= -255) { B(Op("GetNegByte")); B((int)-v); }
                            else if (v > 0 && v <= 0x7FFF) { B(Op("GetUnsignedShort")); Align(2); U16((int)v); }      // measured: the original goes to GetInteger from 32768
                            else if (v < 0 && v >= -0x7FFF) { B(Op("GetNegUnsignedShort")); Align(2); U16((int)-v); }
                            else { if (v < int.MinValue || v > uint.MaxValue) throw new GscCompileException(e.Line, "the number is too big"); B(Op("GetInteger")); Align(4); U32((uint)v); }
                            return;
                        }
                    case EFloat f: B(Op("GetFloat")); Align(4); U32(BitConverter.ToUInt32(BitConverter.GetBytes((float)f.V), 0)); return;
                    case EStr s: B(Op(s.Localized ? "GetIString" : "GetString")); StrRef(s.V, 0); return;
                    case EHash h: B(Op("GetHash")); Align(4); U32(h.V); return;
                    case EArray _: B(Op("EmptyArray")); return;
                    case EArrayLit al: throw new GscCompileException(al.Line, "Black Ops II has no array literals [ a, b ] (build the array element by element)");
                    case EAnimTree at:
                        {
                            if (_tree == null) throw new GscCompileException(e.Line, "#animtree needs #using_animtree( \"name\" ); at the top");
                            B(Op("GetInteger")); Align(4);
                            TreeEntry(_tree).Refs.Add(Pos); U32(0xFFFFFFFF);   // the originals keep -1 there
                            return;
                        }
                    case EAnim an:
                        {
                            if (_tree == null) throw new GscCompileException(e.Line, "%" + an.Name + " needs #using_animtree( \"name\" ); at the top");
                            B(Op("GetAnimation")); Align(4);
                            TreeEntry(_tree).Anims.Add((an.Name, Pos)); StrOff(an.Name); U32(0);
                            return;
                        }
                    case EName n:
                        switch (n.Name)
                        {
                            case "self": B(Op("GetSelf")); return;
                            case "level": B(Op("GetLevel")); return;
                            case "game": B(Op("GetGame")); return;
                            case "anim": B(Op("GetAnim")); return;
                            case "undefined": B(Op("GetUndefined")); return;
                            case "thisthread": throw new GscCompileException(n.Line, "Black Ops II has no thisthread");
                            case "true": B(Op("GetByte")); B(1); return;
                            case "false": B(Op("GetZero")); return;
                        }
                        B(Op("EvalLocalVariableCached")); B(LocalIndex(n.Name, n.Line)); return;
                    case EField fd:
                        if (fd.Field == "size") { Value(fd.Obj); B(Op("SizeOf")); return; }
                        FieldObject(fd.Obj); B(Op("EvalFieldVariable")); StrRef(fd.Field, 1); return;
                    case EIndex ix: Value(ix.Index); Value(ix.Obj); B(Op("EvalArray")); return;
                    case EVec v:
                        {
                            // measured on all BO2 scripts: the original never uses GetVector - a vector of float constants that are all -1 / 0 / 1
                            // is one VectorConstant (2 bits per axis), every other vector is built from its three values
                            if (v.X is EFloat && v.Y is EFloat && v.Z is EFloat && Const(v.X, out double x) && Const(v.Y, out double y) && Const(v.Z, out double z) && Unit(x) && Unit(y) && Unit(z))
                            {
                                int fl = (x == 1 ? 0x20 : x == -1 ? 0x10 : 0) | (y == 1 ? 0x08 : y == -1 ? 0x04 : 0) | (z == 1 ? 0x02 : z == -1 ? 0x01 : 0);
                                B(Op("VectorConstant")); B(fl); return;
                            }
                            Value(v.X); Value(v.Y); Value(v.Z); B(Op("Vector")); return;
                        }
                    case EFuncRef fr:
                        {
                            B(Op("GetFunction")); Align(4);
                            ImportRef(fr.Func, fr.Path, 0, 0x01 | (_dev > 0 || fr.Dev ? 0x10 : 0));
                            return;
                        }
                    case EBin b:
                        if (b.Op == "&&" || b.Op == "||")
                        {
                            // strictly nested, as the original writes it: a || b || c = (a || b) || c, each short cut ends at its own pair
                            Value(b.A);
                            int j = JumpCode(b.Op == "&&" ? "JumpOnFalseExpr" : "JumpOnTrueExpr");
                            Value(b.B);
                            Land(j);
                            return;
                        }
                        if (!BinOps.TryGetValue(b.Op, out string op)) throw new GscCompileException(b.Line, "operator " + b.Op + " is not supported");
                        Value(b.A); Value(b.B); B(Op(op)); return;
                    case EUn u:
                        Value(u.A); B(Op(u.Op == "!" ? "BoolNot" : "BoolComplement")); return;
                    case ECall c: Call(c); return;
                }
                throw new GscCompileException(e.Line, "this value is not supported yet");
            }

            private static bool Unit(double v) => v == 0 || v == 1 || v == -1;
            private static bool Const(Expr e, out double v)
            {
                if (e is EFloat f) { v = f.V; return true; }
                if (e is EInt i) { v = i.V; return true; }
                v = 0; return false;
            }

            private (string Tree, List<int> Refs, List<(string Anim, int Ref)> Anims) TreeEntry(string tree)
            {
                foreach (var t in Trees) if (t.Tree == tree) return t;
                StrOff(tree);
                var n = (tree, new List<int>(), new List<(string, int)>());
                Trees.Add(n);
                return n;
            }

            private void FieldObject(Expr obj)
            {
                if (obj is EName n)
                {
                    if (n.Name == "self") { B(Op("GetSelfObject")); return; }
                    if (n.Name == "level") { B(Op("GetLevelObject")); return; }
                    if (n.Name == "anim") { B(Op("GetAnimObject")); return; }
                }
                Value(obj); B(Op("CastFieldObject"));
            }

            private void Ref(Expr e)
            {
                switch (e)
                {
                    case EName n when n.Name == "game": B(Op("GetGameRef")); return;
                    case EName n: B(Op("EvalLocalVariableRefCached")); B(LocalIndex(n.Name, n.Line)); return;
                    case EField f:
                        if (f.Field == "size") throw new GscCompileException(f.Line, ".size cannot be assigned to");
                        FieldObject(f.Obj); B(Op("EvalFieldVariableRef")); StrRef(f.Field, 1); return;
                    case EIndex ix: Value(ix.Index); Ref(ix.Obj); B(Op("EvalArrayRef")); return;
                }
                throw new GscCompileException(e.Line, "this cannot be assigned to");
            }

            private void Call(ECall c)
            {
                if (c.BuiltinPointer) throw new GscCompileException(c.Line, "Black Ops II has no #builtin pointer call");
                if (c.Child) throw new GscCompileException(c.Line, "Black Ops II has no childthread");
                bool dev = _dev > 0 || c.Dev;
                if (c.Obj == null && c.Pointer == null && c.Path == null && !c.Thread && OpBuiltins.TryGetValue(c.Func, out var ob))
                {
                    if (c.Args.Count != ob.Argc) throw new GscCompileException(c.Line, c.Func + " takes " + ob.Argc + " argument" + (ob.Argc == 1 ? "" : "s"));
                    for (int k = c.Args.Count - 1; k >= 0; k--) Value(c.Args[k]);
                    B(Op(ob.Op));
                    return;
                }
                B(Op("PreScriptCall"));
                for (int k = c.Args.Count - 1; k >= 0; k--) Value(c.Args[k]);
                if (c.Obj != null) Value(c.Obj);
                if (c.Pointer != null)
                {
                    Value(c.Pointer);
                    B(Op(c.Obj != null ? (c.Thread ? "ScriptMethodThreadCallPointer" : "ScriptMethodCallPointer") : (c.Thread ? "ScriptThreadCallPointer" : "ScriptFunctionCallPointer")));
                    B(c.Args.Count);
                    return;
                }
                string op = c.Obj != null ? (c.Thread ? "ScriptMethodThreadCall" : "ScriptMethodCall") : (c.Thread ? "ScriptThreadCall" : "ScriptFunctionCall");
                int kind = c.Obj != null ? (c.Thread ? 5 : 4) : (c.Thread ? 3 : 2);
                B(Op(op)); B(0); Align(4);
                ImportRef(c.Func, c.Path, c.Args.Count, kind | (dev ? 0x10 : 0));
            }

            /// <summary>Records the import use at the instruction just started (its opcode position) and writes the name's offset.</summary>
            private void ImportRef(string name, string path, int argc, int flags)
            {
                RecordImport(name, path ?? "", argc, flags, LastOp);
                U32((uint)StrOff(name));
            }

            private void RecordImport(string name, string space, int argc, int flags, int location)
            {
                var key = (name, space, argc, flags);
                if (!Imports.TryGetValue(key, out var im)) Imports[key] = im = new Import { Name = name, Space = space, Params = argc, Flags = flags };
                im.Refs.Add(location);
                StrOff(name); if (space.Length > 0) StrOff(space);
            }

            public int LastOp;
        }

        internal static readonly string[] T6Names = (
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

        // ------------------------------------------------------------------ file

        /// <summary>Compiles GSC source to a T6 script file named <paramref name="scriptName"/> (e.g. maps/mp/_utility.gsc).</summary>
        public static byte[] Compile(string source, string scriptName, uint sourceCrc = 0, bool stripDev = false)
            => Compile(source, scriptName, sourceCrc, stripDev, null);

        internal static byte[] Compile(string source, string scriptName, uint sourceCrc, bool stripDev, GscT6.Script original,
            bool preserveUnchanged = true)
        {
            var script = new Parser(Lex(source)).ParseScript();
            if (script.Funcs.Count == 0) throw new GscCompileException(1, "the script has no functions");
            var dup = script.Funcs.GroupBy(f => f.Name).FirstOrDefault(g => g.Count() > 1);
            if (dup != null) throw new GscCompileException(dup.Skip(1).First().Line, "function " + dup.Key + " is written twice");
            string tree = script.AnimTrees.LastOrDefault();

            var retained = new Dictionary<Func, GscFunction>();
            var byName = original?.Functions.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.OrdinalIgnoreCase);
            bool sameContext = preserveUnchanged && byName != null && original.Includes.SequenceEqual(script.Includes)
                && byName.Count == script.Funcs.Count && script.Funcs.All(f => byName.ContainsKey(f.Name));
            var names = sameContext ? original.Functions.ToDictionary(f => f.Offset, f => f.Name) : null;
            foreach (var f in script.Funcs)
            {
                if (byName != null && byName.TryGetValue(f.Name, out var old) && (old.Offset & 3) == 0)
                {
                    string firstTree = old.Ops.Select(o => o.Name == "GetAnimation" ? o.File : o.Name == "GetAnimTree" ? o.Text : null)
                        .FirstOrDefault(t => t != null);
                    if (f.KeepOriginal || (sameContext && (firstTree == null || firstTree == f.Tree)
                        && MatchesFunctionText(source, f, GscIw6Decompiler.TryFunctionSource(old, names, true, out _))))
                        retained.Add(f, old);
                }
                if (f.KeepOriginal && !retained.ContainsKey(f))
                    throw new GscCompileException(f.Line, "cannot keep " + f.Name + " from this script's original bytecode");
            }

            // pass 1: which texts the code needs (layout not known yet)
            var g1 = new Gen(null, scriptName, tree) { Base = 0, StripDev = stripDev };
            foreach (var f in script.Funcs)
                if (retained.TryGetValue(f, out var old)) g1.CopyOriginal(original, old);
                else g1.Function(f, out _, out _);
            var texts = new List<string> { scriptName };
            if (g1.Imports.Values.Any(im => im.Space.Length == 0)) texts.Add("");   // "" = the space of calls to this script's own functions and built-ins (only when used, as the originals)
            foreach (var i in script.Includes) if (!texts.Contains(i)) texts.Add(i);
            foreach (var f in script.Funcs) if (!texts.Contains(f.Name)) texts.Add(f.Name);
            foreach (var s in g1.Strings) if (!texts.Contains(s)) texts.Add(s);

            // the string pool from 0x40
            var file = new List<byte>(new byte[0x40]);
            var pool = new Dictionary<string, int>();
            var enc = Encoding.GetEncoding(1252);
            if (retained.Count > 0)
            {
                file.AddRange(new ArraySegment<byte>(original.Original, 0x40, original.PoolEnd - 0x40));
                foreach (var entry in original.Pool)
                    if (!pool.ContainsKey(entry.Value)) pool.Add(entry.Value, entry.Key);
            }
            foreach (var s in texts)
            {
                if (pool.ContainsKey(s)) continue;
                pool[s] = file.Count;
                file.AddRange(enc.GetBytes(s)); file.Add(0);
            }
            if (file.Count > 0xFFFF) throw new GscCompileException(1, "the script's texts take more than 64 KB, which the format cannot point at");
            int includeOff = file.Count;
            foreach (var i in script.Includes) AddU32(file, (uint)pool[i]);
            int csegOff = file.Count;

            // pass 2: the code at its real place
            var g = new Gen(pool, scriptName, tree) { Base = csegOff, StripDev = stripDev };
            var exports = new List<(uint Crc, int Off, string Name, int Params, int Flags)>();
            for (int k = 0; k < script.Funcs.Count; k++)
            {
                var f = script.Funcs[k];
                // before every function, the first too: alignment filler to 4, then a zero word (measured on the originals)
                while (g.Pos % 4 != 0) g.Out.Add(0x5F);
                g.Out.AddRange(new byte[4]);
                if (retained.TryGetValue(f, out var old))
                {
                    int start = g.CopyOriginal(original, old);
                    var export = original.Exports[old.Offset];
                    exports.Add((export.Crc, start, old.Name, export.Params, export.Flags));
                }
                else
                {
                    int start = g.Function(f, out uint crc, out _);
                    exports.Add((crc, start, f.Name, f.Params.Count, 0));
                }
            }
            foreach (var s in g.Strings) if (!pool.ContainsKey(s)) throw new InvalidOperationException("internal compiler error: a text appeared only in the second pass (" + s + ")");
            file.AddRange(g.Out);
            int csegSize = file.Count - csegOff;

            int exportsOff = file.Count;
            foreach (var ex in exports) { AddU32(file, ex.Crc); AddU32(file, (uint)ex.Off); AddU16(file, pool[ex.Name]); file.Add((byte)ex.Params); file.Add((byte)ex.Flags); }
            int importsOff = file.Count;
            foreach (var im in g.Imports.Values)
            {
                AddU16(file, pool[im.Name]); AddU16(file, pool[im.Space]);
                AddU16(file, im.Refs.Count); file.Add((byte)im.Params); file.Add((byte)im.Flags);
                foreach (var r in im.Refs) AddU32(file, (uint)r);
            }
            int animtreeOff = file.Count;
            foreach (var t in g.Trees)
            {
                AddU16(file, pool[t.Tree]); AddU16(file, t.Refs.Count); AddU16(file, t.Anims.Count); AddU16(file, 0);
                foreach (var r in t.Refs) AddU32(file, (uint)r);
                foreach (var a in t.Anims) { AddU32(file, (uint)pool[a.Anim]); AddU32(file, (uint)a.Ref); }
            }
            int stringFixOff = file.Count, stringFixCount = 0;
            foreach (var kv in g.StrRefs)
            {
                var refs = kv.Value;
                for (int k = 0; k < refs.Count; k += 255)
                {
                    int n = Math.Min(255, refs.Count - k);
                    AddU16(file, pool[kv.Key.Item1]); file.Add((byte)n); file.Add((byte)kv.Key.Item2);
                    for (int j = 0; j < n; j++) AddU32(file, (uint)refs[k + j]);
                    stringFixCount++;
                }
            }
            int endOff = file.Count;

            var h = file;
            byte[] magic = { 0x80, 0x47, 0x53, 0x43, 0x0D, 0x0A, 0x00, 0x06 };
            for (int k = 0; k < 8; k++) h[k] = magic[k];
            SetU32(h, 0x08, original != null || sourceCrc != 0 ? sourceCrc : Crc32(new List<byte>(Encoding.UTF8.GetBytes(source)), 0, Encoding.UTF8.GetByteCount(source)));
            SetU32(h, 0x0C, (uint)includeOff); SetU32(h, 0x10, (uint)animtreeOff); SetU32(h, 0x14, (uint)csegOff); SetU32(h, 0x18, (uint)stringFixOff);
            SetU32(h, 0x1C, (uint)exportsOff); SetU32(h, 0x20, (uint)importsOff); SetU32(h, 0x24, (uint)endOff); SetU32(h, 0x28, (uint)endOff); SetU32(h, 0x2C, (uint)csegSize);
            SetU16(h, 0x30, pool[scriptName]); SetU16(h, 0x32, stringFixCount); SetU16(h, 0x34, exports.Count); SetU16(h, 0x36, g.Imports.Count); SetU16(h, 0x38, 0); SetU16(h, 0x3A, 0);
            h[0x3C] = (byte)script.Includes.Count; h[0x3D] = (byte)g.Trees.Count; h[0x3E] = 0; h[0x3F] = 0;
            return file.ToArray();
        }

        private static void AddU16(List<byte> b, int v) { b.Add((byte)(v >> 8)); b.Add((byte)v); }
        private static void AddU32(List<byte> b, uint v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }
        private static void SetU16(List<byte> b, int at, int v) { b[at] = (byte)(v >> 8); b[at + 1] = (byte)v; }
        private static void SetU32(List<byte> b, int at, uint v) { b[at] = (byte)(v >> 24); b[at + 1] = (byte)(v >> 16); b[at + 2] = (byte)(v >> 8); b[at + 3] = (byte)v; }

        private static uint[] _crcTable;
        /// <summary>Standard CRC-32 (the checksum the T6 exports carry over each function's bytes).</summary>
        internal static uint Crc32(List<byte> b, int at, int n)
        {
            if (_crcTable == null)
            {
                var t = new uint[256];
                for (uint i = 0; i < 256; i++) { uint c = i; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1; t[i] = c; }
                _crcTable = t;
            }
            uint crc = 0xFFFFFFFF;
            for (int i = at; i < at + n; i++) crc = _crcTable[(crc ^ b[i]) & 0xFF] ^ (crc >> 8);
            return ~crc;
        }
    }
}
