using System.Text;
using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Lpc;

/// <summary>
/// C-style preprocessor for LPC: #include, #define (object- and function-like),
/// #if/#ifdef/#ifndef/#elif/#else/#endif, #pragma, #echo, #undef.
/// Produces a flat token stream with text blocks (@END / @@END) expanded.
/// </summary>
public sealed class Preprocessor
{
    public sealed class Macro
    {
        public string Name;
        public List<string> Params;       // null for object-like
        public bool Varargs;
        public List<Token> Body = new();
    }

    sealed class Cond
    {
        public bool Active;        // this branch is emitting
        public bool Taken;         // some branch already taken
        public bool ParentActive;  // enclosing region was active
        public bool SawElse;
    }

    readonly Dictionary<string, Macro> _macros = new(StringComparer.Ordinal);
    readonly List<Cond> _conds = new();
    readonly List<Token> _output = new();
    readonly List<Token> _expanded = new();

    // Expand buffered tokens with the macro table as it stands now, so a
    // later #define/#undef cannot retroactively change earlier code.
    void FlushExpand()
    {
        if (_output.Count == 0) return;
        _expanded.AddRange(ExpandMacros(_output));
        _output.Clear();
    }
    readonly Func<string, string> _resolveInclude;   // include path -> source text or null
    public Func<string, string, string, (string Content, string Resolved)> ResolveInclude2;   // (compiled, from, path)
    string _currentFile;
    readonly HashSet<string> _includeStack = new(StringComparer.Ordinal);
    readonly List<string> _includeList = new();
    readonly string _fileName;
    public bool ShowErrorContext = true;
    public static Func<string, bool> EfunExists;
    public static bool SaneExplodeString = true;
    public static bool ReversibleExplodeString;
    public static string MudName = "NeolithSharp";
    /// <summary>Config-supplied predefined string macros (name -> value).</summary>
    public static Dictionary<string, string> ExtraMacros = new();
    public bool Pedantic;
    public List<string> Warnings = new();

    public Preprocessor(string fileName, Func<string, string> resolveInclude)
    {
        _fileName = fileName;
        _currentFile = fileName;
        _resolveInclude = resolveInclude;
        // Built-in macros.
        DefineSimple("__LPC__", TokenOf("1"));
        DefineSimple("__NEOLITH__", TokenOf("1"));
        DefineSimple("__NEOLITHSHARP__", TokenOf("1"));
        DefineSimple("__FLUFFOS_COMPAT__", TokenOf("1"));
        DefineSimple("FLUFFOS", TokenOf("1"));
        DefineSimple("__ARCH__", new Token { Kind = TokKind.String, Str = Encoding.UTF8.GetBytes("NeolithSharp") });
        DefineSimple("MUD_NAME", new Token { Kind = TokKind.String, Str = Encoding.UTF8.GetBytes(MudName) });
        foreach (var (macroName, macroValue) in ExtraMacros)
            DefineSimple(macroName, new Token { Kind = TokKind.String, Str = Encoding.UTF8.GetBytes(macroValue) });
        DefineSimple("__VERSION__", new Token { Kind = TokKind.String, Str = Encoding.UTF8.GetBytes("neolith-sharp") });
        DefineSimple("__SAVE_EXTENSION__", new Token { Kind = TokKind.String, Str = Encoding.UTF8.GetBytes(".o") });
        // FluffOS built-in predefines (see lexer_utils.cc:init_lexer).
        DefineInt("SIZEOFINT", 8);
        DefineInt("__USE_SQLITE3__", 3);
        DefineInt("__DEFAULT_DB__", 3);
        DefineInt("MAX_INT", long.MaxValue);
        DefineInt("MIN_INT", -long.MaxValue);   // FluffOS: MIN_INT == -MAX_INT
        DefineSimple("MAX_FLOAT", TokenOf(double.MaxValue.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
        DefineSimple("MIN_FLOAT", TokenOf(double.MinValue.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
        if (SaneExplodeString) DefineSimple("__SANE_EXPLODE_STRING__", Array.Empty<Token>());
        if (ReversibleExplodeString) DefineSimple("__REVERSIBLE_EXPLODE_STRING__", Array.Empty<Token>());
        foreach (var name in new[] { "HAS_ED", "HAS_PRINTF", "HAS_RUSAGE", "HAS_DEBUG_LEVEL",
                     "__CACHE_STATS__", "__STRING_STATS__", "__CLASS_STATS__", "__ARRAY_STATS__",
                     "__CALLOUT_HANDLES__", "__ARGUMENTS_IN_TRACEBACK__", "__LOCALS_IN_TRACEBACK__",
                     "__DEBUG_MACRO__", "__PACKAGE_COMPRESS__", "__PACKAGE_CRYPTO__", "__PACKAGE_PCRE__", "__PACKAGE_SOCKETS__", "__PACKAGE_CONTRIB__", "__PACKAGE_ASYNC__", "__PACKAGE_DB__", "__PACKAGE_FFI__", "__PACKAGE_PARSER__", "__PACKAGE_SHA1__" })
            DefineSimple(name, Array.Empty<Token>());
    }

    Token[] TokenOf(string text) => Lexer.TokenizeLine(text, 0, _fileName, ref _dummy).ToArray();
    bool _dummy;

    void DefineInt(string name, long value) =>
        DefineSimple(name, new Token { Kind = TokKind.Int, Int = value, Text = value.ToString(System.Globalization.CultureInfo.InvariantCulture) });

    void DefineSimple(string name, params Token[] body)
    {
        _macros[name] = new Macro { Name = name, Body = body.ToList() };
    }

    public IReadOnlyList<string> IncludedFiles => _includeList;

    /// <summary>Default include resolver used by tools: mudlib-relative paths only.</summary>
    public static string ResolveInclude(string fromFile, string path) => null;

    bool Active => _conds.Count == 0 || _conds[^1].Active;
    public int LineOffset;

    public List<Token> Process(string source)
    {
        if (source.IndexOf('\0') >= 0)
            throw new LpcCompileException("NUL byte in source file");
        var lines = SplitLines(source);
        int lineNo = 0;
        bool inBlockComment = false;
        for (int li = 0; li < lines.Count; li++)
        {
            lineNo++;
            string line = lines[li];
            string trimmedStart = line.TrimStart();
            if (trimmedStart.StartsWith('#'))
            {
                string directive = trimmedStart.Substring(1).Trim();
                int liBefore = li;
                HandleDirective(directive, lineNo, ref li, lines);
                lineNo += li - liBefore;
                if (LineOffset != 0) { lineNo += LineOffset; LineOffset = 0; }
                continue;
            }
            if (!Active) continue;
            // If a block comment is open, consume its prefix first so an @ inside a
            // comment can never be mistaken for a text-block start.
            if (inBlockComment)
            {
                int endc = line.IndexOf("*/", StringComparison.Ordinal);
                if (endc < 0) continue;
                inBlockComment = false;
                line = line.Substring(endc + 2);
            }
            // Text block: @TERM after an operator/expression start.
            if (TryTextBlock(line, ref li, lines, lineNo, out var blockTokens))
            {
                _output.AddRange(blockTokens);
                lineNo += CountLinesConsumed;
                continue;
            }
            // Multiline string literal: join following lines until the quote closes.
            while ((HasUnterminatedString(line) || HasUnterminatedTemplate(line)) && li + 1 < lines.Count)
            {
                li++;
                lineNo++;
                line += (HasUnterminatedTemplate(line) && !HasUnterminatedString(line) ? "" : "\n") + lines[li];
            }
            var toks = Lexer.TokenizeLine(line, lineNo, _currentFile, ref inBlockComment);
            foreach (var t in toks) _output.Add(t);
            if (inBlockComment) continue;
        }
        if (_conds.Count > 0) throw new LpcCompileException("Unterminated #if", lineNo);
        FlushExpand();
        return _expanded;
    }

    static bool HasUnterminatedTemplate(string line)
    {
        bool inStr = false, inTpl = false, inChar = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\' && (inStr || inChar || inTpl)) { i++; continue; }
            if (inStr) { if (c == '"') inStr = false; continue; }
            if (inChar) { if (c == '\'') inChar = false; continue; }
            if (inTpl) { if (c == '`') inTpl = false; continue; }
            if (c == '"') { inStr = true; continue; }
            if (c == '\'') { inChar = true; continue; }
            if (c == '`') inTpl = true;
            else if (c == '/' && i + 1 < line.Length && line[i + 1] == '/') break;
        }
        return inTpl;
    }

    static bool HasUnterminatedString(string line)
    {
        bool inStr = false, inChar = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\') { i++; continue; }
            if (inStr) { if (c == '"') inStr = false; continue; }
            if (inChar) { if (c == '\'') inChar = false; continue; }
            if (c == '"') inStr = true;
            else if (c == '\'') inChar = true;
            else if (c == '/' && i + 1 < line.Length && line[i + 1] == '/') break;
        }
        return inStr;
    }

    int CountLinesConsumed;
    bool _pendingLineContinuation;

    static List<string> SplitLines(string source)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        foreach (char c in source)
        {
            if (c == '\r') continue;
            if (c == '\n') { result.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        if (sb.Length > 0) result.Add(sb.ToString());
        return result;
    }

    // ---- directives ----

    void HandleDirective(string text, int lineNo, ref int li, List<string> lines)
    {
        // Join backslash continuations (splice-first: no space inside a string).
        while (text.EndsWith('\\') && li + 1 < lines.Count)
        {
            string head = text.Substring(0, text.Length - 1);
            bool inStr = false, inTpl = false;
            for (int i = 0; i < head.Length; i++)
            {
                if (head[i] == '\\') { i++; continue; }
                if (head[i] == '"' && !inTpl) inStr = !inStr;
                else if (head[i] == '`' && !inStr) inTpl = !inTpl;
            }
            // Splice-first: inside a literal the continuation line is verbatim.
            text = (inStr || inTpl) ? head + lines[++li] : head.TrimEnd() + " " + lines[++li].Trim();
        }
        // A block comment opened on a directive line may close on a later line.
        while (HasUnclosedBlockComment(text) && li + 1 < lines.Count)
            text += " " + lines[++li].Trim();
        text = StripDirectiveComments(text).Trim();
        int sp = 0;
        while (sp < text.Length && (char.IsLetter(text[sp]) || text[sp] == '_')) sp++;
        string name = text.Substring(0, sp);
        string rest = text.Substring(sp).Trim();

        switch (name)
        {
            case "line":
                if (int.TryParse(rest.Split(' ')[0], out int ln)) LineOffset = (ln - 1) - lineNo;
                break;
            case "include": if (Active) { FlushExpand(); DoInclude(rest, lineNo); } break;
            case "define": if (Active) { FlushExpand(); DoDefine(rest, lineNo); } break;
            case "undef": if (Active) { FlushExpand(); _macros.Remove(FirstWord(rest)); } break;
            case "ifdef": PushCond(Active && _macros.ContainsKey(FirstWord(rest))); break;
            case "ifndef": PushCond(Active && !_macros.ContainsKey(FirstWord(rest))); break;
            case "if": PushCond(Active && EvalCondition(rest, lineNo)); break;
            case "elif":
                {
                    if (_conds.Count == 0) throw new LpcCompileException("#elif without #if", lineNo);
                    var c = _conds[^1];
                    if (c.SawElse) throw new LpcCompileException("#elif after #else", lineNo);
                    if (!c.ParentActive || c.Taken) c.Active = false;
                    else if (EvalCondition(rest, lineNo)) { c.Active = true; c.Taken = true; }
                    else c.Active = false;
                    break;
                }
            case "else":
                {
                    if (_conds.Count == 0) throw new LpcCompileException("#else without #if", lineNo);
                    var c = _conds[^1];
                    if (c.SawElse) throw new LpcCompileException("second #else", lineNo);
                    c.SawElse = true;
                    c.Active = c.ParentActive && !c.Taken;
                    if (c.Active) c.Taken = true;
                    break;
                }
            case "endif":
                if (_conds.Count == 0) throw new LpcCompileException("#endif without #if", lineNo);
                _conds.RemoveAt(_conds.Count - 1);
                break;
            case "pragma":
                if (Active) DoPragma(rest.Split(' ', StringSplitOptions.RemoveEmptyEntries));
                break;
            case "echo":
                if (Active) Console.WriteLine("#echo: " + rest);
                break;
            case "":
                break;
            default:
                if (Active) Warnings.Add(_fileName + ":" + lineNo + ": unknown directive #" + name);
                break;
        }
        void job() { }
    }

    static bool HasUnclosedBlockComment(string text)
    {
        bool inStr = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inStr)
            {
                if (c == '\\') i++;
                else if (c == '"') inStr = false;
                continue;
            }
            if (c == '"') { inStr = true; continue; }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/') return false;
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end < 0) return true;
                i = end + 1;
            }
        }
        return false;
    }

    static string StripDirectiveComments(string text)
    {
        var sb = new System.Text.StringBuilder();
        bool inStr = false, inTpl = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inStr || inTpl)
            {
                sb.Append(c);
                if (c == '\\' && i + 1 < text.Length) sb.Append(text[++i]);
                else if (inStr && c == '"') inStr = false;
                else if (inTpl && c == '`') inTpl = false;
                continue;
            }
            if (c == '"') { inStr = true; sb.Append(c); continue; }
            if (c == '`') { inTpl = true; sb.Append(c); continue; }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/') break;
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                int end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? text.Length : end + 1;
                sb.Append(' ');
                continue;
            }
            // spliced comment-open: "/ *" from "/\" + "* ..."
            if (c == '/' && i + 2 < text.Length && text[i + 1] == ' ' && text[i + 2] == '*')
            {
                int end = text.IndexOf("*/", i + 3, StringComparison.Ordinal);
                if (end >= 0) { i = end + 1; sb.Append(' '); continue; }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    void PushCond(bool value) => _conds.Add(new Cond { Active = value, Taken = value, ParentActive = _conds.Count == 0 || _conds[^1].Active });

    static string FirstWord(string s)
    {
        s = s.Trim();
        int i = 0;
        while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_' || s[i] == '$')) i++;
        return s.Substring(0, i);
    }

    bool EvalCondition(string text, int lineNo)
    {
        var toks = ExpandMacros(Lexer.TokenizeLine(text, lineNo, _fileName, ref _dummy), allowDefined: true, forCondition: true);
        int pos = 0;
        try
        {
            long v = ParseCondExpr(toks, ref pos, 0);
            return v != 0;
        }
        catch (Exception e)
        {
            throw new LpcCompileException("bad #if expression: " + e.Message, lineNo);
        }
    }

    // C-ish constant expression for #if, evaluated with explicit stacks:
    // macro expansion can produce hundreds of thousands of unary/paren/
    // ternary tokens (FluffOS deep_macro_nesting).
    long ParseCondExpr(List<Token> t, ref int pos, int minPrec)
    {
        var vals = new List<long>();
        var ops = new List<string>();   // binary op, "(", "?", "u!" etc
        bool expectOperand = true;
        int Prec(string op) => op switch
        {
            "?" => 0, "||" => 1, "&&" => 2, "|" => 2, "^" => 3, "&" => 3,
            "==" or "!=" => 4, "<" or ">" or "<=" or ">=" => 5,
            "<<" or ">>" => 6, "+" or "-" => 7, "*" or "/" or "%" => 8, _ => -1,
        };
        void ApplyTop()
        {
            string op = ops[^1]; ops.RemoveAt(ops.Count - 1);
            if (op.StartsWith("u"))
            {
                long v = vals[^1]; vals.RemoveAt(vals.Count - 1);
                vals.Add(op switch { "u!" => v == 0 ? 1 : 0, "u~" => ~v, "u-" => -v, _ => v });
                return;
            }
            if (op == "?")
            {
                long f = vals[^1]; vals.RemoveAt(vals.Count - 1);
                long tr = vals[^1]; vals.RemoveAt(vals.Count - 1);
                long c = vals[^1]; vals.RemoveAt(vals.Count - 1);
                vals.Add(c != 0 ? tr : f);
                return;
            }
            long rhs = vals[^1]; vals.RemoveAt(vals.Count - 1);
            long lhs = vals[^1]; vals.RemoveAt(vals.Count - 1);
            vals.Add(op switch
            {
                "||" => lhs != 0 || rhs != 0 ? 1 : 0,
                "&&" => lhs != 0 && rhs != 0 ? 1 : 0,
                "==" => lhs == rhs ? 1 : 0,
                "!=" => lhs != rhs ? 1 : 0,
                "<" => lhs < rhs ? 1 : 0,
                ">" => lhs > rhs ? 1 : 0,
                "<=" => lhs <= rhs ? 1 : 0,
                ">=" => lhs >= rhs ? 1 : 0,
                "+" => lhs + rhs,
                "-" => lhs - rhs,
                "*" => lhs * rhs,
                "/" => rhs == 0 ? 0 : lhs == long.MinValue && rhs == -1 ? long.MinValue : lhs / rhs,
                "%" => rhs == 0 || (lhs == long.MinValue && rhs == -1) ? 0 : lhs % rhs,
                "&" => lhs & rhs,
                "|" => lhs | rhs,
                "^" => lhs ^ rhs,
                "<<" => lhs << (int)(rhs & 63),
                ">>" => lhs >> (int)(rhs & 63),
                _ => 0,
            });
        }
        while (pos < t.Count)
        {
            var tok = t[pos];
            if (expectOperand)
            {
                if (tok.Kind == TokKind.Operator && (tok.Text == "!" || tok.Text == "~" || tok.Text == "-" || tok.Text == "+"))
                { ops.Add("u" + tok.Text); pos++; continue; }
                if (tok.Kind == TokKind.Operator && tok.Text == "(")
                { ops.Add("("); pos++; continue; }
                if (tok.Kind == TokKind.Int) { vals.Add(tok.Int); pos++; }
                else if (tok.Kind == TokKind.Ident)
                {
                    string name = tok.Text; pos++;
                    if (name == "defined" || name == "efun_defined")
                    {
                        bool paren = pos < t.Count && t[pos].Text == "(";
                        if (paren) pos++;
                        string n = pos < t.Count ? t[pos].Text : "";
                        if (pos < t.Count) pos++;
                        if (paren && pos < t.Count && t[pos].Text == ")") pos++;
                        vals.Add(name == "defined" ? (_macros.ContainsKey(n) ? 1 : 0)
                            : (EfunExists != null && EfunExists(n) ? 1 : 0));
                    }
                    else vals.Add(0);
                }
                else { vals.Add(0); pos++; }
                // apply pending unary ops
                while (ops.Count > 0 && ops[^1].StartsWith("u")) ApplyTop();
                expectOperand = false;
                continue;
            }
            if (tok.Kind != TokKind.Operator) break;
            string op = tok.Text;
            if (op == ")")
            {
                pos++;
                while (ops.Count > 0 && ops[^1] != "(") ApplyTop();
                if (ops.Count > 0) ops.RemoveAt(ops.Count - 1);
                while (ops.Count > 0 && ops[^1].StartsWith("u")) ApplyTop();
                continue;
            }
            if (op == ":")
            {
                pos++;
                // finish the true-branch expression up to the matching '?'
                while (ops.Count > 0 && ops[^1] != "?" && ops[^1] != "(") ApplyTop();
                expectOperand = true;
                continue;
            }
            int prec = Prec(op);
            if (prec < 0) break;
            pos++;
            if (op == "?")
            {
                ops.Add("?");
            }
            else
            {
                while (ops.Count > 0 && ops[^1] != "(" && ops[^1] != "?" && Prec(ops[^1]) >= prec) ApplyTop();
                ops.Add(op);
            }
            expectOperand = true;
        }
        while (ops.Count > 0)
        {
            if (ops[^1] == "(") { ops.RemoveAt(ops.Count - 1); continue; }
            ApplyTop();
        }
        return vals.Count > 0 ? vals[^1] : 0;
    }

    void DoDefine(string text, int lineNo)
    {
        text = text.Trim();
        int i = 0;
        while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_' || text[i] == '$')) i++;
        if (i == 0) throw new LpcCompileException("#define without a name", lineNo);
        string name = text.Substring(0, i);
        var macro = new Macro { Name = name };
        if (i < text.Length && text[i] == '(')
        {
            // Function-like: parameter list must touch the name (C rule).
            int close = text.IndexOf(')', i);
            if (close < 0) throw new LpcCompileException("bad #define parameter list", lineNo);
            string paramText = text.Substring(i + 1, close - i - 1);
            macro.Params = new List<string>();
            if (paramText.Trim().Length > 0)
            foreach (var p in paramText.Split(',', StringSplitOptions.TrimEntries))
            {
                if (p == "...") { macro.Varargs = true; macro.Params.Add("__VA_ARGS__"); continue; }
                bool okParam = p.Length > 0 && (char.IsLetter(p[0]) || p[0] == '_' || p[0] == '$')
                    && p.All(ch => char.IsLetterOrDigit(ch) || ch == '_' || ch == '$');
                if (!okParam) throw new LpcCompileException("bad macro parameter '" + p + "'", lineNo);
                if (macro.Params.Contains(p)) throw new LpcCompileException("duplicate macro parameter '" + p + "'", lineNo);
                macro.Params.Add(p);
            }
            i = close + 1;
        }
        string body = text.Substring(i).Trim();
        bool bc = false;
        macro.Body = Lexer.TokenizeLine(body, lineNo, _fileName, ref bc);
        _macros[name] = macro;
    }

    void DoPragma(string[] parts)
    {
        if (parts.Length == 0) return;
        switch (parts[0])
        {
            case "strict_types": case "save_types": case "save_binary": case "warnings":
            case "no_strict_types": case "no_save_types": case "no_save_binary": case "no_warnings":
                break;
            case "show_error_context": ShowErrorContext = true; break;
            case "no_show_error_context": ShowErrorContext = false; break;
            case "pedantic": Pedantic = true; break;
            default: Warnings.Add(_fileName + ": unknown #pragma " + parts[0]); break;
        }
    }

    void DoInclude(string text, int lineNo)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        bool system = text[0] == '<';
        string path;
        if (text[0] == '"' || text[0] == '<')
        {
            char close = text[0] == '"' ? '"' : '>';
            int end = text.IndexOf(close, 1);
            path = end > 0 ? text.Substring(1, end - 1) : text.Substring(1);
        }
        else
        {
            // #include MACRO
            path = text;
        }
        string content;
        string resolved = path;
        if (ResolveInclude2 != null)
        {
            var r = ResolveInclude2(_fileName, _currentFile, path);
            content = r.Content;
            if (r.Resolved != null) resolved = r.Resolved;
        }
        else content = _resolveInclude(path);
        if (content == null)
            throw new LpcCompileException("Could not find include file: " + path, lineNo);
        if (_includeStack.Contains(resolved)) return;   // include guard style repeat: skip silently
        _includeStack.Add(resolved);
        _includeList.Add(resolved);
        var sub = new Preprocessor(_fileName, _resolveInclude) { ResolveInclude2 = ResolveInclude2, _currentFile = resolved };
        foreach (var kv in _macros) sub._macros[kv.Key] = kv.Value;   // macro state flows into includes
        sub.ShowErrorContext = ShowErrorContext;
        var toks = sub.Process(content);
        foreach (var t in toks) _expanded.Add(t);
        foreach (var kv in sub._macros) _macros[kv.Key] = kv.Value;
        _includeList.AddRange(sub._includeList);
        _includeStack.Remove(resolved);
    }

    // ---- text blocks ----

    bool TryTextBlock(string line, ref int li, List<string> lines, int lineNo, out List<Token> tokens)
    {
        tokens = null;
        int i = 0;
        while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
        bool array = false;
        int at = -1;
        // find @ or @@ not inside a string on this line
        for (int j = 0; j < line.Length; j++)
        {
            if (line[j] == '"' || line[j] == '\'')
            {
                char q = line[j];
                j++;
                while (j < line.Length && line[j] != q) { if (line[j] == '\\') j++; j++; }
                continue;
            }
            if (line[j] == '/' && j + 1 < line.Length && line[j + 1] == '/') break;
            if (line[j] == '@')
            {
                if (j + 1 < line.Length && line[j + 1] == '@') { array = true; at = j + 2; }
                else at = j + 1;
                break;
            }
        }
        if (at < 0) return false;
        int k = at;
        while (k < line.Length && (char.IsLetterOrDigit(line[k]) || line[k] == '_')) k++;
        string term = line.Substring(at, k - at);
        if (term.Length == 0) throw new LpcCompileException("illegal heredoc start", lineNo);
        // Terminator is the rest of the line (whitespace allowed after).
        if (line.Substring(k).Trim().Length != 0) return false;

        string prefix = line.Substring(0, at - (array ? 2 : 1));
        var contentLines = new List<string>();
        string suffix = "";
        int consumed = 0;
        int idx = li + 1;
        while (idx < lines.Count)
        {
            consumed++;
            string t = lines[idx].TrimStart();
            if (t.StartsWith(term) && (t.Length == term.Length || !char.IsLetterOrDigit(t[term.Length]) && t[term.Length] != '_'))
            {
                suffix = t.Substring(term.Length);
                break;
            }
            contentLines.Add(lines[idx]);
            idx++;
        }
        li += consumed;
        CountLinesConsumed = consumed;
        tokens = new List<Token>();
        bool bc = false;
        tokens.AddRange(Lexer.TokenizeLine(prefix, lineNo, _fileName, ref bc));
        if (array)
        {
            tokens.Add(Token.Op("(", lineNo, _fileName)); tokens.Add(Token.Op("{", lineNo, _fileName));
            for (int n = 0; n < contentLines.Count; n++)
            {
                if (n > 0) tokens.Add(Token.Op(",", lineNo, _fileName));
                tokens.Add(new Token { Kind = TokKind.String, Str = System.Text.Encoding.UTF8.GetBytes(contentLines[n]), Line = lineNo, File = _fileName });
            }
            tokens.Add(Token.Op("}", lineNo, _fileName)); tokens.Add(Token.Op(")", lineNo, _fileName));
        }
        else
        {
            var sb = new StringBuilder();
            foreach (var l in contentLines) sb.Append(l).Append('\n');
            tokens.Add(new Token { Kind = TokKind.String, Str = System.Text.Encoding.UTF8.GetBytes(sb.ToString()), Line = lineNo, File = _fileName });
        }
        if (suffix.Trim().Length > 0)
        {
            bool bc2 = false;
            tokens.AddRange(Lexer.TokenizeLine(suffix, lineNo + consumed, _fileName, ref bc2));
        }
        return true;
    }

    // ---- macro expansion ----

    /// <summary>
    /// Expand object- and function-like macros in a token list. Recursion is
    /// bounded by the "blue paint" rule: a macro is not re-expanded inside itself.
    /// </summary>
    public List<Token> ExpandMacros(List<Token> input, bool allowDefined = false, bool forCondition = false)
    {
        var result = new List<Token>();
        var disabled = new HashSet<string>(StringComparer.Ordinal);
        ExpandInto(input, 0, result, disabled, allowDefined);
        return result;
    }

    void ExpandInto(List<Token> input, int start, List<Token> output, HashSet<string> disabled, bool allowDefined, int macroDepth = 0)
    {
        if (macroDepth > 65535) throw new LpcCompileException("Macro expansion nested too deep");
        for (int i = start; i < input.Count; i++)
        {
            var tok = input[i];
            if (tok.Kind != TokKind.Ident || disabled.Contains(tok.Text)) { output.Add(tok); continue; }
            // __FILE__/__LINE__ expand at the point of use, even outside macros.
            if (tok.Text == "__LINE__") { output.Add(new Token { Kind = TokKind.Int, Int = tok.Line, Line = tok.Line, File = tok.File }); continue; }
            if (tok.Text == "__FILE__") { output.Add(new Token { Kind = TokKind.String, Str = Encoding.UTF8.GetBytes(FileMacro(_fileName)), Line = tok.Line, File = tok.File }); continue; }
            if (tok.Text == "__DIR__") { string f = _fileName ?? ""; int slash = f.LastIndexOf('/'); string dir = slash >= 0 ? f.Substring(0, slash + 1) : "/"; output.Add(new Token { Kind = TokKind.String, Str = Encoding.UTF8.GetBytes(dir), Line = tok.Line, File = tok.File }); continue; }
            if (allowDefined && (tok.Text == "defined" || tok.Text == "efun_defined"))
            {
                // defined(NAME) / defined NAME: the name is never macro-expanded.
                output.Add(tok);
                bool paren = i + 1 < input.Count && input[i + 1].Text == "(";
                if (paren) output.Add(input[++i]);
                if (i + 1 < input.Count) output.Add(input[++i]);
                if (paren && i + 1 < input.Count && input[i + 1].Text == ")") output.Add(input[++i]);
                continue;
            }
            if (!_macros.TryGetValue(tok.Text, out var macro)) { output.Add(tok); continue; }
            if (macro.Params == null)
            {
                var body = Substitute(macro, null, tok);
                disabled.Add(macro.Name);
                ExpandInto(body, 0, output, disabled, allowDefined, macroDepth + 1);
                disabled.Remove(macro.Name);
                continue;
            }
            // Function-like: must be followed by '('.
            if (i + 1 >= input.Count || input[i + 1].Text != "(") { output.Add(tok); continue; }
            int depth = 0, auxDepth = 0, j = i + 1;
            var parenAgg = new Stack<bool>();
            var args = new List<List<Token>>();
            var current = new List<Token>();
            for (; j < input.Count; j++)
            {
                var t = input[j];
                if (t.Text == "(" && t.Kind == TokKind.Operator)
                {
                    bool agg = depth >= 1 && j + 1 < input.Count && (input[j + 1].Text == "{" || input[j + 1].Text == "[");
                    parenAgg.Push(agg);
                    if (agg) auxDepth++;
                    else
                    {
                        depth++;
                        if (depth == 1) continue;
                    }
                }
                else if (t.Text == ")" && t.Kind == TokKind.Operator)
                {
                    bool agg = parenAgg.Count > 0 && parenAgg.Pop();
                    if (agg) auxDepth--;
                    else
                    {
                        depth--;
                        if (depth == 0) break;
                    }
                }
                else if (t.Text == "," && t.Kind == TokKind.Operator && depth == 1 && auxDepth == 0)
                {
                    args.Add(current); current = new List<Token>(); continue;
                }
                current.Add(t);
            }
            if (depth != 0) { output.Add(tok); continue; }
            args.Add(current);
            if (args.Count == 1 && args[0].Count == 0 && macro.Params.Count == 0) args.Clear();
            // Arguments are fully macro-expanded before substitution, so a
            // nested use of the same macro in an argument still expands.
            args = args.Select(a =>
            {
                var o = new List<Token>();
                ExpandInto(a, 0, o, disabled, allowDefined, macroDepth + 1);
                return o;
            }).ToList();
            var expanded = Substitute(macro, args, tok);
            disabled.Add(macro.Name);
            ExpandInto(expanded, 0, output, disabled, allowDefined, macroDepth + 1);
            disabled.Remove(macro.Name);
            i = j;
        }
    }

    List<Token> Substitute(Macro macro, List<List<Token>> args, Token origin)
    {
        var result = new List<Token>();
        for (int bi = 0; bi < macro.Body.Count; bi++)
        {
            var t = macro.Body[bi];
            // "#param" stringizes the argument.
            if (macro.Params != null && t.Kind == TokKind.Operator && t.Text == "#" && bi + 1 < macro.Body.Count
                && macro.Body[bi + 1].Kind == TokKind.Ident && macro.Params.Contains(macro.Body[bi + 1].Text))
            {
                int ai = macro.Params.IndexOf(macro.Body[bi + 1].Text);
                string text = ai < args.Count ? string.Concat(args[ai].Select((x, xi) => (xi > 0 && x.SpaceBefore ? " " : "") + x.ToString())) : "";
                result.Add(new Token { Kind = TokKind.String, Str = Encoding.UTF8.GetBytes(text), Line = origin.Line, File = origin.File });
                bi++;
                continue;
            }
            // "a ## b" pastes the neighbouring tokens.
            if (t.Kind == TokKind.Operator && t.Text == "##" && bi + 2 < macro.Body.Count
                && macro.Body[bi + 1].Text == "#" && macro.Params != null && macro.Params.Contains(macro.Body[bi + 2].Text))
            {
                int ai2 = macro.Params.IndexOf(macro.Body[bi + 2].Text);
                string text2 = ai2 < args.Count ? string.Concat(args[ai2].Select((x, xi) => (xi > 0 && x.SpaceBefore ? " " : "") + x.ToString())) : "";
                result.Add(new Token { Kind = TokKind.String, Str = Encoding.UTF8.GetBytes(text2), Line = origin.Line, File = origin.File });
                bi += 2;
                continue;
            }
            if (t.Kind == TokKind.Operator && t.Text == "##")
            {
                var left = result.Count > 0 ? result[^1] : null;
                var rightTok = bi + 1 < macro.Body.Count ? macro.Body[++bi] : null;
                if (rightTok != null && rightTok.Kind == TokKind.Ident && macro.Params != null && macro.Params.Contains(rightTok.Text))
                {
                    int ai = macro.Params.IndexOf(rightTok.Text);
                    var argTokens = ai < args.Count ? args[ai] : new List<Token>();
                    if (left != null && argTokens.Count > 0)
                    {
                        string pasted = left.ToString() + argTokens[0].ToString();
                        result.RemoveAt(result.Count - 1);
                        var lexed = Lexer.TokenizeLine(pasted, origin.Line, origin.File, ref _dummy);
                        result.AddRange(lexed);
                        result.AddRange(argTokens.Skip(1));
                    }
                    else result.AddRange(argTokens);
                }
                else if (left != null && rightTok != null)
                {
                    string pasted = left.ToString() + rightTok.ToString();
                    result.RemoveAt(result.Count - 1);
                    var lexed = Lexer.TokenizeLine(pasted, origin.Line, origin.File, ref _dummy);
                    result.AddRange(lexed);
                }
                continue;
            }
            if (t.Kind == TokKind.Ident && macro.Params != null)
            {
                int pi = macro.Params.IndexOf(t.Text);
                if (pi >= 0)
                {
                    if (macro.Varargs && t.Text == "__VA_ARGS__")
                    {
                        for (int a = pi; a < args.Count; a++)
                        {
                            if (a > pi) result.Add(Token.Op(",", origin.Line, origin.File));
                            result.AddRange(args[a]);
                        }
                    }
                    else if (pi < args.Count)
                    {
                        result.AddRange(args[pi]);
                    }
                    continue;
                }
            }
            // __FILE__/__LINE__ expand at the point of use, in any macro body.
            if (t.Kind == TokKind.Ident && t.Text == "__LINE__")
            { result.Add(new Token { Kind = TokKind.Int, Int = origin.Line, Line = origin.Line, File = origin.File }); continue; }
            if (t.Kind == TokKind.Ident && t.Text == "__FILE__")
            { result.Add(new Token { Kind = TokKind.String, Str = Encoding.UTF8.GetBytes(FileMacro(_fileName)), Line = origin.Line, File = origin.File }); continue; }
            var copy = t;
            copy.Line = origin.Line;
            copy.File = origin.File;
            result.Add(copy);
        }
        return result;
    }

    // FluffOS __FILE__ includes the .lpc extension.
    static string FileMacro(string file)
    {
        if (string.IsNullOrEmpty(file)) return "";
        return file.EndsWith(".lpc") || file.EndsWith(".c") || file.EndsWith(".h") ? file : file + ".lpc";
    }
}
