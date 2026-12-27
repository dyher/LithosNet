using System.Text;
using NeolithSharp.Core;

namespace NeolithSharp.Driver.Efuns;

/// <summary>
/// FluffOS save format (save_variable / save_object .o files):
/// ints plain, floats %f, strings double-quoted with escapes
/// (newline as \r, carriage return as \\\r), arrays ({a,b,}),
/// mappings ([k:v,]).
/// </summary>
public static class LpcSerialize
{
    const int MaxDepth = 100;

    /// <summary>Rebuild a class instance for a variable declared
    /// "class X name": restored (/.../) values carry no class name, and
    /// legacy saves wrote classes as plain arrays.</summary>
    public static LpcValue CoerceForClass(string className, LpcValue val)
    {
        if (className == null) return val;
        if (val is LpcClass c && c.Name.Length == 0) return new LpcClass(className, c.Fields);
        if (val is LpcArray a) return new LpcClass(className, a.Items);
        return val;
    }

    public static string Serialize(LpcValue v)
    {
        var sb = new StringBuilder();
        Write(sb, v, 0);
        return sb.ToString();
    }

    static void Write(StringBuilder sb, LpcValue v, int depth)
    {
        if (depth > MaxDepth) throw new LpcRuntimeException("Nested data too deep to save.");
        switch (v)
        {
            case LpcInt n: sb.Append(n.Value); break;
            case LpcFloat f: sb.Append(f.Value.ToString("F6", System.Globalization.CultureInfo.InvariantCulture)); break;
            case LpcString s: WriteString(sb, s.Bytes); break;
            case LpcArray a:
                sb.Append("({");
                foreach (var item in a.Items) { Write(sb, item, depth + 1); sb.Append(','); }
                sb.Append("})");
                break;
            case LpcMapping m:
                sb.Append("([");
                foreach (var e in m.Entries()) { Write(sb, e.Key, depth + 1); sb.Append(':'); Write(sb, e.Value, depth + 1); sb.Append(','); }
                sb.Append("])");
                break;
            case LpcBuffer b: WriteString(sb, b.Bytes); break;
            case LpcClass c:
                // FluffOS class literal (/f1,f2,/) -- distinct from array
                // so restore can rebuild the class instance.
                sb.Append("(/");
                foreach (var field in c.Fields) { Write(sb, field, depth + 1); sb.Append(','); }
                sb.Append("/)");
                break;
            default: sb.Append('0'); break;
        }
    }

    static void WriteString(StringBuilder sb, byte[] bytes)
    {
        sb.Append('"');
        int runStart = 0;
        void Flush(int end)
        {
            if (end > runStart) sb.Append(Encoding.UTF8.GetString(bytes, runStart, end - runStart));
        }
        for (int i = 0; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            string esc = b switch
            {
                (byte)'"' => "\\\"",
                (byte)'\\' => "\\\\",
                (byte)'\n' => "\r",
                (byte)'\r' => "\\\r",
                _ => null,
            };
            if (esc == null) continue;
            Flush(i);
            sb.Append(esc);
            runStart = i + 1;
        }
        Flush(bytes.Length);
        sb.Append('"');
    }

    public static LpcValue Deserialize(string text, int maxArray = 10000, int maxMapping = 10000)
    {
        int pos = 0;
        var v = Parse(text, ref pos, 0, maxArray, maxMapping);
        if (pos != text.Length) throw new LpcRuntimeException("restore: trailing characters");
        return v;
    }

    static void SkipWs(string s, ref int pos)
    {
        while (pos < s.Length && (s[pos] == ' ' || s[pos] == '\t' || s[pos] == '\n' || s[pos] == '\r')) pos++;
    }

    static LpcValue Parse(string s, ref int pos, int depth, int maxArray = 10000, int maxMapping = 10000)
    {
        if (depth > MaxDepth) throw new LpcRuntimeException("Nested data too deep to restore.");
        SkipWs(s, ref pos);
        if (pos >= s.Length) return LpcValue.Zero;
        char c = s[pos];
        if (c == '"')
        {
            pos++;
            var bytes = new List<byte>();
            while (pos < s.Length && s[pos] != '"')
            {
                if (s[pos] == '\\' && pos + 1 < s.Length)
                {
                    char n = s[pos + 1];
                    if (n == 'r') { bytes.Add((byte)'\n'); pos += 2; }
                    else if (n == '\r') { bytes.Add((byte)'\r'); pos += 2; }
                    else if (n == 'n') { bytes.Add((byte)'\n'); pos += 2; }
                    else if (n == 't') { bytes.Add((byte)'\t'); pos += 2; }
                    else { bytes.AddRange(Encoding.UTF8.GetBytes(n.ToString())); pos += 2; }
                }
                else if (s[pos] == '\r') { bytes.Add((byte)'\n'); pos++; }
                else { bytes.AddRange(Encoding.UTF8.GetBytes(s[pos].ToString())); pos++; }
            }
            if (pos >= s.Length) throw new LpcRuntimeException("restore: unterminated string");
            pos++;
            return new LpcString(bytes.ToArray());
        }
        if (c == '(' && pos + 1 < s.Length && s[pos + 1] == '{')
        {
            pos += 2;
            var items = new List<LpcValue>();
            while (true)
            {
                SkipWs(s, ref pos);
                if (pos + 1 < s.Length && s[pos] == '}' && s[pos + 1] == ')') { pos += 2; break; }
                if (pos >= s.Length) throw new LpcRuntimeException("restore: truncated array");
                if (items.Count >= maxArray) throw new LpcRuntimeException("Illegal array size in restore");
                items.Add(pos < s.Length && s[pos] == ',' ? LpcValue.Zero : Parse(s, ref pos, depth + 1, maxArray, maxMapping));
                SkipWs(s, ref pos);
                if (pos < s.Length && s[pos] == ',') pos++;
            }
            return new LpcArray(items.ToArray());
        }
        if (c == '(' && pos + 1 < s.Length && s[pos + 1] == '[')
        {
            pos += 2;
            var m = new LpcMapping();
            while (true)
            {
                SkipWs(s, ref pos);
                if (pos + 1 < s.Length && s[pos] == ']' && s[pos + 1] == ')') { pos += 2; break; }
                if (pos >= s.Length) throw new LpcRuntimeException("restore: truncated mapping");
                if (m.Count >= maxMapping) throw new LpcRuntimeException("Illegal mapping size in restore");
                var key = Parse(s, ref pos, depth + 1, maxArray, maxMapping);
                SkipWs(s, ref pos);
                if (pos < s.Length && s[pos] == ':') pos++;
                SkipWs(s, ref pos);
                // FluffOS serializes an undefined mapping value as empty.
                var val = pos < s.Length && (s[pos] == ',' || s[pos] == ']')
                    ? LpcUndefined.Instance : Parse(s, ref pos, depth + 1, maxArray, maxMapping);
                m[key] = val;
                SkipWs(s, ref pos);
                if (pos < s.Length && s[pos] == ',') pos++;
            }
            return m;
        }
        if (c == '(')
        {
            // Class literal (/field,.../) or truncated input.
            if (pos + 1 < s.Length && s[pos + 1] == '/')
            {
                pos += 2;
                var fields = new List<LpcValue>();
                while (true)
                {
                    SkipWs(s, ref pos);
                    if (pos + 1 < s.Length && s[pos] == '/' && s[pos + 1] == ')') { pos += 2; break; }
                    if (pos >= s.Length) throw new LpcRuntimeException("restore: truncated class");
                    if (fields.Count >= 10000) throw new LpcRuntimeException("Illegal class size in restore");
                    fields.Add(Parse(s, ref pos, depth + 1, maxArray, maxMapping));
                    SkipWs(s, ref pos);
                    if (pos < s.Length && s[pos] == ',') pos++;
                }
                return new LpcClass("", fields.ToArray());
            }
            throw new LpcRuntimeException("restore: bad value");
        }
        int start = pos;
        if (c == '-' || c == '+') pos++;
        bool isFloat = false;
        while (pos < s.Length && (char.IsDigit(s[pos]) || s[pos] == '.' || s[pos] == 'e' || s[pos] == 'E' ||
               ((s[pos] == '-' || s[pos] == '+') && pos > start && (s[pos - 1] == 'e' || s[pos - 1] == 'E'))))
        {
            if (s[pos] == '.' || s[pos] == 'e' || s[pos] == 'E') isFloat = true;
            pos++;
        }
        string num = s.Substring(start, pos - start);
        if (num.Length == 0 || num == "-" || num == "+") throw new LpcRuntimeException("restore: bad value");
        if (isFloat && double.TryParse(num, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d))
            return new LpcFloat(d);
        return long.TryParse(num, out long l) ? new LpcInt(l) : LpcValue.Zero;
    }
}
