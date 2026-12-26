using System.Text;
using NeolithSharp.Core;

namespace NeolithSharp.Lpc;

public enum TokKind { Ident, Int, Float, String, Operator, Eof }

/// <summary>A preprocessed LPC token carrying its source position.</summary>
public sealed class Token
{
    public TokKind Kind;
    public string Text = "";       // identifier / operator text
    public long Int;
    public double Float;
    public byte[] Str;            // decoded string bytes
    public int Line;
    public string File = "";
    public bool SpaceBefore;

    public static Token Op(string text, int line = 0, string file = "") => new() { Kind = TokKind.Operator, Text = text, Line = line, File = file };
    public static Token Id(string text) => new() { Kind = TokKind.Ident, Text = text };
    public override string ToString() => Kind switch
    {
        TokKind.Int => Int.ToString(),
        TokKind.Float => Float.ToString(System.Globalization.CultureInfo.InvariantCulture),
        TokKind.String => "\"" + Encoding.UTF8.GetString(Str ?? Array.Empty<byte>()) + "\"",
        _ => Text,
    };
}

/// <summary>
/// Raw source scanner for LPC: identifiers, numbers, character/string literals,
/// operators and comments. The preprocessor drives it line by line.
/// </summary>
public static class Lexer
{
    // Longest first so that e.g. "<<=" wins over "<<".
    static readonly string[] Operators =
    {
 "<<=", ">>=", "...", "&&=", "||=", "??=", "??", "->", "::", "..", "&&", "||", "==", "!=", "<=", ">=", "<<", ">>",
        "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "++", "--", "=>", "?.", "##",
        "+", "-", "*", "/", "%", "=", "<", ">", "!", "~", "&", "|", "^", "?", ":", ";", ",", ".", "(", ")", "[", "]", "{", "}", "#",
    };

    public static bool IsIdentStart(char c) => c == '_' || char.IsLetter(c) || c == '$';
    public static bool IsIdentChar(char c) => c == '_' || char.IsLetterOrDigit(c) || c == '$';

    /// <summary>Decode a LPC string body (the text between the quotes) into bytes.</summary>
    public static byte[] DecodeString(string body, int line, string file)
    {
        var ms = new MemoryStream();
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (c != '\\')
            {
                if (char.IsHighSurrogate(c) && i + 1 < body.Length && char.IsLowSurrogate(body[i + 1]))
                {
                    var bytes = Encoding.UTF8.GetBytes(body.Substring(i, 2));
                    ms.Write(bytes, 0, bytes.Length);
                    i++;
                }
                else AddUtf8(ms, c);
                continue;
            }
            if (++i >= body.Length) break;
            char e = body[i];
            switch (e)
            {
                case 'n': ms.WriteByte(10); break;
                case 't': ms.WriteByte(9); break;
                case 'r': ms.WriteByte(13); break;
                case 'b': ms.WriteByte(8); break;
                case 'a': ms.WriteByte(7); break;
                case 'e': ms.WriteByte(27); break;
                case '"': ms.WriteByte((byte)'"'); break;
                case '\\': ms.WriteByte((byte)'\\'); break;
                case '\'': ms.WriteByte((byte)'\''); break;
                case '\n': break;                    // line continuation
                case 'u': case 'U':
                    {
                        int digits = e == 'u' ? 4 : 8;
                        int v = 0, n = 0;
                        while (i + 1 < body.Length && n < digits && Uri.IsHexDigit(body[i + 1]))
                        {
                            v = v * 16 + Convert.ToInt32(body[i + 1].ToString(), 16);
                            i++; n++;
                        }
                        if (n != digits) { ms.WriteByte((byte)'\\'); ms.WriteByte((byte)e); break; }
                        // Surrogate pair: \uD83C\uDF46
                        if (v >= 0xD800 && v <= 0xDBFF && i + 6 < body.Length && body[i + 1] == '\\' && body[i + 2] == 'u')
                        {
                            int v2 = 0; bool ok = true;
                            for (int k = 0; k < 4; k++)
                            {
                                char h = body[i + 3 + k];
                                if (!Uri.IsHexDigit(h)) { ok = false; break; }
                                v2 = v2 * 16 + Convert.ToInt32(h.ToString(), 16);
                            }
                            if (ok && v2 >= 0xDC00 && v2 <= 0xDFFF)
                            {
                                v = 0x10000 + ((v - 0xD800) << 10) + (v2 - 0xDC00);
                                i += 6;
                            }
                        }
                        if (v >= 0xD800 && v <= 0xDFFF) v = 0xFFFD;
                        if (v > 0x10FFFF) v = 0xFFFD;
                        var ub = Encoding.UTF8.GetBytes(char.ConvertFromUtf32(v));
                        ms.Write(ub, 0, ub.Length);
                        break;
                    }
                case 'x':
                    {
                        int v = 0, n = 0;
                        while (i + 1 < body.Length && n < 2 && Uri.IsHexDigit(body[i + 1]))
                        {
                            v = v * 16 + Convert.ToInt32(body[i + 1].ToString(), 16);
                            i++; n++;
                        }
                        if (n == 0) { ms.WriteByte((byte)'x'); }
                        else ms.WriteByte((byte)v);
                        break;
                    }
                case '0': case '1': case '2': case '3': case '4': case '5': case '6': case '7':
                    {
                        int v = e - '0', n = 1;
                        while (i + 1 < body.Length && n < 3 && body[i + 1] >= '0' && body[i + 1] <= '7')
                        {
                            v = v * 8 + (body[i + 1] - '0'); i++; n++;
                        }
                        ms.WriteByte((byte)v);
                        break;
                    }
                default:
                    // Unknown escape: preserve backslash and the character (MudOS warns, keeps text).
                    ms.WriteByte((byte)'\\');
                    AddUtf8(ms, e);
                    break;
            }
        }
        return ms.ToArray();
    }

    static void AddUtf8(MemoryStream ms, char c)
    {
        if (char.IsHighSurrogate(c)) { ms.WriteByte((byte)'?'); return; }
        var bytes = Encoding.UTF8.GetBytes(c.ToString());
        ms.Write(bytes, 0, bytes.Length);
    }

    /// <summary>
    /// Tokenize one logical source line (no directives, no text blocks).
    /// Returns null when the line ends inside a block comment that continues.
    /// </summary>
    public static List<Token> TokenizeLine(string line, int lineNo, string file, ref bool inBlockComment)
    {
        var result = new List<Token>();
        int i = 0;
        bool space = false;
        while (i < line.Length)
        {
            char c = line[i];
            if (inBlockComment)
            {
                int end = line.IndexOf("*/", i, StringComparison.Ordinal);
                if (end < 0) { i = line.Length; break; }
                i = end + 2; inBlockComment = false; space = true; continue;
            }
            if (char.IsWhiteSpace(c)) { i++; space = true; continue; }
            if (c == '/' && i + 1 < line.Length && line[i + 1] == '/') break;
            if (c == '/' && i + 1 < line.Length && line[i + 1] == '*') { inBlockComment = true; i += 2; continue; }

            if (c == '`')
            {
                foreach (var tt in ScanTemplate(line, ref i, lineNo, file, ref inBlockComment))
                {
                    tt.Line = lineNo; tt.File = file;
                    result.Add(tt);
                }
                space = false;
                continue;
            }
            int start = i;
            Token tok;
            if (IsIdentStart(c))
            {
                i++;
                while (i < line.Length && IsIdentChar(line[i])) i++;
                string id = line.Substring(start, i - start);
                // Wide literals L"..." / L'x'
                if (id == "L" && i < line.Length && (line[i] == '"' || line[i] == '\''))
                {
                    tok = ScanQuoted(line, ref i, lineNo, file, wide: true);
                }
                else tok = new Token { Kind = TokKind.Ident, Text = id };
            }
            else if (char.IsDigit(c) || (c == '.' && i + 1 < line.Length && char.IsDigit(line[i + 1])))
            {
                tok = ScanNumber(line, ref i);
            }
            else if (c == '"')
            {
                tok = ScanQuoted(line, ref i, lineNo, file, wide: false);
            }
            else if (c == '\'')
            {
                tok = ScanChar(line, ref i, lineNo, file);
            }
            else
            {
                string? op = null;
                foreach (var candidate in Operators)
                {
                    if (string.CompareOrdinal(line, i, candidate, 0, candidate.Length) == 0) { op = candidate; break; }
                }
                if (op == null) { i++; continue; }   // unknown character: skip
                i += op.Length;
                tok = new Token { Kind = TokKind.Operator, Text = op };
            }
            tok.Line = lineNo; tok.File = file; tok.SpaceBefore = space;
            result.Add(tok);
            space = false;
        }
        return result;
    }

    static List<Token> ScanTemplate(string line, ref int i, int lineNo, string file, ref bool inBlockComment)
    {
        // `text ${expr} text` -> ( "text" + ("" + (expr)) + "text" )
        var tokens = new List<Token>();
        Token Op(string t) => new() { Kind = TokKind.Operator, Text = t };
        Token Str(string t) => new() { Kind = TokKind.String, Str = DecodeString(t, lineNo, file), Text = t };
        tokens.Add(Op("("));
        tokens.Add(Str(""));
        i++; // opening backtick
        var sb = new StringBuilder();
        bool first = false;
        void FlushText()
        {
            if (!first) tokens.Add(Op("+"));
            tokens.Add(Str(sb.ToString()));
            sb.Clear();
            first = false;
        }
        while (i < line.Length)
        {
            char c = line[i];
            if (c == '`') { i++; break; }
            if (c == '\\' && i + 1 < line.Length && (line[i + 1] == '`' || line[i + 1] == '$'))
            {
                sb.Append(line[i + 1]); i += 2; continue;
            }
            if (c == '$' && i + 1 < line.Length && line[i + 1] == '{')
            {
                FlushText();
                i += 2;
                int depth = 1, start = i;
                while (i < line.Length && depth > 0)
                {
                    char ch = line[i];
                    if (ch == '"' || ch == '\'' || ch == '`')
                    {
                        char q = ch; i++;
                        while (i < line.Length && line[i] != q) { if (line[i] == '\\') i++; i++; }
                        if (i < line.Length) i++;
                        continue;
                    }
                    if (ch == '{') depth++;
                    else if (ch == '}') { depth--; if (depth == 0) break; }
                    i++;
                }
                string exprText = line.Substring(start, i - start);
                if (i < line.Length) i++; // }
                tokens.Add(Op("+")); tokens.Add(new Token { Kind = TokKind.Ident, Text = "__template_coerce" }); tokens.Add(Op("(")); tokens.Add(Op("("));
                bool bc = false;
                tokens.AddRange(TokenizeLine(exprText, lineNo, file, ref bc));
                tokens.Add(Op(")")); tokens.Add(Op(")"));
                first = false;
                continue;
            }
            if (c == '\\' && i + 1 < line.Length) { sb.Append(c); sb.Append(line[i + 1]); i += 2; continue; }
            sb.Append(c); i++;
        }
        if (sb.Length > 0 || first) FlushText();
        tokens.Add(Op(")"));
        return tokens;
    }

    static Token ScanNumber(string line, ref int i)
    {
        int start = i;
        if (line[i] == '0' && i + 1 < line.Length && (line[i + 1] == 'x' || line[i + 1] == 'X' || line[i + 1] == 'b' || line[i + 1] == 'B'))
        {
            bool hexMode = line[i + 1] == 'x' || line[i + 1] == 'X';
            i += 2;
            while (i < line.Length && (hexMode ? Uri.IsHexDigit(line[i]) || line[i] == '_' : line[i] == '0' || line[i] == '1' || line[i] == '_')) i++;
            string digits = line.Substring(start + 2, i - start - 2).Replace("_", "");
            long v = 0;
            foreach (char d in digits) { int dv = d <= '9' ? d - '0' : char.ToLower(d) - 'a' + 10; int radix = hexMode ? 16 : 2; v = v > (long.MaxValue - dv) / radix ? long.MaxValue : v * radix + dv; }
            return new Token { Kind = TokKind.Int, Int = v, Text = line.Substring(start, i - start) };
        }
        bool isFloat = false;
        while (i < line.Length && (char.IsDigit(line[i]) || line[i] == '_')) i++;
        // "0..5" is a range, not the float "0." followed by ".5".
        if (i < line.Length && line[i] == '.' && !(i + 1 < line.Length && line[i + 1] == '.'))
        {
            isFloat = true; i++;
            while (i < line.Length && (char.IsDigit(line[i]) || line[i] == '_')) i++;
        }
        if (i < line.Length && (line[i] == 'e' || line[i] == 'E'))
        {
            int save = i;
            i++;
            if (i < line.Length && (line[i] == '+' || line[i] == '-')) i++;
            if (i < line.Length && char.IsDigit(line[i]))
            {
                isFloat = true;
                while (i < line.Length && (char.IsDigit(line[i]) || line[i] == '_')) i++;
            }
            else i = save;
        }
        if (i < line.Length && (line[i] == 'f' || line[i] == 'd') && isFloat) i++;
        string text = line.Substring(start, i - start).Replace("_", "");
        if (isFloat)
            return new Token { Kind = TokKind.Float, Float = double.Parse(text.TrimEnd('f', 'd'), System.Globalization.CultureInfo.InvariantCulture), Text = text };
        long value;
        {
            int radix = text.Length > 1 && text[0] == '0' && text.All(c => c >= '0' && c <= '7') ? 8 : 10;
            value = 0;
            foreach (char d in text) { int dv = d - '0'; value = value > (long.MaxValue - dv) / radix ? long.MaxValue : value * radix + dv; }
        }
        return new Token { Kind = TokKind.Int, Int = value, Text = text };
    }

    static Token ScanQuoted(string line, ref int i, int lineNo, string file, bool wide)
    {
        char quote = line[i];
        i++;
        var sb = new StringBuilder();
        while (i < line.Length && line[i] != quote)
        {
            if (line[i] == '\\' && i + 1 < line.Length) { sb.Append(line[i]); sb.Append(line[i + 1]); i += 2; continue; }
            sb.Append(line[i]); i++;
        }
        if (i < line.Length) i++;   // closing quote
        var bytes = DecodeString(sb.ToString(), lineNo, file);
        return new Token { Kind = TokKind.String, Str = bytes, Text = sb.ToString() };
    }

    static Token ScanChar(string line, ref int i, int lineNo, string file)
    {
        i++; // opening quote
        if (i + 1 < line.Length && line[i] == '\'' && line[i + 1] == '\'')
        {
            i += 2;
            return new Token { Kind = TokKind.Int, Int = 39, Text = "'\\''" };
        }
        var sb = new StringBuilder();
        while (i < line.Length && line[i] != '\'')
        {
            if (line[i] == '\\' && i + 1 < line.Length) { sb.Append(line[i]); sb.Append(line[i + 1]); i += 2; continue; }
            sb.Append(line[i]); i++;
        }
        if (i < line.Length) i++;
        var bytes = DecodeString(sb.ToString(), lineNo, file);
        long v = bytes.Length > 0 ? bytes[0] : 0;
        return new Token { Kind = TokKind.Int, Int = v, Text = "'" + sb + "'" };
    }
}
