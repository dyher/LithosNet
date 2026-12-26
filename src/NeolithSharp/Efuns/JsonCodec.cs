using System.Text;
using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>JSON encode/decode for to_json/from_json (FluffOS PACKAGE_JSON).</summary>
public static class JsonCodec
{
    public static string ToJson(LpcValue v)
    {
        var sb = new StringBuilder();
        Write(sb, v);
        return sb.ToString();
    }

    static void Write(StringBuilder sb, LpcValue v)
    {
        switch (v)
        {
            case LpcInt n: sb.Append(n.Value); break;
            case LpcFloat f: sb.Append(f.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)); break;
            case LpcString s: WriteString(sb, s.ToString()); break;
            case LpcArray a:
                sb.Append('[');
                for (int i = 0; i < a.Length; i++) { if (i > 0) sb.Append(','); Write(sb, a.Items[i]); }
                sb.Append(']');
                break;
            case LpcMapping m:
                sb.Append('{');
                bool first = true;
                foreach (var e in m.Entries())
                {
                    if (!first) sb.Append(',');
                    first = false;
                    WriteString(sb, Values.ToText(e.Key));
                    sb.Append(':');
                    Write(sb, e.Value);
                }
                sb.Append('}');
                break;
            case LpcObject o: WriteString(sb, o.FileName); break;
            case LpcBuffer b: WriteString(sb, Encoding.UTF8.GetString(b.Bytes)); break;
            default: sb.Append("null"); break;
        }
    }

    static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    public static LpcValue FromJson(string text, Interpreter i)
    {
        int pos = 0;
        try
        {
            var value = ParseValue(text, ref pos);
            return value;
        }
        catch (Exception e) { throw new LpcRuntimeException("from_json: " + e.Message); }
    }

    static LpcValue ParseValue(string s, ref int pos)
    {
        SkipWs(s, ref pos);
        if (pos >= s.Length) throw new FormatException("unexpected end");
        char c = s[pos];
        if (c == '{')
        {
            pos++;
            var m = new LpcMapping();
            SkipWs(s, ref pos);
            if (pos < s.Length && s[pos] == '}') { pos++; return m; }
            while (true)
            {
                SkipWs(s, ref pos);
                var key = ParseValue(s, ref pos);
                SkipWs(s, ref pos);
                if (pos >= s.Length || s[pos] != ':') throw new FormatException("expected ':'");
                pos++;
                var val = ParseValue(s, ref pos);
                m[Values.ToText(key) is var ks && key is LpcString ? key : new LpcString(Values.ToText(key))] = val;
                SkipWs(s, ref pos);
                if (pos < s.Length && s[pos] == ',') { pos++; continue; }
                if (pos < s.Length && s[pos] == '}') { pos++; return m; }
                throw new FormatException("expected ',' or '}'");
            }
        }
        if (c == '[')
        {
            pos++;
            var items = new List<LpcValue>();
            SkipWs(s, ref pos);
            if (pos < s.Length && s[pos] == ']') { pos++; return new LpcArray(items.ToArray()); }
            while (true)
            {
                items.Add(ParseValue(s, ref pos));
                SkipWs(s, ref pos);
                if (pos < s.Length && s[pos] == ',') { pos++; continue; }
                if (pos < s.Length && s[pos] == ']') { pos++; return new LpcArray(items.ToArray()); }
                throw new FormatException("expected ',' or ']'");
            }
        }
        if (c == '"')
        {
            pos++;
            var sb = new StringBuilder();
            while (pos < s.Length && s[pos] != '"')
            {
                if (s[pos] == '\\' && pos + 1 < s.Length)
                {
                    pos++;
                    char e = s[pos++];
                    sb.Append(e switch { 'n' => '\n', 't' => '\t', 'r' => '\r', 'b' => '\b', 'f' => '\f', 'u' => ParseUnicode(s, ref pos), _ => e });
                }
                else sb.Append(s[pos++]);
            }
            pos++;
            return new LpcString(sb.ToString());
        }
        if (c == 't' && s.AsSpan(pos).StartsWith("true")) { pos += 4; return new LpcInt(1); }
        if (c == 'f' && s.AsSpan(pos).StartsWith("false")) { pos += 5; return LpcValue.Zero; }
        if (c == 'n' && s.AsSpan(pos).StartsWith("null")) { pos += 4; return LpcValue.Zero; }
        int start = pos;
        if (pos < s.Length && (s[pos] == '-' || s[pos] == '+')) pos++;
        bool isFloat = false;
        while (pos < s.Length && (char.IsDigit(s[pos]) || s[pos] == '.' || s[pos] == 'e' || s[pos] == 'E' || s[pos] == '-' || s[pos] == '+'))
        {
            if (s[pos] == '.' || s[pos] == 'e' || s[pos] == 'E') isFloat = true;
            pos++;
        }
        string num = s.Substring(start, pos - start);
        if (num.Length == 0) throw new FormatException("invalid value");
        return isFloat ? new LpcFloat(double.Parse(num, System.Globalization.CultureInfo.InvariantCulture)) : new LpcInt(long.Parse(num));
    }

    static char ParseUnicode(string s, ref int pos)
    {
        string hex = s.Substring(pos, Math.Min(4, s.Length - pos));
        pos += hex.Length;
        return (char)Convert.ToInt32(hex, 16);
    }

    static void SkipWs(string s, ref int pos)
    {
        while (pos < s.Length && char.IsWhiteSpace(s[pos])) pos++;
    }
}
