using NeolithSharp.Core;

namespace NeolithSharp.Lpc;

/// <summary>One parsed LPC source file: inherits, globals, functions and class declarations.</summary>
public sealed class ParsedFile
{
    public string FileName = "";
    public List<InheritSpec> Inherits = new();
    public List<VarDecl> Globals = new();
    public List<FuncDecl> Functions = new();
    public List<ClassDecl> Classes = new();
    public List<string> Includes = new();
}

public sealed class InheritSpec
{
    public string Path = "";
    public int Line;
    public bool Private;
}

public sealed class VarDecl
{
    public string Type = "mixed";
    public string Name = "";
    public Expr Init;
    public int Line;
    public bool IsStatic, IsPrivate, IsNosave;
}

public sealed class ClassDecl
{
    public string Name = "";
    public List<VarDecl> Fields = new();
    public int Line;
}

public sealed class FuncDecl
{
    public string Name = "";
    public string ReturnType = "mixed";
    public List<ParamDecl> Params = new();
    public Stmt Body;              // null for prototypes
    public bool IsStatic, IsPrivate, IsNomask, IsVarargs, IsPublic, IsProtected, IsAsync;
    public int Line;
}

public sealed class ParamDecl
{
    public string Type = "mixed";
    public string Name = "";
    public Expr Default;
    public bool IsRest;   // FluffOS "mixed *rest...": collects remaining args into an array
    public bool IsRef;    // ref / & parameter: writes propagate to the caller's lvalue
}

/// <summary>
/// Recursive-descent parser for the LPC grammar (MudOS / Neolith / FluffOS
/// baseline). Produces the AST consumed by <see cref="Compiler"/>.
/// </summary>
public sealed class Parser
{
    readonly List<Token> _t;
    int _pos;
    readonly string _file;
    bool _strictTypes;
    bool _sawRefModifier;
    bool _inAsyncFunction;
    bool _inDefaultArg;
    bool _primaryStringish;
    readonly Stack<int> _dollarMax = new();   // last ParseType() consumed a ref / & modifier
    readonly ParsedFile _result = new();

    static readonly HashSet<string> BaseTypes = new(StringComparer.Ordinal)
    {
        "int", "float", "string", "object", "mapping", "mixed", "function", "void",
        "buffer", "status", "closure", "class", "double", "number", "array", "ref", "promise",
    };

    static readonly HashSet<string> Modifiers = new(StringComparer.Ordinal)
    {
        "static", "staticf", "private", "public", "protected", "nomask", "varargs", "nosave",
        "virtual", "deprecated", "__inline", "inline", "nosave", "async",
    };

    static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "if", "else", "while", "do", "for", "foreach", "in", "switch", "case", "default",
        "return", "break", "continue", "inherit", "goto", "int", "float", "string", "object",
        "mapping", "mixed", "function", "void", "buffer", "class",
        "ref", "static", "private", "public", "protected", "nomask", "varargs",
        "nosave", "virtual", "deprecated", "catch", "acatch", "sscanf", "parse_command", "time_expression", "async", "await",
        "lambda", "new", "else", "async",
    };

    public Parser(List<Token> tokens, string file)
    {
        _t = tokens;
        _file = file;
        _result.FileName = file;
    }

    public ParsedFile Parse()
    {
        while (!AtEnd)
        {
            ParseTopLevel();
        }
        return _result;
    }

    Token Cur => _pos < _t.Count ? _t[_pos] : new Token { Kind = TokKind.Eof, Text = "", Line = LastLine };
    Token Peek(int n = 1) => _pos + n < _t.Count ? _t[_pos + n] : new Token { Kind = TokKind.Eof, Text = "", Line = LastLine };
    int LastLine => _t.Count > 0 ? _t[^1].Line : 1;
    bool AtEnd => _pos >= _t.Count;
    void Advance() => _pos++;
    bool Is(string text) => Cur.Text == text && (Cur.Kind == TokKind.Operator || Cur.Kind == TokKind.Ident);
    bool Accept(string text) { if (Is(text)) { _pos++; return true; } return false; }
    Token Expect(string text)
    {
        if (!Is(text)) throw Error("expected '" + text + "' but got '" + Cur + "'");
        return _t[_pos++];
    }
    LpcCompileException Error(string msg) => new LpcCompileException(_file + ": " + msg, Cur.Line);

    // ---- top level ----

    void ParseTopLevel()
    {
        if (Accept(";")) return;
        if (Is("inherit"))
        {
            var line = Cur.Line;
            Advance();
            if (Cur.Kind != TokKind.String) throw Error("inherit expects a string path");
            string path = "";
            while (Cur.Kind == TokKind.String) { path += System.Text.Encoding.UTF8.GetString(Cur.Str); Advance(); }
            Accept(";");
            _result.Inherits.Add(new InheritSpec { Path = path, Line = line });
            return;
        }
        if (Is("class") && Peek().Kind == TokKind.Ident && Peek(2).Text == "{")
        {
            ParseClassDecl();
            return;
        }
        var mods = ParseModifiers();
        if (Is("inherit"))
        {
            var line = Cur.Line;
            Advance();
            if (Cur.Kind != TokKind.String) throw Error("inherit expects a string path");
            string path = "";
            while (Cur.Kind == TokKind.String) { path += System.Text.Encoding.UTF8.GetString(Cur.Str); Advance(); }
            Accept(";");
            _result.Inherits.Add(new InheritSpec { Path = path, Line = line, Private = mods.Contains("private") });
            return;
        }
        if (Is("class") && Peek().Kind == TokKind.Ident && Peek(2).Text != "(" && Peek(3).Text != "(")
        {
            // global of class type: class Foo x;  (but "class Foo f()" is a function)
            string type = ParseType();
            ParseGlobalDecl(type, mods, null);
            return;
        }
        if (Is("void") && Peek().Text == "(")
        {
            // weird: void(...)  extends? Not supported.
        }
        string typeName = ParseType();
        // function or global?
        if (Cur.Kind == TokKind.Ident && Peek().Text == "(")
        {
            ParseFunction(typeName, mods, null);
            return;
        }
        ParseGlobalDecl(typeName, mods, null);
    }

    List<string> ParseModifiers()
    {
        var mods = new List<string>();
        while (Cur.Kind == TokKind.Ident && Modifiers.Contains(Cur.Text) && !(Peek().Text == ";" && false))
        {
            // "static" can also be a type name? No, it's a modifier in LPC.
            mods.Add(Cur.Text);
            Advance();
        }
        return mods;
    }

    void ParseClassDecl()
    {
        var cls = new ClassDecl { Line = Cur.Line };
        Expect("class");
        cls.Name = ExpectIdent();
        _classNames.Add(cls.Name);
        Expect("{");
        while (!Is("}") && !AtEnd)
        {
            var mods = ParseModifiers();
            string type = ParseType();
            while (true)
            {
                string name = ExpectIdent();
                cls.Fields.Add(new VarDecl { Type = type, Name = name, Line = Cur.Line });
                if (Accept(",")) continue;
                break;
            }
            Expect(";");
        }
        Expect("}");
        if (!Accept(";") && Cur.Kind == TokKind.Ident && (Peek().Text == ";" || Peek().Text == "," || Peek().Text == "="))
            throw Error("combined class declaration and variable declaration is not allowed");
        _result.Classes.Add(cls);
    }

    void ParseGlobalDecl(string type, List<string> mods, string forceName)
    {
        var m = mods;
        while (true)
        {
            string name = forceName ?? ExpectDeclName();
            forceName = null;
            Expr init = null;
            if (Accept("=")) init = ParseAssignment();
            _result.Globals.Add(new VarDecl
            {
                Type = type, Name = name, Init = init, Line = Cur.Line,
                IsStatic = m.Contains("static"), IsPrivate = m.Contains("private"), IsNosave = m.Contains("nosave"),
            });
            if (Accept(",")) continue;
            break;
        }
        Expect(";");
    }

    void ParseFunction(string returnType, List<string> mods, string inheritTarget)
    {
        string name = ExpectIdent();
        Expect("(");
        var fn = new FuncDecl { Name = name, ReturnType = returnType, Line = Cur.Line };
        foreach (var m in mods)
        {
            switch (m)
            {
                case "static": case "staticf": fn.IsStatic = true; break;
                case "private": fn.IsPrivate = true; break;
                case "public": fn.IsPublic = true; break;
                case "protected": fn.IsProtected = true; break;
                case "nomask": fn.IsNomask = true; break;
                case "varargs": fn.IsVarargs = true; break;
                case "async": fn.IsAsync = true; break;
            }
        }
        if (!Is(")"))
        {
            while (true)
            {
                var p = new ParamDecl();
                if (Is("ref") || Is("&")) { Advance(); p.IsRef = true; }
                _sawRefModifier = false;
                p.Type = ParseType();
                if (_sawRefModifier) p.IsRef = true;   // FluffOS: type ref name
                if (Is("ref") || Is("&")) { Advance(); p.IsRef = true; }
                if (Cur.Kind == TokKind.Ident || Is("*")) p.Name = ExpectDeclName();
                if (Accept("...")) { fn.IsVarargs = true; p.IsRest = true; }   // FluffOS: mixed *args...
                if (Accept("=") || Accept(":"))
                {
                    bool savedDef = _inDefaultArg; _inDefaultArg = true;
                    p.Default = ParseAssignment();
                    _inDefaultArg = savedDef;
                }
                fn.Params.Add(p);
                if (!Accept(",")) break;
            }
        }
        Expect(")");
        if (Accept(";"))
        {
            _result.Functions.Add(fn);   // prototype
            return;
        }
        bool savedAsync = _inAsyncFunction;
        _inAsyncFunction = mods.Contains("async");
        fn.Body = ParseBlockStatement();
        _inAsyncFunction = savedAsync;
        _result.Functions.Add(fn);
    }

    // ---- types ----

    public string ParseType()
    {
        string baseType;
        if (Cur.Kind == TokKind.Ident && BaseTypes.Contains(Cur.Text))
        {
            baseType = Cur.Text;
            Advance();
            if (baseType == "promise" && Is("<"))
            {
                int depth = 0;
                do
                {
                    if (Is("<")) depth++;
                    else if (Is(">")) depth--;
                    else if (Is(">>")) depth -= 2;
                    else if (Is("promise")) throw Error("nested promise type not allowed");
                    Advance();
                } while (depth > 0 && !AtEnd);
            }
            if (baseType == "class" && Cur.Kind == TokKind.Ident && Peek().Text != "(")
            {
                baseType = "class " + Cur.Text;
                Advance();
            }
            else if (baseType == "function" && Cur.Kind == TokKind.Ident && Peek().Text != "*" && Peek().Text != "(" && !BaseTypes.Contains(Cur.Text))
            {
                // function int f = ...? Not valid; ignore.
            }
        }
        else if (Cur.Kind == TokKind.Ident && _classNames.Contains(Cur.Text))
        {
            baseType = "class " + Cur.Text;
            Advance();
        }
        else
        {
            baseType = "mixed";   // implicit int in old LPC
        }
        int stars = 0;
        while (true)
        {
            if (Is("*")) { stars++; Advance(); continue; }
            if (Is("ref") || Is("&")) { _sawRefModifier = true; Advance(); continue; }   // FluffOS: mixed ref *arr / int & value
            if (Is("array") && Peek().Text != "(") { stars++; Advance(); continue; }
            break;
        }
        return stars > 0 ? baseType + " " + new string('*', stars) : baseType;
    }

    string ExpectIdent()
    {
        if (Cur.Kind != TokKind.Ident) throw Error("expected identifier, got '" + Cur + "'");
        string s = Cur.Text;
        Advance();
        return s;
    }

    /// <summary>Declarator name; FluffOS allows a C-style leading "*" (string *words).</summary>
    string ExpectDeclName()
    {
        while (Is("*")) Advance();
        return ExpectIdent();
    }

    // ---- statements ----

    Stmt ParseBlockStatement()
    {
        var block = new BlockStmt { Line = Cur.Line };
        Expect("{");
        while (!Is("}") && !AtEnd)
        {
            var s = ParseStatement();
            if (s != null) block.Body.Add(s);
        }
        Expect("}");
        return block;
    }

    Stmt ParseStatement()
    {
        if (Accept(";")) return null;
        var tok = Cur;
        if (Is("{")) return ParseBlockStatement();
        if (Is("if"))
        {
            Advance(); Expect("(");
            var cond = ParseExpression();
            Expect(")");
            var then = ParseStatement();
            Stmt els = null;
            if (Accept("else")) els = ParseStatement();
            return new IfStmt { Cond = cond, Then = then, Else = els, Line = tok.Line };
        }
        if (Is("while"))
        {
            Advance(); Expect("(");
            var cond = ParseExpression();
            Expect(")");
            var body = ParseStatement();
            return new WhileStmt { Cond = cond, Body = body, Line = tok.Line };
        }
        if (Is("do"))
        {
            Advance();
            var body = ParseStatement();
            Expect("while"); Expect("(");
            var cond = ParseExpression();
            Expect(")");
            Expect(";");
            return new DoWhileStmt { Body = body, Cond = cond, Line = tok.Line };
        }
        if (Is("for"))
        {
            Advance(); Expect("(");
            var f = new ForStmt { Line = tok.Line };
            if (!Is(";")) f.Init = ParseForInit();
            Expect(";");
            if (!Is(";")) f.Cond = ParseExpression();
            Expect(";");
            if (!Is(")")) f.Step = ParseExpression();
            Expect(")");
            f.Body = ParseStatement();
            return f;
        }
        if (Is("foreach"))
        {
            Advance(); Expect("(");
            var fe = new ForeachStmt { Line = tok.Line };
            var names = new List<string>();
            var refFlags = new List<bool>();
            if (Cur.Kind == TokKind.Ident && IsDeclStartForEach()) { ParseModifiers(); _sawRefModifier = false; ParseType(); if (_sawRefModifier || Is("ref") || Is("&")) { refFlags.Add(true); if (Is("ref") || Is("&")) Advance(); } }
            if (refFlags.Count == 0) refFlags.Add(false);
            names.Add(ExpectIdent());
            while (Accept(","))
            {
                bool isRef = false;
                if (Cur.Kind == TokKind.Ident && IsDeclStartForEach()) { ParseModifiers(); _sawRefModifier = false; ParseType(); if (_sawRefModifier || Is("ref") || Is("&")) { isRef = true; if (Is("ref") || Is("&")) Advance(); } }
                refFlags.Add(isRef);
                names.Add(ExpectIdent());
            }
            if (names.Count >= 2 && refFlags[0]) throw Error("foreach key variable cannot be a reference");
            fe.IsRef = refFlags[^1];
            Expect("in");
            fe.Container = ParseExpression();
            Expect(")");
            if (names.Count >= 2) fe.IndexVar = names[0];
            fe.Var = names[^1];
            if (names.Count > 2) throw Error("foreach supports at most two variables");
            fe.Body = ParseStatement();
            return fe;
        }
        if (Is("switch"))
        {
            Advance(); Expect("(");
            var value = ParseExpression();
            Expect(")");
            Expect("{");
            var sw = new SwitchStmt { Value = value, Line = tok.Line };
            SwitchCase current = null;
            while (!Is("}") && !AtEnd)
            {
                if (Is("case"))
                {
                    Advance();
                    current = new SwitchCase();
                    current.Labels.Add(ParseCaseLabel());
                    while (Accept(",")) current.Labels.Add(ParseCaseLabel());
                    Expect(":");
                    sw.Cases.Add(current);
                    continue;
                }
                if (Is("default"))
                {
                    Advance(); Expect(":");
                    current = new SwitchCase { IsDefault = true };
                    sw.Cases.Add(current);
                    continue;
                }
                var s = ParseStatement();
                if (s != null)
                {
                    if (current == null) throw Error("statement before first case label in switch");
                    current.Body.Add(s);
                }
            }
            Expect("}");
            return sw;
        }
        if (Is("return"))
        {
            Advance();
            Expr e = null;
            if (!Is(";")) e = ParseExpression();
            Expect(";");
            return new ReturnStmt { Value = e, Line = tok.Line };
        }
        if (Is("break")) { Advance(); Expect(";"); return new BreakStmt { Line = tok.Line }; }
        if (Is("continue")) { Advance(); Expect(";"); return new ContinueStmt { Line = tok.Line }; }
        if (Is("goto")) { Advance(); string label = ExpectIdent(); Expect(";"); return new GotoStmt { Label = label, Line = tok.Line }; }
        if (Is("time_expression"))
        {
            Advance();
            var expr = ParseAssignment();
            Expect(";");
            return new TimeExprStmt { Expr = expr, Line = tok.Line };
        }

        // Declaration? type [modifiers] name
        if (Cur.Kind == TokKind.Ident && IsDeclStart())
        {
            var mods = ParseModifiers();
            string type = ParseType();
            if (_inDefaultArg) throw new LpcCompileException("declaration inside default argument expression", Cur.Line);
            var decl = new DeclStmt { Type = type, Line = Cur.Line };
            while (true)
            {
                string name = ExpectDeclName();
                Expr init = null;
                if (Accept("=")) init = ParseAssignment();
                decl.Decls.Add((name, init));
                if (!Accept(",")) break;
            }
            Expect(";");
            return decl;
        }

        // Label:  foo:
        if (Cur.Kind == TokKind.Ident && Peek().Text == ":" && !Reserved.Contains(Cur.Text))
        {
            string label = Cur.Text;
            Advance(); Advance();
            return new LabelStmt { Label = label, Line = tok.Line };
        }

        var exprStmt = ParseExpression();
        Expect(";");
        return new ExprStmt { Expr = exprStmt, Line = tok.Line };
    }

    /// <summary>Switch case label: a constant or a range "a..b", "..b", "a..".</summary>
    Expr ParseCaseLabel()
    {
        if (Is(".."))
        {
            var line = Cur.Line;
            Advance();
            Expr to = null;
            if (!Is(":") && !Is(",")) to = ParseAssignment();
            return new RangeExpr { From = null, To = to, Line = line };
        }
        var lbl = ParseAssignment();
        if (Accept(".."))
        {
            Expr to = null;
            if (!Is(":") && !Is(",")) to = ParseAssignment();
            return new RangeExpr { From = lbl, To = to, Line = lbl.Line };
        }
        return lbl;
    }

    /// <summary>foreach (type name in ...) / foreach (type *name, key in ...): is this a declaration?</summary>
    bool IsDeclStartForEach()
    {
        if (!BaseTypes.Contains(Cur.Text)) return false;
        int i = 1;
        while (Peek(i).Text == "*" || Peek(i).Text == "ref" || Peek(i).Text == "&") i++;
        var n = Peek(i);
        return n.Kind == TokKind.Ident && !Reserved.Contains(n.Text);
    }

    Stmt ParseForInit()
    {
        if (Cur.Kind == TokKind.Ident && IsDeclStart())
        {
            var mods = ParseModifiers();
            string type = ParseType();
            if (_inDefaultArg) throw new LpcCompileException("declaration inside default argument expression", Cur.Line);
            var decl = new DeclStmt { Type = type, Line = Cur.Line };
            while (true)
            {
                string name = ExpectDeclName();
                Expr init = null;
                if (Accept("=")) init = ParseAssignment();
                decl.Decls.Add((name, init));
                if (!Accept(",")) break;
            }
            return decl;
        }
        var e = ParseExpression();
        return new ExprStmt { Expr = e };
    }

    /// <summary>Heuristic: current identifier starts a declaration (type name followed by another identifier or *).</summary>
    /// <summary>Names declared as classes in this file, usable as types.</summary>
    readonly HashSet<string> _classNames = new(StringComparer.Ordinal);

    bool IsDeclStart()
    {
        int i = 1;
        if (!BaseTypes.Contains(Cur.Text) && !(Cur.Text == "class") && !_classNames.Contains(Cur.Text)) return false;
        if (Peek(i).Text == "<")
        {
            int depth = 0;
            while (true)
            {
                string tx = Peek(i).Text;
                if (tx == "<") depth++;
                else if (tx == ">") { depth--; if (depth == 0) { i++; break; } }
                else if (tx == ">>") { depth -= 2; if (depth <= 0) { i++; break; } }
                else if (Peek(i).Kind == TokKind.Eof) return false;
                i++;
            }
        }
        while (Peek(i).Text == "*" || Peek(i).Text == "array") i++;
        var n = Peek(i);
        return n.Kind == TokKind.Ident && !Reserved.Contains(n.Text);
    }

    // ---- expressions ----

    public Expr ParseExpression()
    {
        var e = ParseAssignment();
        if (Is(","))
        {
            // comma expression: evaluate left for side effects, value is right
            var items = new List<Expr> { e };
            while (Accept(",")) items.Add(ParseAssignment());
            var block = new BlockExpr { IsComma = true };
            for (int i = 0; i < items.Count - 1; i++) block.Body.Add(new ExprStmt { Expr = items[i] });
            block.Body.Add(new ExprStmt { Expr = items[^1] });
            return block;
        }
        return e;
    }

    int _parseDepth;
    public Expr ParseAssignment()
    {
        if (++_parseDepth > 2000) { _parseDepth--; throw Error("expression nested too deeply"); }
        try { return ParseAssignmentInner(); } finally { _parseDepth--; }
    }

    Expr ParseAssignmentInner()
    {
        var left = ParseTernary();
        if (Cur.Kind == TokKind.Operator)
        {
            string op = Cur.Text;
            if (op == "=" || op == "+=" || op == "-=" || op == "*=" || op == "/=" || op == "%=" ||
                op == "&=" || op == "|=" || op == "^=" || op == "<<=" || op == ">>=" || op == "&&=" || op == "||=" || op == "??=")
            {
                Advance();
                var right = ParseAssignment();
                return AttachAssign(left, right, op);
            }
        }
        return left;
    }

    /// <summary>
    /// FluffOS's grammar resolves "a || b || c = x" by shifting the '=' (the
    /// lvalue rule carries no precedence), so the assignment binds to the last
    /// operand: "a || b || (c = x)". Mirror that when the parsed left side is
    /// not an lvalue.
    /// </summary>
    Expr AttachAssign(Expr left, Expr right, string op)
    {
        if (IsLvalue(left)) return new AssignExpr { Target = left, Value = right, Op = op, Line = left.Line };
        switch (left)
        {
            case LogicalExpr l:
                return new LogicalExpr { IsAnd = l.IsAnd, Left = l.Left, Right = AttachAssign(l.Right, right, op), Line = l.Line };
            case BinaryExpr b:
                return new BinaryExpr { Op = b.Op, Left = b.Left, Right = AttachAssign(b.Right, right, op), Line = b.Line };
            case TernaryExpr t:
                return new TernaryExpr { Cond = t.Cond, Then = t.Then, Else = AttachAssign(t.Else, right, op), Line = t.Line };
            case UnaryExpr u:
                return new UnaryExpr { Op = u.Op, Operand = AttachAssign(u.Operand, right, op), Line = u.Line };
            default:
                return new AssignExpr { Target = left, Value = right, Op = op, Line = left.Line };
        }
    }

    static bool IsLvalue(Expr e) => e is IdentExpr or IndexExpr ||
        (e is CallOtherExpr co && co.Args == null) ||
        (e is CastExpr cast && IsLvalue(cast.Operand));

    Expr ParseTernary()
    {
        var cond = ParseLogicalOr();
        if (Is("?"))
        {
            Advance();
            var then = ParseAssignment();
            Expect(":");
            var els = ParseAssignment();
            return new TernaryExpr { Cond = cond, Then = then, Else = els, Line = cond.Line };
        }
        return cond;
    }

    Expr ParseLogicalOr()
    {
        var left = ParseNullish();
        while (Is("||"))
        {
            Advance();
            var right = ParseNullish();
            left = new LogicalExpr { IsAnd = false, Left = left, Right = right, Line = left.Line };
        }
        return left;
    }

    Expr ParseNullish()
    {
        var left = ParseLogicalAnd();
        while (Is("??"))
        {
            Advance();
            var right = ParseLogicalAnd();
            left = new LogicalExpr { IsNullish = true, Left = left, Right = right, Line = left.Line };
        }
        return left;
    }

    Expr ParseLogicalAnd()
    {
        var left = ParseBitOr();
        while (Is("&&"))
        {
            Advance();
            var right = ParseBitOr();
            left = new LogicalExpr { IsAnd = true, Left = left, Right = right, Line = left.Line };
        }
        return left;
    }

    Expr ParseBitOr()
    {
        var left = ParseBitXor();
        while (Is("|")) { Advance(); left = new BinaryExpr { Op = "|", Left = left, Right = ParseBitXor(), Line = left.Line }; }
        return left;
    }

    Expr ParseBitXor()
    {
        var left = ParseBitAnd();
        while (Is("^")) { Advance(); left = new BinaryExpr { Op = "^", Left = left, Right = ParseBitAnd(), Line = left.Line }; }
        return left;
    }

    Expr ParseBitAnd()
    {
        var left = ParseEquality();
        while (Is("&")) { Advance(); left = new BinaryExpr { Op = "&", Left = left, Right = ParseEquality(), Line = left.Line }; }
        return left;
    }

    Expr ParseEquality()
    {
        var left = ParseRelational();
        while (Is("==") || Is("!="))
        {
            string op = Cur.Text;
            Advance();
            left = new BinaryExpr { Op = op, Left = left, Right = ParseRelational(), Line = left.Line };
        }
        return left;
    }

    Expr ParseRelational()
    {
        var left = ParseShift();
        while (Is("<") || Is(">") || Is("<=") || Is(">="))
        {
            string op = Cur.Text;
            Advance();
            left = new BinaryExpr { Op = op, Left = left, Right = ParseShift(), Line = left.Line };
        }
        return left;
    }

    Expr ParseShift()
    {
        var left = ParseAdditive();
        while (Is("<<") || Is(">>"))
        {
            string op = Cur.Text;
            Advance();
            left = new BinaryExpr { Op = op, Left = left, Right = ParseAdditive(), Line = left.Line };
        }
        return left;
    }

    Expr ParseAdditive()
    {
        var left = ParseMultiplicative();
        while (Is("+") || Is("-"))
        {
            string op = Cur.Text;
            Advance();
            left = new BinaryExpr { Op = op, Left = left, Right = ParseMultiplicative(), Line = left.Line };
        }
        return left;
    }

    Expr ParseMultiplicative()
    {
        var left = ParseUnary();
        while (Is("*") || Is("/") || Is("%"))
        {
            string op = Cur.Text;
            Advance();
            left = new BinaryExpr { Op = op, Left = left, Right = ParseUnary(), Line = left.Line };
        }
        return left;
    }

    Expr ParseUnary()
    {
        if (Is("-") || Is("!") || Is("~"))
        {
            string op = Cur.Text;
            var line = Cur.Line;
            Advance();
            return new UnaryExpr { Op = op, Operand = ParseUnary(), Line = line };
        }
        if (Is("++") || Is("--"))
        {
            bool inc = Cur.Text == "++";
            var line = Cur.Line;
            Advance();
            var target = ParseUnary();
            return new IncDecExpr { Target = target, IsIncrement = inc, IsPrefix = true, Line = line };
        }
        if ((Is("catch") || Is("acatch")) && Peek().Text == "(")
        {
            bool isAsync = Is("acatch");
            Advance(); Advance();
            var operand = ParseExpression();
            Expect(")");
            return new CatchExpr { Operand = operand, IsAsync = isAsync };
        }
        if ((Is("catch") || Is("acatch")) && Peek().Text == "{")
        {
            // FluffOS: catch { block } (no parens)
            bool isAsync = Is("acatch");
            int catchLine = Cur.Line;
            Advance();
            var blk = ParseBlockStatement() as BlockStmt;
            return new CatchExpr { Operand = new BlockExpr { Body = blk?.Body ?? new List<Stmt>(), Line = blk?.Line ?? catchLine }, IsAsync = isAsync };
        }
        if (Is("time_expression") && Peek().Text == "{")
        {
            int teLine = Cur.Line;
            Advance();
            var blk = ParseBlockStatement() as BlockStmt;
            return new CatchExpr { Operand = new BlockExpr { Body = blk?.Body ?? new List<Stmt>(), Line = blk?.Line ?? teLine }, IsTime = true };
        }
        if (Is("time_expression") && Peek().Text == "(")
        {
            Advance(); Advance();
            var operand = ParseExpression();
            Expect(")");
            return new CatchExpr { Operand = operand, IsTime = true };
        }
        if (Is("await"))
        {
            if (!_inAsyncFunction) throw new LpcCompileException("await outside async function", Cur.Line);
            int awaitLine = Cur.Line;
            Advance();
            return new UnaryExpr { Op = "await", Operand = ParseUnary(), Line = awaitLine };
        }
        if (Is("sscanf") && Peek().Text == "(")
        {
            return ParseSscanf();
        }
        // (*f)(args) -- call through a function variable / function expression
        if (Is("(") && Peek().Text == "*")
        {
            Advance(); Advance();
            var e = ParseUnary();
            Expect(")");
            var args = ParseArgs();
            return new ExprMemberCallExpr { Target = e, Name = "__call__", Args = args, Line = e.Line };
        }
        // C-style cast: (type) expr
        if (Is("(") && IsCastAhead(out string castType))
        {
            var line = Cur.Line;
            Advance();
            Advance();     // type
            if (castType.StartsWith("class ")) Advance();   // class name
            while (Is("*")) Advance();
            Expect(")");
            var operand = ParseUnary();
            return new CastExpr { TypeName = castType, Operand = operand, Line = line };
        }
        return ParsePostfix();
    }

    bool IsCastAhead(out string type)
    {
        type = null;
        var n = Peek();
        if (n.Kind != TokKind.Ident) return false;
        if (!BaseTypes.Contains(n.Text) && n.Text != "class") return false;
        // (class ClassName) expr -- legacy cast shape
        if (n.Text == "class" && Peek(2).Kind == TokKind.Ident && Peek(3).Text == ")")
        {
            type = "class " + Peek(2).Text;
            return true;
        }
        var after = Peek(2);
        if (after.Text == ")")
        {
            // (mixed)x etc.
            type = n.Text;
            return true;
        }
        if (after.Text == "*")
        {
            int i = 2;
            while (Peek(i).Text == "*") i++;
            if (Peek(i).Text == ")") { type = n.Text; return true; }
        }
        return false;
    }

    Expr ParseSscanf()
    {
        Advance(); Expect("(");
        var source = ParseAssignment();
        Expect(",");
        var pattern = ParseAssignment();
        var e = new SscanfExpr { Source = source, Pattern = pattern };
        while (Accept(","))
        {
            e.Targets.Add(ParseAssignment());
        }
        Expect(")");
        return e;
    }

    Expr ParsePostfix()
    {
        var e = ParsePrimary();
        bool stringish = _primaryStringish;
        while (true)
        {
            if (stringish && (Cur.Kind == TokKind.String || (Is("(") && Peek().Kind == TokKind.String)))
            {
                var rhs = ParsePrimary();
                stringish = _primaryStringish;
                e = new BinaryExpr { Op = "+", Left = e, Right = rhs, Line = e.Line };
                continue;
            }
            if (Is("("))
            {
                // call on expression: function pointer call
                var args = ParseArgs();
                if (e is IdentExpr id)
                    e = new CallExpr { Name = id.Name, Args = args, Line = e.Line };
                else if (e is CallExpr ic && ic.InheritTarget != null && ic.Args == null)
                    e = new CallExpr { Name = ic.Name, InheritTarget = ic.InheritTarget, Args = args, Line = ic.Line, File = ic.File };
                else if (e is ExprMemberCallExpr mem && mem.Args == null)
                    e = new ExprMemberCallExpr { Target = mem.Target, Name = mem.Name, Args = args, Line = e.Line };
                else
                {
                    var all = new List<Expr> { e }; all.AddRange(args);
                    e = new CallExpr { Name = "__call_expr__", Args = all, Line = e.Line };
                }
                continue;
            }
            if (Is("["))
            {
                Advance();
                var idx = new IndexExpr { Target = e, Line = e.Line };
                if (Is(".."))
                {
                    Advance();
                    idx.RangeEnd = ParseRangeBound(out bool endRev);
                    idx.EndReverse = endRev;
                    idx.Index = null;
                    idx.RangeEnd ??= new IdentExpr("__range_end__");
                }
                else
                {
                    bool rev = Accept("<");
                    idx.Index = ParseAssignment();
                    if (Is(".."))
                    {
                        idx.StartReverse = rev;
                        Advance();
                        idx.RangeEnd = ParseRangeBound(out bool endRev);
                        idx.EndReverse = endRev;
                        if (idx.RangeEnd == null) idx.RangeEnd = new IdentExpr("__range_end__");
                    }
                    else idx.IndexReverse = rev;
                }
                Expect("]");
                e = idx;
                continue;
            }
            if (Is("?."))
            {
                Advance();
                if (Accept("["))
                {
                    var idxExpr = ParseAssignment();
                    Expect("]");
                    e = new OptionalChainExpr { Target = e, Index = idxExpr, Line = e.Line };
                }
                else
                {
                    string name = ExpectIdent();
                    var args = Is("(") ? ParseArgs() : null;
                    e = new OptionalChainExpr { Target = e, Name = name, Args = args, Line = e.Line };
                }
                continue;
            }
            if (Is("->") || Is("."))
            {
                Advance();
                string name = ExpectIdent();
                if (Is("("))
                {
                    var args = ParseArgs();
                    e = new CallOtherExpr { Target = e, Name = name, Args = args, Line = e.Line };
                }
                else
                {
                    e = new CallOtherExpr { Target = e, Name = name, Args = null, Line = e.Line };
                }
                continue;
            }
            if (Is("++") || Is("--"))
            {
                bool inc = Cur.Text == "++";
                Advance();
                e = new IncDecExpr { Target = e, IsIncrement = inc, IsPrefix = false, Line = e.Line };
                continue;
            }
            break;
        }
        return e;
    }

    /// <summary>Right side of "..": expression, or empty for open ranges "a[i..]".</summary>
    Expr ParseRangeBound(out bool reverse)
    {
        reverse = false;
        if (Is("]")) return null;
        reverse = Accept("<");
        return ParseAssignment();
    }

    List<Expr> ParseArgs()
    {
        Expect("(");
        var args = new List<Expr>();
        if (!Is(")"))
        {
            while (true)
            {
                bool isRef = false;
                if (Is("ref")) { Advance(); isRef = true; }
                else if (Is("&") && Peek().Kind == TokKind.Ident) { Advance(); isRef = true; }
                var argExpr = ParseAssignment();
                if (isRef) argExpr = new RefArgExpr { Operand = argExpr, Line = argExpr.Line };
                if (Accept("...")) argExpr = new SpreadExpr { Operand = argExpr, Line = argExpr.Line };   // f(arr...)
                args.Add(argExpr);
                if (!Accept(",")) break;
                if (Is(")")) break;   // legacy trailing comma: f(a, b,)
            }
        }
        Expect(")");
        return args;
    }

    Expr ParsePrimary()
    {
        var tok = Cur;
        _primaryStringish = tok.Kind == TokKind.String || (Is("(") && Peek().Kind == TokKind.String);
        if (tok.Kind == TokKind.Int) { Advance(); return new LiteralExpr(new LpcInt(tok.Int)) { Line = tok.Line }; }
        if (tok.Kind == TokKind.Float) { Advance(); return new LiteralExpr(new LpcFloat(tok.Float)) { Line = tok.Line }; }
        if (tok.Kind == TokKind.String)
        {
            var bytes = new List<byte>(tok.Str);
            Advance();
            while (Cur.Kind == TokKind.String)
            {
                bytes.AddRange(Cur.Str);
                Advance();
            }
            return new LiteralExpr(new LpcString(bytes.ToArray())) { Line = tok.Line };
        }
        if (Is("(") && Peek().Text == "{" && Peek().Kind == TokKind.Operator)
        {
            Advance(); Advance();
            var arr = new ArrayExpr { Line = tok.Line };
            if (!Is("}"))
            {
                while (true)
                {
                    if (Is("...")) { Advance(); arr.Items.Add(new SpreadExpr { Operand = ParseAssignment() }); }
                    else
                    {
                        var item = ParseAssignment();
                        if (Accept("...")) item = new SpreadExpr { Operand = item, Line = item.Line };   // FluffOS: ({ a..., b })
                        arr.Items.Add(item);
                    }
                    if (!Accept(",")) break;
                    if (Is("}")) break;
                }
            }
            Expect("}"); Expect(")");
            return arr;
        }
        if (Is("(") && Peek().Text == "[" && Peek().Kind == TokKind.Operator)
        {
            Advance(); Advance();
            var map = new MappingExpr { Line = tok.Line };
            if (!Is("]"))
            {
                while (true)
                {
                    var k = ParseAssignment();
                    Expect(":");
                    var v = ParseAssignment();
                    map.Entries.Add(new KeyValuePair<Expr, Expr>(k, v));
                    if (!Accept(",")) break;
                    if (Is("]")) break;
                }
            }
            Expect("]"); Expect(")");
            return map;
        }
        if (Is("(") && Peek().Text == ":")
        {
            Advance(); Advance();
            var fr = new FunctionRefExpr { Line = tok.Line };
            if (Is(":")) { Advance(); return fr; }   // empty (: :)
            if (Is("$"))
            {
                // $1 etc. handled as ident below
            }
            if (Is("efun") && Peek().Text == "::")
            {
                Advance(); Advance();
                fr.Name = ExpectIdent();
                while (Accept(","))
                    fr.BoundArgs.Add(ParseAssignment());
            }
            else if (Cur.Kind == TokKind.Ident && !Cur.Text.StartsWith("$") && !Reserved.Contains(Cur.Text) && (Peek().Text == ":" || Peek().Text == ","))
            {
                fr.Name = Cur.Text;
                Advance();
                while (Accept(","))
                {
                    fr.BoundArgs.Add(ParseAssignment());
                }
            }
            else
            {
                fr.ExprForm = ParseExpression();
            }
            Expect(":");
            Expect(")");
            return fr;
        }
        if (Is("("))
        {
            bool wasStringish = _primaryStringish;
            // could be block expression ( { } )? No. Could be class init (class)({ ... })
            Advance();
            if (Is("{"))
            {
                // block expression: ({ statements })  -- note: "({ " was consumed as "(" then "{" only when
                // the lexer split "({" -- but "({" is lexed as one token, so this is ({ ... }) array? handled above.
            }
            var inner = ParseExpression();
            Expect(")");
            _primaryStringish = wasStringish;
            return inner;
        }
        if (Is("{"))
        {
            // block expression
            var block = new BlockExpr { Line = tok.Line };
            Advance();
            while (!Is("}") && !AtEnd)
            {
                var s = ParseStatement();
                if (s != null) block.Body.Add(s);
            }
            Expect("}");
            return block;
        }
        if (Is("function") && Peek().Text == "(")
        {
            // FluffOS anonymous function: function(int x) { return x * 2; }
            Advance();
            var lam = new LambdaExpr { Line = tok.Line };
            Expect("(");
            if (!Is(")"))
            {
                while (true)
                {
                    if (Is("ref")) Advance();
                    string ptype = ParseType();
                    if (Is("ref")) Advance();
                    string pname = Cur.Kind == TokKind.Ident ? Cur.Text : "__arg" + lam.Params.Count;
                    if (Cur.Kind == TokKind.Ident) Advance();
                    if (Accept("...")) { }
                    lam.Params.Add((ptype, pname));
                    if (!Accept(",")) break;
                    if (Is(")")) throw new LpcCompileException("trailing comma in lambda parameter list", tok.Line);
                }
            }
            Expect(")");
            bool savedLamAsync = _inAsyncFunction; _inAsyncFunction = false;
            _dollarMax.Push(0);
            var body = ParseBlockStatement() as BlockStmt;
            int dmax = _dollarMax.Pop();
            for (int di = lam.Params.Count + 1; di <= dmax; di++)
                lam.Params.Add(("mixed", "__dollar" + di));
            _inAsyncFunction = savedLamAsync;
            lam.Body = new BlockExpr { Body = body?.Body ?? new List<Stmt>(), Line = body?.Line ?? tok.Line };
            return lam;
        }
        if (Is("function"))
        {
            // "function" as a cast/type: (function)x
            Advance();
            var operand = ParseUnary();
            return new CastExpr { TypeName = "function", Operand = operand, Line = tok.Line };
        }
        if (Is("new"))
        {
            Advance();
            if (Is("(") && Peek().Text == "class")
            {
                Advance(); Advance();   // consume ( class
                string cname = ExpectIdent();
                var ci = new ClassInitExpr { ClassName = cname, Line = tok.Line };
                while (Accept(","))
                {
                    string field = ExpectIdent();
                    Expect(":");
                    ci.NamedFields.Add(new KeyValuePair<string, Expr>(field, ParseAssignment()));
                }
                Expect(")");
                return ci;
            }
            var args = ParseArgs();
            return new CallExpr { Name = "new", Args = args, Line = tok.Line };
        }
        if (Is("::"))
        {
            // ::func() -- call in the direct parent
            Advance();
            string name = ExpectIdent();
            return new CallExpr { Name = name, InheritTarget = "::", Args = null, Line = tok.Line };
        }
        if (tok.Kind == TokKind.Ident)
        {
            string name = tok.Text;
            Advance();
            if (name == "$" && Is("("))
            {
                // $(expr): FluffOS closure capture, evaluated at closure build time.
                Advance();
                var inner = ParseExpression();
                Expect(")");
                return new DollarCaptureExpr { Inner = inner, Line = tok.Line };
            }
            if (name == "class" && Cur.Kind == TokKind.Ident) { name = "class " + Cur.Text; Advance(); }
            if (Is("::"))
            {
                Advance();
                string fnName = ExpectIdent();
                var call = new CallExpr { Name = fnName, InheritTarget = name, Args = null, Line = tok.Line, File = tok.File };
                return call;
            }
            if (name.Length > 1 && name[0] == '$' && int.TryParse(name.Substring(1), out int dn) && _dollarMax.Count > 0)
            {
                var arr = _dollarMax.ToArray();
                if (dn > arr[0]) { _dollarMax.Pop(); _dollarMax.Push(dn); }
                return new IdentExpr("__dollar" + dn) { Line = tok.Line };
            }
            return new IdentExpr(name) { Line = tok.Line };
        }
        throw Error("unexpected token '" + tok + "'");
    }
}
