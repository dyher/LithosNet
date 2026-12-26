using System.Globalization;
using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>
/// Generic resource-import efuns (see MMORPG.md "資源匯入引擎"): native
/// parsers for the table / YAML / key-value / binary-grid formats that
/// existing game data ships in, so LPC can reuse those resources by
/// supplying only the field mapping / semantics. No game-specific schema
/// lives here: column names and types, comment prefixes, grid layout and
/// blocked values are all LPC options. All parsers run natively over the
/// whole input (no per-character LPC callbacks), so multi-MB databases
/// parse in well under a second. Text input is string or buffer, decoded
/// as UTF-8. Format errors throw with a 1-based line number where the
/// format is line-oriented. Unknown option keys are errors (CheckKeys),
/// same convention as the other mmorpg_* efuns.
/// </summary>
public static class ResourceEfuns
{
    public static void Register(EfunTable t)
    {
        t.Add("mmorpg_parse_table", (i, a) => ParseTable(a));
        t.Add("mmorpg_parse_yaml", (i, a) => ParseYaml(a));
        t.Add("mmorpg_parse_yaml_file", (i, a) => ParseYamlFile(i, a));
        t.Add("mmorpg_parse_kv", (i, a) => ParseKv(a));
        t.Add("mmorpg_parse_libconfig", (i, a) => ParseLibconfig(a));
        t.Add("mmorpg_parse_grid", (i, a) => ParseGridEfun(a));
    }

    static string TextOf(LpcValue[] a, string what)
    {
        if (a.Length < 1 || a.Length > 2)
            throw new LpcRuntimeException(what + ": expected (data[, options])");
        return Encoding.UTF8.GetString(MmorpgEfuns.BytesOf(a[0]));
    }

    static LpcRuntimeException Err(string what, int line, string msg) =>
        new(what + ": line " + line + ": " + msg);

    // ---------- scalar inference (shared by yaml / kv) ----------
    // null / ~ / empty -> 0 (LPC has no null); true/false (any case) -> 1/0;
    // 0x.. hex and plain decimal -> int, but a multi-digit integer with a
    // leading zero ("01", "007") stays a string so codes like rAthena's
    // Ai: 01 keep their written form; decimal/exponent forms -> float
    // (.inf/-.inf/.nan included); quoted strings unescape; anything else is
    // a plain string. yes/no/on/off are NOT booleans here (YAML 1.2 core).
    internal static LpcValue InferScalar(string s, string what, int line)
    {
        s = s.Trim();
        if (s.Length == 0 || s == "~" ||
            s.Equals("null", StringComparison.OrdinalIgnoreCase))
            return LpcValue.Zero;
        if (s.Equals("true", StringComparison.OrdinalIgnoreCase)) return new LpcInt(1);
        if (s.Equals("false", StringComparison.OrdinalIgnoreCase)) return LpcValue.Zero;
        if (s[0] == '"' || s[0] == '\'')
        {
            int pos = 0;
            string v = ParseQuoted(s, ref pos, what, line);
            if (s[pos..].Trim().Length != 0)
                throw Err(what, line, "trailing characters after quoted string");
            return new LpcString(v);
        }
        if (TryParseInt(s, out long iv)) return new LpcInt(iv);
        if (TryParseFloat(s, out double fv)) return new LpcFloat(fv);
        return new LpcString(s);
    }

    // Digit-group separators: "1_000" / "0xFF_FF" are ints (the
    // libconfig-shaped dbs write cast times that way). An underscore
    // only counts between two digits, so identifiers keep theirs.
    static string StripDigitSeparators(string s)
    {
        if (!s.Contains('_')) return s;
        for (int i = 0; i < s.Length; i++)
            if (s[i] == '_' && (i == 0 || i + 1 >= s.Length ||
                !Uri.IsHexDigit(s[i - 1]) || !Uri.IsHexDigit(s[i + 1])))
                return s;
        return s.Replace("_", "");
    }

    static bool TryParseInt(string s, out long v)
    {
        s = StripDigitSeparators(s);
        v = 0;
        int i = 0;
        bool neg = false;
        if (i < s.Length && (s[i] == '+' || s[i] == '-')) { neg = s[i] == '-'; i++; }
        if (i + 2 < s.Length && s[i] == '0' && (s[i + 1] == 'x' || s[i + 1] == 'X'))
        {
            string hex = s[(i + 2)..];
            if (hex.Length == 0 || hex.Any(c => !Uri.IsHexDigit(c))) return false;
            if (!long.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v))
                return false;
            if (neg) v = -v;
            return true;
        }
        string digits = s[i..];
        if (digits.Length == 0 || digits.Any(c => c < '0' || c > '9')) return false;
        if (digits.Length > 1 && digits[0] == '0') return false; // leading zero: keep string
        return long.TryParse(s, NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out v);
    }

    static bool TryParseFloat(string s, out double v)
    {
        s = StripDigitSeparators(s);
        v = 0;
        string low = s.ToLowerInvariant();
        if (low is ".inf" or "+.inf") { v = double.PositiveInfinity; return true; }
        if (low == "-.inf") { v = double.NegativeInfinity; return true; }
        if (low == ".nan") { v = double.NaN; return true; }
        // [+-] ( digits [. digits*] | . digits ) [eE [+-] digits]
        // A '.' or an exponent is required, so plain integers stay ints.
        int i = 0;
        if (i < s.Length && (s[i] == '+' || s[i] == '-')) i++;
        int intStart = i;
        while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
        int intDigits = i - intStart;
        if (intDigits > 1 && s[intStart] == '0') return false; // leading zero: keep string
        bool dot = false;
        int fracDigits = 0;
        if (i < s.Length && s[i] == '.')
        {
            dot = true;
            i++;
            int fs = i;
            while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
            fracDigits = i - fs;
        }
        if (intDigits == 0 && fracDigits == 0) return false;
        bool exp = false;
        if (i < s.Length && (s[i] == 'e' || s[i] == 'E'))
        {
            int j = i + 1;
            if (j < s.Length && (s[j] == '+' || s[j] == '-')) j++;
            int es = j;
            while (j < s.Length && char.IsAsciiDigit(s[j])) j++;
            if (j == es) return false;
            exp = true;
            i = j;
        }
        if (i != s.Length || (!dot && !exp)) return false;
        return double.TryParse(s, NumberStyles.Float,
            CultureInfo.InvariantCulture, out v);
    }

    // Parse a quoted string at s[pos]; advances pos past the closing quote.
    // Double quotes: \" \\ \/ \n \t \r \b \f \0 \xHH \uHHHH.
    // Single quotes: '' is an escaped quote, everything else literal.
    static string ParseQuoted(string s, ref int pos, string what, int line)
    {
        char quote = s[pos++];
        var sb = new StringBuilder();
        while (pos < s.Length)
        {
            char c = s[pos++];
            if (c == quote)
            {
                if (quote == '\'' && pos < s.Length && s[pos] == '\'')
                {
                    sb.Append('\'');
                    pos++;
                    continue;
                }
                return sb.ToString();
            }
            if (quote == '"' && c == '\\')
            {
                if (pos >= s.Length) break;
                char e = s[pos++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 't': sb.Append('\t'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case '0': sb.Append('\0'); break;
                    case 'x':
                    case 'u':
                        int n = e == 'x' ? 2 : 4;
                        if (pos + n > s.Length ||
                            !int.TryParse(s.AsSpan(pos, n), NumberStyles.HexNumber,
                                CultureInfo.InvariantCulture, out int code))
                            throw Err(what, line, "bad \\" + e + " escape in string");
                        sb.Append((char)code);
                        pos += n;
                        break;
                    default: sb.Append(e); break; // \" \\ \/ and any other char
                }
                continue;
            }
            sb.Append(c);
        }
        throw Err(what, line, "unterminated quoted string");
    }

    // Strip a trailing " #..." comment (a '#' at the start or preceded by
    // whitespace), respecting quoted strings.
    static string StripComment(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"' || c == '\'')
            {
                // Skip the quoted span; an unterminated quote is left for
                // the scalar parser to reject.
                int j = i + 1;
                while (j < s.Length && s[j] != c)
                {
                    if (c == '"' && s[j] == '\\') j++;
                    j++;
                }
                i = j;
                continue;
            }
            if (c == '#' && (i == 0 || s[i - 1] == ' ' || s[i - 1] == '\t'))
                return s[..i];
        }
        return s;
    }

    // ---------- table (CSV/TSV) ----------
    // mmorpg_parse_table(data[, options]) -> array of mappings (with
    // "header" or "columns") or array of arrays of strings (neither).
    // options:
    //   delimiter  single-character string, default "," ("\t" for TSV)
    //   header     nonzero: first record holds the column names
    //   columns    array of names, or of (["name":, "type":]) mappings with
    //              type "int"|"float"|"bool"|"string" (default "string");
    //              a mapping without "name" takes the header name, so
    //              header+columns combines names from the file with types
    //              from LPC. Column count must match every record.
    //   comment    line-prefix string (multi-char ok, e.g. "//" for legacy
    //              rAthena txt dbs, "#"); matching lines are skipped.
    //              Leading whitespace before the prefix is allowed.
    //   skip       skip this many physical lines before anything else
    //   trim       default 1: trim spaces/tabs around unquoted fields
    //   nested_delimiters  string of open/close pairs, e.g. "{}" or
    //              "{}[]": inside an unquoted field, the delimiter and
    //              newlines do not split while nesting depth > 0, so a
    //              legacy db script column like { bonus bStr,1; } stays
    //              one field (auriga/rAthena item_db.txt shape). Pairs
    //              nest (mismatched close throws); double-quoted spans
    //              inside the nesting do not affect depth (\" escapes);
    //              an unmatched close or unterminated nesting throws.
    //              The delimiters themselves stay in the field text.
    // Double-quoted fields may contain the delimiter, "" escapes a quote,
    // and quoted fields may span lines (embedded newlines are kept).
    // Blank lines are skipped. Every record must have the same field
    // count as the header/columns (or the first record); a mismatch, or a
    // failed type conversion, throws with the record's starting line.
    // Typed conversion: empty field -> 0 (int/bool) or 0.0 (float);
    // int accepts decimal and 0x hex; bool accepts true/false/yes/no/1/0
    // (any case); string is verbatim. Duplicate column names throw.
    internal static LpcValue ParseTable(LpcValue[] a)
    {
        const string what = "mmorpg_parse_table";
        string text = TextOf(a, what);
        var opts = MmorpgEfuns.OptMap(a, 1, what);
        MmorpgEfuns.CheckKeys(opts, what,
            "delimiter", "header", "columns", "comment", "skip", "trim",
            "nested_delimiters");
        string delimStr = MmorpgEfuns.GetStr(opts, "delimiter", ",", what);
        if (delimStr.Length != 1 || delimStr[0] is '"' or '\n' or '\r')
            throw new LpcRuntimeException(what + ": \"delimiter\" must be a single character");
        char delim = delimStr[0];
        bool header = MmorpgEfuns.GetInt(opts, "header", 0, what) != 0;
        string comment = MmorpgEfuns.GetStr(opts, "comment", null, what);
        if (comment != null && comment.Length == 0)
            throw new LpcRuntimeException(what + ": \"comment\" must not be empty");
        long skip = MmorpgEfuns.GetInt(opts, "skip", 0, what);
        if (skip < 0)
            throw new LpcRuntimeException(what + ": \"skip\" must be >= 0");
        bool trim = MmorpgEfuns.GetInt(opts, "trim", 1, what) != 0;
        string nested = MmorpgEfuns.GetStr(opts, "nested_delimiters", null, what);
        Dictionary<char, char> nestOpen = null;   // open -> close
        HashSet<char> nestClose = null;
        if (nested != null)
        {
            if (nested.Length == 0 || nested.Length % 2 != 0)
                throw new LpcRuntimeException(what +
                    ": \"nested_delimiters\" must be open/close pairs, e.g. \"{}\"");
            nestOpen = new Dictionary<char, char>();
            nestClose = new HashSet<char>();
            var used = new HashSet<char>();
            for (int k = 0; k < nested.Length; k += 2)
            {
                char open = nested[k], close = nested[k + 1];
                foreach (char c in new[] { open, close })
                    if (c == delim || c is '"' or '\n' or '\r' || !used.Add(c))
                        throw new LpcRuntimeException(what +
                            ": bad \"nested_delimiters\" character '" + c + "'");
                nestOpen[open] = close;
                nestClose.Add(close);
            }
        }

        // Column spec from options (names may be filled in by the header).
        List<string> colNames = null;
        List<string> colTypes = null;
        if (MmorpgEfuns.Has(opts, "columns"))
        {
            if (MmorpgEfuns.Get(opts, "columns") is not LpcArray cols || cols.Length == 0)
                throw new LpcRuntimeException(what + ": \"columns\" must be a non-empty array");
            colNames = new List<string>();
            colTypes = new List<string>();
            foreach (var c in cols.Items)
            {
                if (c is LpcString)
                {
                    colNames.Add(Values.ToText(c));
                    colTypes.Add("string");
                }
                else if (c is LpcMapping cm)
                {
                    MmorpgEfuns.CheckKeys(cm, what + " column", "name", "type");
                    colNames.Add(MmorpgEfuns.GetStr(cm, "name", null, what));
                    string type = MmorpgEfuns.GetStr(cm, "type", "string", what)
                        .ToLowerInvariant();
                    if (type is not ("int" or "float" or "bool" or "string"))
                        throw new LpcRuntimeException(what + ": unknown column type \"" + type + "\"");
                    colTypes.Add(type);
                }
                else
                    throw new LpcRuntimeException(what +
                        ": \"columns\" entries must be strings or mappings");
            }
        }

        var records = ScanRecords(text, delim, comment, (int)skip, trim, nestOpen, nestClose, what);

        int first = 0;
        if (header)
        {
            if (records.Count == 0)
                throw new LpcRuntimeException(what + ": header expected but input has no records");
            var head = records[0];
            first = 1;
            if (colNames == null)
            {
                colNames = head.Fields;
                colTypes = head.Fields.Select(_ => "string").ToList();
            }
            else
            {
                if (colNames.Count != head.Fields.Count)
                    throw Err(what, head.Line, "header has " + head.Fields.Count +
                        " fields but \"columns\" has " + colNames.Count);
                for (int k = 0; k < colNames.Count; k++)
                    colNames[k] ??= head.Fields[k];
            }
        }
        if (colNames != null)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string name in colNames)
            {
                if (string.IsNullOrEmpty(name))
                    throw new LpcRuntimeException(what +
                        ": column without a name (give \"name\" or use \"header\")");
                if (!seen.Add(name))
                    throw new LpcRuntimeException(what + ": duplicate column name \"" + name + "\"");
            }
        }

        int width = colNames?.Count ?? (records.Count > first ? records[first].Fields.Count : 0);
        var rows = new List<LpcValue>();
        for (int r = first; r < records.Count; r++)
        {
            var rec = records[r];
            if (rec.Fields.Count != width)
                throw Err(what, rec.Line, "expected " + width +
                    " fields, got " + rec.Fields.Count);
            if (colNames == null)
            {
                rows.Add(new LpcArray(rec.Fields
                    .Select(f => (LpcValue)new LpcString(f)).ToArray()));
            }
            else
            {
                var row = new LpcMapping();
                for (int k = 0; k < width; k++)
                    row[new LpcString(colNames[k])] =
                        ConvertField(rec.Fields[k], colTypes[k], colNames[k], rec.Line, what);
                rows.Add(row);
            }
        }
        return new LpcArray(rows.ToArray());
    }

    static LpcValue ConvertField(string f, string type, string name, int line, string what)
    {
        switch (type)
        {
            case "string":
                return new LpcString(f);
            case "int":
                if (f.Length == 0) return LpcValue.Zero;
                // Unlike yaml inference, "01" is a fine table int: the LPC
                // schema declared the type, so no information is ambiguous.
                if (TryParseTableInt(f, out long iv)) return new LpcInt(iv);
                break;
            case "float":
                if (f.Length == 0) return new LpcFloat(0);
                if (double.TryParse(f, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out double fv) &&
                    !double.IsNaN(fv) && !double.IsInfinity(fv))
                    return new LpcFloat(fv);
                break;
            case "bool":
                if (f.Length == 0) return LpcValue.Zero;
                string low = f.ToLowerInvariant();
                if (low is "true" or "yes" or "1") return new LpcInt(1);
                if (low is "false" or "no" or "0") return LpcValue.Zero;
                break;
        }
        throw Err(what, line, "column \"" + name + "\": cannot parse \"" + f +
            "\" as " + type);
    }

    static bool TryParseTableInt(string s, out long v)
    {
        v = 0;
        int i = s.Length > 0 && (s[0] == '+' || s[0] == '-') ? 1 : 0;
        if (i + 2 < s.Length && s[i] == '0' && (s[i + 1] == 'x' || s[i + 1] == 'X'))
        {
            string hex = s[(i + 2)..];
            if (hex.Length == 0 || hex.Any(c => !Uri.IsHexDigit(c))) return false;
            if (!long.TryParse(hex, NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out v)) return false;
            if (i == 1 && s[0] == '-') v = -v;
            return true;
        }
        return long.TryParse(s, NumberStyles.AllowLeadingSign,
            CultureInfo.InvariantCulture, out v);
    }

    sealed record TableRecord(int Line, List<string> Fields);

    // Character scanner: quoted fields may embed delimiters and newlines.
    static List<TableRecord> ScanRecords(string text, char delim, string comment,
        int skip, bool trim, Dictionary<char, char> nestOpen,
        HashSet<char> nestClose, string what)
    {
        var records = new List<TableRecord>();
        int pos = 0, line = 1;
        for (int s = 0; s < skip && pos < text.Length; s++)
        {
            int nl = text.IndexOf('\n', pos);
            if (nl < 0) { pos = text.Length; break; }
            pos = nl + 1;
            line++;
        }
        while (pos < text.Length)
        {
            // At a line start: skip blank and comment lines.
            int probe = pos;
            while (probe < text.Length && (text[probe] == ' ' || text[probe] == '\t')) probe++;
            bool blank = probe >= text.Length || text[probe] is '\n' or '\r';
            bool isComment = comment != null && probe + comment.Length <= text.Length &&
                string.CompareOrdinal(text, probe, comment, 0, comment.Length) == 0;
            if (blank || isComment)
            {
                int nl = text.IndexOf('\n', pos);
                if (nl < 0) break;
                pos = nl + 1;
                line++;
                continue;
            }

            int recLine = line;
            var fields = new List<string>();
            while (true)
            {
                fields.Add(ScanField(text, ref pos, ref line, delim, trim, nestOpen, nestClose, recLine, what));
                if (pos < text.Length && text[pos] == delim) { pos++; continue; }
                break;
            }
            // Consume the record terminator (\n or \r\n); EOF is fine.
            if (pos < text.Length && text[pos] == '\r') pos++;
            if (pos < text.Length && text[pos] == '\n') { pos++; line++; }
            else if (pos < text.Length)
                throw Err(what, recLine, "unexpected character '" + text[pos] + "'");
            records.Add(new TableRecord(recLine, fields));
        }
        return records;
    }

    static string ScanField(string text, ref int pos, ref int line, char delim,
        bool trim, Dictionary<char, char> nestOpen, HashSet<char> nestClose,
        int recLine, string what)
    {
        int start = pos;
        if (trim)
            while (pos < text.Length && (text[pos] == ' ' || text[pos] == '\t')) pos++;
        if (pos < text.Length && text[pos] == '"')
        {
            pos++;
            var sb = new StringBuilder();
            while (true)
            {
                if (pos >= text.Length)
                    throw Err(what, recLine, "unterminated quoted field");
                char c = text[pos++];
                if (c == '"')
                {
                    if (pos < text.Length && text[pos] == '"') { sb.Append('"'); pos++; }
                    else break;
                }
                else
                {
                    if (c == '\n') line++;
                    sb.Append(c);
                }
            }
            if (trim)
                while (pos < text.Length && (text[pos] == ' ' || text[pos] == '\t')) pos++;
            if (pos < text.Length && text[pos] != delim && text[pos] is not ('\n' or '\r'))
                throw Err(what, recLine, "unexpected character after quoted field");
            return sb.ToString();
        }
        pos = start;
        int end = pos;
        if (nestOpen == null)
        {
            while (end < text.Length && text[end] != delim &&
                   text[end] is not ('\n' or '\r'))
                end++;
        }
        else
        {
            // Unquoted field with nesting: delimiter/newline split only
            // at depth 0. A stack of expected closers enforces matched
            // pairs across kinds ("{[}]" throws). Double-quoted spans
            // inside the nesting are opaque (\" escapes a quote), so
            // { mes "}"; } keeps its depth; quotes at depth 0 stay
            // literal, preserving plain-CSV behaviour.
            var stack = new List<char>();
            bool inQuote = false;
            while (end < text.Length)
            {
                char c = text[end];
                if (inQuote)
                {
                    if (c == '\\' && end + 1 < text.Length) { end += 2; continue; }
                    if (c == '"') inQuote = false;
                    if (c == '\n') line++;
                    end++;
                    continue;
                }
                if (stack.Count == 0 && (c == delim || c is '\n' or '\r'))
                    break;
                if (c == '"' && stack.Count > 0) { inQuote = true; end++; continue; }
                if (nestOpen.TryGetValue(c, out char close))
                {
                    stack.Add(close);
                }
                else if (nestClose.Contains(c))
                {
                    if (stack.Count == 0 || stack[^1] != c)
                        throw Err(what, recLine,
                            "unmatched '" + c + "' in nested field");
                    stack.RemoveAt(stack.Count - 1);
                }
                if (c == '\n') line++;
                end++;
            }
            if (inQuote)
                throw Err(what, recLine, "unterminated quoted span in nested field");
            if (stack.Count > 0)
                throw Err(what, recLine, "unterminated nested field (missing '" +
                    stack[^1] + "')");
        }
        string field = text[pos..end];
        pos = end;
        return trim ? field.Trim(' ', '\t', '\r', '\n') : field;
    }

    // ---------- YAML subset ----------
    // mmorpg_parse_yaml(data[, options]) -> mapping/array/scalar.
    // Subset sized for config/database YAML (e.g. rAthena db files:
    // Header/Body/Footer, Body as a list of mappings, nested Drops/Modes):
    //   - indentation mappings and "- " lists; a list item may open a
    //     mapping ("- Item: X" with following keys aligned under Item),
    //     and a block sequence may sit at its parent key's indent
    //   - scalar inference as InferScalar (leading-zero codes stay
    //     strings, 0x hex, true/false, null/~ -> 0, quoted strings);
    //     mapping keys are inferred the same way
    //   - "#" comments (full-line, and trailing when preceded by space;
    //     never inside quotes)
    //   - block scalars | (literal) and > (folded) with +/- chomping,
    //     as used by rAthena Script: fields
    //   - flow collections [a, b] and {k: v}, nestable
    //   - a leading "---" / trailing "..." document marker
    // Not supported (clear errors): anchors/aliases/tags (&a, *a, !!str),
    // multi-document streams, tab indentation, plain scalars wrapped over
    // several lines. Duplicate keys: the later value wins.
    // options: max_depth (default 100) caps nesting.
    internal static LpcValue ParseYaml(LpcValue[] a)
    {
        const string what = "mmorpg_parse_yaml";
        string text = TextOf(a, what);
        var opts = MmorpgEfuns.OptMap(a, 1, what);
        MmorpgEfuns.CheckKeys(opts, what, "max_depth");
        long maxDepth = MmorpgEfuns.GetInt(opts, "max_depth", 100, what);
        if (maxDepth <= 0)
            throw new LpcRuntimeException(what + ": \"max_depth\" must be positive");
        var parser = new YamlParser(text, (int)Math.Min(maxDepth, 10000), what);
        return parser.ParseDocument();
    }

    sealed class YamlLine
    {
        public int No;        // 1-based physical line number
        public int Indent;    // count of leading spaces
        public string Raw;    // whole line, no terminator
        string _content;
        // Cached: Peek() re-reads lines several times, and a database
        // file has 100k+ of them.
        public string Content => _content ??= Raw[Indent..];
        public void InvalidateContent() => _content = null;
        public bool BlankOrComment =>
            Content.Trim().Length == 0 || Content.StartsWith("#");
    }

    sealed class YamlParser
    {
        readonly List<YamlLine> _lines = new();
        readonly int _maxDepth;
        readonly string _what;
        int _pos;

        public YamlParser(string text, int maxDepth, string what)
        {
            _maxDepth = maxDepth;
            _what = what;
            string[] raw = text.Split('\n');
            for (int i = 0; i < raw.Length; i++)
            {
                string r = raw[i].EndsWith("\r") ? raw[i][..^1] : raw[i];
                int indent = 0;
                while (indent < r.Length && r[indent] == ' ') indent++;
                _lines.Add(new YamlLine { No = i + 1, Indent = indent, Raw = r });
            }
            // A trailing newline yields a phantom empty last line; it is
            // blank, so the logical-line scan skips it naturally.
        }

        LpcRuntimeException Err(int line, string msg) => ResourceEfuns.Err(_what, line, msg);

        // Next non-blank, non-comment line without consuming it (null at EOF).
        YamlLine Peek()
        {
            int p = _pos;
            while (p < _lines.Count && _lines[p].BlankOrComment) p++;
            if (p >= _lines.Count) return null;
            var line = _lines[p];
            string c = line.Content;
            if (c.StartsWith("\t") || (line.Indent < line.Raw.Length && line.Raw[line.Indent] == '\t'))
                throw Err(line.No, "tab indentation is not supported");
            return line;
        }

        void Consume(YamlLine line)
        {
            while (_pos < _lines.Count && _lines[_pos] != line) _pos++;
            _pos++;
        }

        public LpcValue ParseDocument()
        {
            var first = Peek();
            if (first == null) return LpcValue.Zero;
            if (first.Indent == 0 && StripComment(first.Content).Trim() == "---")
            {
                Consume(first);
                first = Peek();
                if (first == null) return LpcValue.Zero;
            }
            var value = ParseNode(first.Indent, 0);
            var rest = Peek();
            if (rest != null)
            {
                if (rest.Indent == 0 && StripComment(rest.Content).Trim() == "...")
                {
                    Consume(rest);
                    rest = Peek();
                    if (rest == null) return value;
                    throw Err(rest.No, "multiple documents are not supported");
                }
                throw Err(rest.No, "unexpected indentation or content");
            }
            return value;
        }

        // Parse the node whose first line sits at >= minIndent.
        LpcValue ParseNode(int minIndent, int depth)
        {
            if (depth > _maxDepth)
                throw Err(Peek()?.No ?? 1, "nesting deeper than max_depth " + _maxDepth);
            var line = Peek();
            if (line == null || line.Indent < minIndent) return LpcValue.Zero;
            string content = line.Content;
            if (IsListItem(content)) return ParseList(line.Indent, depth);
            if (TrySplitKey(content, line.No, out _, out _))
                return ParseMapping(line.Indent, depth);
            // Lone scalar document / nested scalar value.
            Consume(line);
            var v = ParseInline(StripComment(content).Trim(), line.No, depth);
            var next = Peek();
            if (next != null && next.Indent > line.Indent)
                throw Err(next.No, "unexpected indentation (multi-line plain scalars are not supported)");
            return v;
        }

        static bool IsListItem(string content) =>
            content == "-" || content.StartsWith("- ");

        LpcValue ParseList(int indent, int depth)
        {
            var items = new List<LpcValue>();
            while (true)
            {
                var line = Peek();
                if (line == null || line.Indent != indent || !IsListItem(line.Content))
                    break;
                string content = line.Content;
                int afterDash = 1;
                while (afterDash < content.Length && content[afterDash] == ' ') afterDash++;
                string rest = afterDash < content.Length ? content[afterDash..] : "";
                if (rest.Length == 0 || rest.StartsWith("#"))
                {
                    Consume(line);
                    var next = Peek();
                    items.Add(next != null && next.Indent > indent
                        ? ParseNode(indent + 1, depth + 1)
                        : LpcValue.Zero);
                }
                else
                {
                    // Rewrite "- rest" as a virtual line at the column of
                    // rest, then parse a node there: this handles
                    // "- Item: X" (mapping), "- - x" (nested list) and
                    // plain scalars uniformly. Sibling keys of that
                    // mapping align at the same column in real files.
                    int col = indent + afterDash;
                    line.Indent = col;
                    line.Raw = new string(' ', col) + rest;
                    line.InvalidateContent();
                    items.Add(ParseNode(col, depth + 1));
                }
            }
            return new LpcArray(items.ToArray());
        }

        LpcValue ParseMapping(int indent, int depth)
        {
            var map = new LpcMapping();
            while (true)
            {
                var line = Peek();
                if (line == null || line.Indent != indent) break;
                if (!TrySplitKey(line.Content, line.No, out string keyText, out string rest))
                    break;
                Consume(line);
                var key = InferScalar(keyText, _what, line.No);
                map[key] = ParseValueAfterKey(rest, indent, line.No, depth);
            }
            return map;
        }

        // rest is what followed "key:" on the same line ("" when nothing).
        LpcValue ParseValueAfterKey(string rest, int keyIndent, int lineNo, int depth)
        {
            string value = StripComment(rest).Trim();
            if (value.Length == 0)
            {
                var next = Peek();
                if (next == null) return LpcValue.Zero;
                if (next.Indent > keyIndent)
                    return ParseNode(keyIndent + 1, depth + 1);
                // Block sequences may sit at the parent key's own indent.
                if (next.Indent == keyIndent && IsListItem(next.Content))
                    return ParseList(keyIndent, depth + 1);
                return LpcValue.Zero;
            }
            if (value[0] is '|' or '>')
                return new LpcString(ParseBlockScalar(value, keyIndent, lineNo));
            return ParseInline(value, lineNo, depth + 1);
        }

        // Block scalar: header like "|", "|-", ">+", "|2". Content lines
        // are raw (comments and blanks are data); the block indent comes
        // from the first non-blank line, or the explicit digit relative
        // to the key indent.
        string ParseBlockScalar(string header, int keyIndent, int lineNo)
        {
            bool folded = header[0] == '>';
            char chomp = '\0';
            int explicitIndent = -1;
            foreach (char c in header[1..])
            {
                if (c is '+' or '-') chomp = c;
                else if (c is >= '1' and <= '9') explicitIndent = keyIndent + (c - '0');
                else throw Err(lineNo, "bad block scalar header \"" + header + "\"");
            }
            var collected = new List<(int No, string Text)>();
            int blockIndent = explicitIndent;
            while (_pos < _lines.Count)
            {
                var line = _lines[_pos];
                bool blank = line.Raw.Trim().Length == 0;
                if (!blank)
                {
                    if (blockIndent < 0)
                    {
                        if (line.Indent <= keyIndent) break;
                        blockIndent = line.Indent;
                    }
                    if (line.Indent < blockIndent) break;
                }
                collected.Add((line.No, blank ? "" :
                    line.Raw[Math.Min(blockIndent, line.Raw.Length)..]));
                _pos++;
            }
            // Trailing blank lines belong to chomping, not the body scan:
            // they were collected above only while scanning; count them.
            int trailingBlanks = 0;
            while (collected.Count > 0 && collected[^1].Text.Length == 0)
            {
                collected.RemoveAt(collected.Count - 1);
                trailingBlanks++;
            }
            if (collected.Count == 0)
                return chomp == '+' ? new string('\n', trailingBlanks) : "";
            string body;
            if (!folded)
            {
                body = string.Join("\n", collected.Select(c => c.Text));
            }
            else
            {
                var sb = new StringBuilder();
                for (int i = 0; i < collected.Count; i++)
                {
                    string t = collected[i].Text;
                    if (i > 0)
                    {
                        // Fold single newlines to spaces; blank lines and
                        // more-indented lines keep their newlines.
                        bool prevBlank = collected[i - 1].Text.Length == 0;
                        bool moreIndented = t.StartsWith(" ") ||
                            collected[i - 1].Text.StartsWith(" ");
                        // The newline before a blank line is kept, the
                        // one after it folds away: one blank line in the
                        // source is one newline in the value.
                        sb.Append(prevBlank ? "" :
                            t.Length == 0 || moreIndented ? "\n" : " ");
                    }
                    sb.Append(t);
                }
                body = sb.ToString();
            }
            return chomp switch
            {
                '-' => body,
                '+' => body + "\n" + new string('\n', trailingBlanks),
                _ => body + "\n", // clip
            };
        }

        // Split "key: rest" / "key:"; false when the line is not a mapping
        // entry. Quoted keys and flow keys are supported; a plain key ends
        // at ": " or a trailing ':'. Plain scalars containing ": " are
        // therefore mappings, exactly as in YAML.
        bool TrySplitKey(string content, int lineNo, out string key, out string rest)
        {
            key = null;
            rest = null;
            string s = content;
            if (s.Length == 0) return false;
            if (s[0] is '"' or '\'')
            {
                int pos = 0;
                try { key = ParseQuoted(s, ref pos, _what, lineNo); }
                catch (LpcRuntimeException) { return false; }
                int p = pos;
                while (p < s.Length && s[p] == ' ') p++;
                if (p >= s.Length || s[p] != ':') return false;
                if (p + 1 < s.Length && s[p + 1] != ' ') return false;
                key = "\"" + key.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
                rest = p + 1 < s.Length ? s[(p + 2)..] : "";
                return true;
            }
            if (s[0] is '[' or '{') return false; // flow node, not a plain key
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '#' && i > 0 && s[i - 1] == ' ') return false; // comment first
                if (c != ':') continue;
                if (i + 1 == s.Length)
                {
                    key = s[..i].Trim();
                    rest = "";
                    return key.Length > 0;
                }
                if (s[i + 1] == ' ')
                {
                    key = s[..i].Trim();
                    rest = s[(i + 2)..];
                    return key.Length > 0;
                }
                // ':' not followed by space is part of a plain scalar
                // (e.g. a URL); keep scanning for a real key colon.
            }
            return false;
        }

        // Inline value: flow collection or scalar. Anchors, aliases and
        // tags are rejected explicitly instead of being silently misread.
        LpcValue ParseInline(string s, int lineNo, int depth)
        {
            if (depth > _maxDepth)
                throw Err(lineNo, "nesting deeper than max_depth " + _maxDepth);
            if (s.Length == 0) return LpcValue.Zero;
            if (s[0] is '&' or '*' or '!')
                throw Err(lineNo, "anchors, aliases and tags are not supported");
            if (s[0] is '[' or '{')
            {
                int pos = 0;
                var v = ParseFlow(s, ref pos, lineNo, depth);
                if (s[pos..].Trim().Length != 0)
                    throw Err(lineNo, "trailing characters after flow collection");
                return v;
            }
            return InferScalar(s, _what, lineNo);
        }

        LpcValue ParseFlow(string s, ref int pos, int lineNo, int depth)
        {
            if (depth > _maxDepth)
                throw Err(lineNo, "nesting deeper than max_depth " + _maxDepth);
            SkipFlowSpace(s, ref pos);
            if (pos >= s.Length) throw Err(lineNo, "unexpected end of flow collection");
            char c = s[pos];
            if (c == '[')
            {
                pos++;
                var items = new List<LpcValue>();
                SkipFlowSpace(s, ref pos);
                if (pos < s.Length && s[pos] == ']') { pos++; return LpcArray.Empty; }
                while (true)
                {
                    items.Add(ParseFlow(s, ref pos, lineNo, depth + 1));
                    SkipFlowSpace(s, ref pos);
                    if (pos >= s.Length) throw Err(lineNo, "unterminated flow sequence");
                    if (s[pos] == ',') { pos++; continue; }
                    if (s[pos] == ']') { pos++; break; }
                    throw Err(lineNo, "expected ',' or ']' in flow sequence");
                }
                return new LpcArray(items.ToArray());
            }
            if (c == '{')
            {
                pos++;
                var map = new LpcMapping();
                SkipFlowSpace(s, ref pos);
                if (pos < s.Length && s[pos] == '}') { pos++; return map; }
                while (true)
                {
                    var k = ParseFlow(s, ref pos, lineNo, depth + 1);
                    SkipFlowSpace(s, ref pos);
                    LpcValue v = LpcValue.Zero;
                    if (pos < s.Length && s[pos] == ':')
                    {
                        pos++;
                        v = ParseFlow(s, ref pos, lineNo, depth + 1);
                    }
                    map[k] = v;
                    SkipFlowSpace(s, ref pos);
                    if (pos >= s.Length) throw Err(lineNo, "unterminated flow mapping");
                    if (s[pos] == ',') { pos++; continue; }
                    if (s[pos] == '}') { pos++; break; }
                    throw Err(lineNo, "expected ',' or '}' in flow mapping");
                }
                return map;
            }
            if (c is '"' or '\'')
                return new LpcString(ParseQuoted(s, ref pos, _what, lineNo));
            // Plain flow scalar: runs to the next , ] } or ": " key colon.
            int start = pos;
            while (pos < s.Length)
            {
                char ch = s[pos];
                if (ch is ',' or ']' or '}') break;
                if (ch == ':' && (pos + 1 >= s.Length || s[pos + 1] is ' ' or ',' or ']' or '}'))
                    break;
                pos++;
            }
            string scalar = s[start..pos].Trim();
            if (scalar.Length == 0)
                throw Err(lineNo, "empty value in flow collection");
            if (scalar[0] is '&' or '*' or '!')
                throw Err(lineNo, "anchors, aliases and tags are not supported");
            return InferScalar(scalar, _what, lineNo);
        }

        static void SkipFlowSpace(string s, ref int pos)
        {
            while (pos < s.Length && s[pos] == ' ') pos++;
        }
    }

    // ---------- YAML file with recursive imports ----------
    // mmorpg_parse_yaml_file(path[, options]) -> merged document
    // (or (["doc":, "files": ({...}), "skipped": ({...})]) with "report").
    //
    // Many game databases are split across files that reference each
    // other (rAthena: db/item_db.yml imports db/re/item_db.yml, which
    // imports item_db_usable/equip/etc.yml). This efun parses a mudlib
    // file and recursively follows its import list, merging each
    // imported document in. Every game-specific choice is an LPC
    // option; the driver knows no schema:
    //   imports          default 1: follow the import list (0 = parse
    //                    just this file, like mmorpg_parse_yaml)
    //   import_keys      key path to the import list, default
    //                    ({"Footer", "Imports"}); if that path is absent
    //                    the last key alone is tried at the top level
    //   path_key         key holding the path in each import entry,
    //                    default "Path" (a plain string entry is also
    //                    accepted as the path itself)
    //   mode_key         key holding an optional mode tag, default
    //                    "Mode"
    //   modes            array of accepted mode values (strings); an
    //                    entry whose mode is present but not listed is
    //                    skipped (rAthena: ({"Renewal"}) keeps Renewal
    //                    and untagged entries, drops Prerenewal).
    //                    Absent option = accept every mode.
    //   base             "root" (default): relative import paths
    //                    resolve against "root"; "file": against the
    //                    importing file's directory. Paths starting
    //                    with "/" are always mudlib-absolute.
    //   root             mudlib directory that "root"-relative paths
    //                    resolve under, default "/" (mount a copied
    //                    resource tree at e.g. "/rathena" and pass
    //                    root "/rathena"; its internal "db/re/..."
    //                    paths then resolve inside the mount)
    //   merge            "append" (default): mappings merge deeply,
    //                    arrays concatenate (own rows first, then
    //                    imports in listed order, so a later import
    //                    overrides an earlier one when LPC indexes by
    //                    id), scalars from the import win.
    //                    "override": like append but arrays replace.
    //                    "keep": own scalars/arrays win, imports only
    //                    fill in missing keys.
    //   max_import_depth default 16; deeper chains throw
    //   dedupe           default 1: a file already loaded through
    //                    another branch is skipped, not merged twice
    //   missing          "error" (default) or "skip": what to do when
    //                    an imported file does not exist (rAthena's
    //                    optional db/import/*.yml needs "skip")
    //   report           nonzero: return doc plus "files" (loaded
    //                    mudlib paths, load order) and "skipped"
    //                    (paths skipped by mode/dedupe/missing)
    //   max_depth        YAML nesting cap, as mmorpg_parse_yaml
    // Import cycles throw naming the chain. Paths are sandboxed to the
    // mudlib directory (canonicalised, ".." may not escape) and each
    // file passes the master's valid_read apply, like read_file. The
    // merged document keeps the (concatenated) import list itself;
    // LPC ignores it or reads "files" from the report.
    static LpcValue ParseYamlFile(Interpreter interp, LpcValue[] a)
    {
        const string what = "mmorpg_parse_yaml_file";
        if (a.Length < 1 || a.Length > 2)
            throw new LpcRuntimeException(what + ": expected (path[, options])");
        var opts = MmorpgEfuns.OptMap(a, 1, what);
        MmorpgEfuns.CheckKeys(opts, what,
            "imports", "import_keys", "path_key", "mode_key", "modes",
            "base", "root", "merge", "max_import_depth", "dedupe",
            "missing", "report", "max_depth");
        var cfg = new ImportConfig
        {
            Follow = MmorpgEfuns.GetInt(opts, "imports", 1, what) != 0,
            PathKey = MmorpgEfuns.GetStr(opts, "path_key", "Path", what),
            ModeKey = MmorpgEfuns.GetStr(opts, "mode_key", "Mode", what),
            Base = MmorpgEfuns.GetStr(opts, "base", "root", what).ToLowerInvariant(),
            Root = MmorpgEfuns.GetStr(opts, "root", "/", what),
            Merge = MmorpgEfuns.GetStr(opts, "merge", "append", what).ToLowerInvariant(),
            MaxImportDepth = MmorpgEfuns.GetInt(opts, "max_import_depth", 16, what),
            Dedupe = MmorpgEfuns.GetInt(opts, "dedupe", 1, what) != 0,
            Missing = MmorpgEfuns.GetStr(opts, "missing", "error", what).ToLowerInvariant(),
            MaxDepth = (int)Math.Min(
                MmorpgEfuns.GetInt(opts, "max_depth", 100, what), 10000),
        };
        if (cfg.Base is not ("root" or "file"))
            throw new LpcRuntimeException(what + ": \"base\" must be \"root\" or \"file\"");
        if (cfg.Merge is not ("append" or "override" or "keep"))
            throw new LpcRuntimeException(what +
                ": \"merge\" must be \"append\", \"override\" or \"keep\"");
        if (cfg.Missing is not ("error" or "skip"))
            throw new LpcRuntimeException(what + ": \"missing\" must be \"error\" or \"skip\"");
        if (cfg.MaxImportDepth < 0 || cfg.MaxDepth <= 0)
            throw new LpcRuntimeException(what + ": depth limits must be positive");
        if (MmorpgEfuns.Has(opts, "import_keys"))
        {
            if (MmorpgEfuns.Get(opts, "import_keys") is not LpcArray keys ||
                keys.Length == 0 ||
                keys.Items.Any(k => k is not LpcString))
                throw new LpcRuntimeException(what +
                    ": \"import_keys\" must be a non-empty array of strings");
            cfg.ImportKeys = keys.Items.Select(k => Values.ToText(k)).ToArray();
        }
        if (MmorpgEfuns.Has(opts, "modes"))
        {
            if (MmorpgEfuns.Get(opts, "modes") is not LpcArray modes)
                throw new LpcRuntimeException(what + ": \"modes\" must be an array");
            cfg.Modes = new HashSet<string>(
                modes.Items.Select(m => Values.ToText(m)), StringComparer.Ordinal);
        }
        string rootCanon = Util.CanonicalPathKeepExt(
            cfg.Root.StartsWith("/") ? cfg.Root : "/" + cfg.Root);
        if (rootCanon == null)
            throw new LpcRuntimeException(what + ": \"root\" escapes the mudlib");
        cfg.Root = rootCanon == "/" ? "" : rootCanon;

        string start = CanonMudPath(Values.ToText(a[0]), what);
        var state = new ImportState();
        var doc = LoadYamlImport(interp, start, 0, cfg, state, what);
        if (MmorpgEfuns.GetInt(opts, "report", 0, what) == 0) return doc;
        var report = new LpcMapping();
        report[new LpcString("doc")] = doc;
        report[new LpcString("files")] = new LpcArray(
            state.Files.Select(f => (LpcValue)new LpcString(f)).ToArray());
        report[new LpcString("skipped")] = new LpcArray(
            state.Skipped.Select(f => (LpcValue)new LpcString(f)).ToArray());
        return report;
    }

    sealed class ImportConfig
    {
        public bool Follow, Dedupe;
        public string PathKey, ModeKey, Base, Root, Merge, Missing;
        public string[] ImportKeys = { "Footer", "Imports" };
        public HashSet<string> Modes; // null = accept all
        public long MaxImportDepth;
        public int MaxDepth;
    }

    sealed class ImportState
    {
        public readonly List<string> Files = new();
        public readonly List<string> Skipped = new();
        public readonly HashSet<string> Loaded = new(StringComparer.Ordinal);
        public readonly List<string> Stack = new();
    }

    static string CanonMudPath(string path, string what)
    {
        string canon = Util.CanonicalPathKeepExt(
            path.StartsWith("/") ? path : "/" + path);
        if (canon == null || canon == "/")
            throw new LpcRuntimeException(what + ": bad path \"" + path + "\"");
        return canon;
    }

    // Same valid_read gate as read_file (FileEfuns.ValidPath).
    static bool ValidRead(Interpreter interp, string mudPath, string func)
    {
        var master = interp.Objects.MasterObject;
        if (master == null || !interp.HasFunction(master, "valid_read")) return true;
        try
        {
            var r = interp.CallFunction(master, "valid_read",
                new LpcString(mudPath),
                interp.CurrentObject?.Value ?? LpcValue.Zero,
                new LpcString(func));
            return r != null && r is not LpcPromise && r.IsTrue;
        }
        catch { return false; }
    }

    static LpcValue LoadYamlImport(Interpreter interp, string mudPath, int depth,
        ImportConfig cfg, ImportState state, string what)
    {
        if (depth > cfg.MaxImportDepth)
            throw new LpcRuntimeException(what + ": import chain deeper than " +
                "max_import_depth " + cfg.MaxImportDepth + " at " + mudPath);
        if (state.Stack.Contains(mudPath))
            throw new LpcRuntimeException(what + ": import cycle: " +
                string.Join(" -> ", state.Stack) + " -> " + mudPath);
        if (!ValidRead(interp, mudPath, what))
            throw new LpcRuntimeException(what + ": valid_read denied " + mudPath);
        string full = Path.Combine(interp.Config.MudlibDirectory,
            mudPath.TrimStart('/'));
        if (!File.Exists(full))
            throw new LpcRuntimeException(what + ": no such file " + mudPath);
        string text = Encoding.UTF8.GetString(File.ReadAllBytes(full));
        var doc = new YamlParser(text, cfg.MaxDepth, what).ParseDocument();
        state.Files.Add(mudPath);
        state.Loaded.Add(mudPath);
        if (!cfg.Follow || doc is not LpcMapping map) return doc;

        var entries = FindImports(map, cfg);
        if (entries == null) return doc;
        state.Stack.Add(mudPath);
        try
        {
            foreach (var entry in entries.Items)
            {
                string relPath, mode = null;
                if (entry is LpcString)
                {
                    relPath = Values.ToText(entry);
                }
                else if (entry is LpcMapping em)
                {
                    var pv = em[new LpcString(cfg.PathKey)];
                    if (pv is not LpcString)
                        throw new LpcRuntimeException(what + ": import entry in " +
                            mudPath + " has no string \"" + cfg.PathKey + "\"");
                    relPath = Values.ToText(pv);
                    var mv = em[new LpcString(cfg.ModeKey)];
                    if (mv is not LpcUndefined) mode = Values.ToText(mv);
                }
                else
                    throw new LpcRuntimeException(what + ": import entry in " +
                        mudPath + " must be a string or mapping");
                string resolved = ResolveImport(relPath, mudPath, cfg, what);
                if (mode != null && cfg.Modes != null && !cfg.Modes.Contains(mode))
                {
                    state.Skipped.Add(resolved);
                    continue;
                }
                if (cfg.Dedupe && state.Loaded.Contains(resolved) &&
                    !state.Stack.Contains(resolved))
                {
                    state.Skipped.Add(resolved);
                    continue;
                }
                string childFull = Path.Combine(interp.Config.MudlibDirectory,
                    resolved.TrimStart('/'));
                if (!File.Exists(childFull))
                {
                    if (cfg.Missing == "skip")
                    {
                        state.Skipped.Add(resolved);
                        continue;
                    }
                    throw new LpcRuntimeException(what + ": " + mudPath +
                        " imports missing file " + resolved);
                }
                var child = LoadYamlImport(interp, resolved, depth + 1,
                    cfg, state, what);
                doc = MergeDocs(doc, child, cfg.Merge);
            }
        }
        finally { state.Stack.RemoveAt(state.Stack.Count - 1); }
        return doc;
    }

    static LpcArray FindImports(LpcMapping doc, ImportConfig cfg)
    {
        LpcValue cur = doc;
        foreach (string key in cfg.ImportKeys)
        {
            if (cur is not LpcMapping m) { cur = null; break; }
            cur = m[new LpcString(key)];
            if (cur is LpcUndefined) { cur = null; break; }
        }
        if (cur is LpcArray arr) return arr;
        if (cfg.ImportKeys.Length > 1)
        {
            var top = doc[new LpcString(cfg.ImportKeys[^1])];
            if (top is LpcArray topArr) return topArr;
        }
        return null;
    }

    static string ResolveImport(string relPath, string importer,
        ImportConfig cfg, string what)
    {
        if (relPath.StartsWith("/")) return CanonMudPath(relPath, what);
        string joined = cfg.Base == "file"
            ? Util.DirName(importer) + relPath
            : cfg.Root + "/" + relPath;
        return CanonMudPath(joined, what);
    }

    // Merge imported into own per strategy; inputs are fresh parses, so
    // leaf values may be shared, but containers on the merge path are
    // rebuilt rather than mutated.
    static LpcValue MergeDocs(LpcValue own, LpcValue imported, string merge)
    {
        if (own is LpcMapping om && imported is LpcMapping im)
        {
            var outMap = new LpcMapping();
            foreach (var e in om.Entries()) outMap[e.Key] = e.Value;
            foreach (var e in im.Entries())
            {
                var existing = outMap[e.Key];
                outMap[e.Key] = existing is LpcUndefined
                    ? e.Value
                    : MergeDocs(existing, e.Value, merge);
            }
            return outMap;
        }
        if (own is LpcArray oa && imported is LpcArray ia && merge == "append")
            return new LpcArray(oa.Items.Concat(ia.Items).ToArray());
        return merge == "keep" ? own : imported;
    }

    // ---------- key-value / INI ----------

    // ---------- libconfig-style config (Hercules .conf shape) ----------
    // mmorpg_parse_libconfig(data[, options]) -> mapping.
    // Generic parser for the libconfig-shaped configuration files
    // other game servers ship (groups { k: v }, lists ( ... ),
    // arrays [ ... ], key: value / key = value, // /* */ #
    // comments, quoted strings with concatenation, ints/floats/
    // booleans/bare identifiers). No schema lives here: key names
    // and semantics are the caller's LPC configuration.
    // options:
    //   include    "@include" handling: "marker" (default) keeps
    //              each @include "path" as an "@include" key whose
    //              value is the path (repeated includes collect
    //              into an array) for the caller to resolve;
    //              "skip" drops them.
    //   duplicates "last" (default): the later value wins.
    //              "collect": a repeated key collects its values
    //              into an array in written order (some dbs write
    //              e.g. a drop map with the same item twice at two
    //              rates; "last" would silently lose one).
    // Angle-quoted strings (<" ... ">, possibly multi-line) read
    // as raw plain strings up to the closing "> -- the
    // script-text shape those dbs use, bare quotes included.
    // Errors throw with a 1-based line number.
    static LpcValue ParseLibconfig(LpcValue[] a)
    {
        const string what = "mmorpg_parse_libconfig";
        string text = TextOf(a, what);
        var opts = MmorpgEfuns.OptMap(a, 1, what);
        MmorpgEfuns.CheckKeys(opts, what, "include", "duplicates");
        string include = MmorpgEfuns.GetStr(opts, "include", "marker", what);
        if (include is not ("marker" or "skip"))
            throw new LpcRuntimeException(
                what + ": \"include\" must be \"marker\" or \"skip\"");
        string duplicates = MmorpgEfuns.GetStr(opts, "duplicates",
            "last", what);
        if (duplicates is not ("last" or "collect"))
            throw new LpcRuntimeException(what +
                ": \"duplicates\" must be \"last\" or \"collect\"");
        var parser = new LibconfigParser(text, what, include == "marker",
            duplicates == "collect");
        return parser.ParseTop();
    }

    sealed class LibconfigParser
    {
        readonly string s;
        readonly string what;
        readonly bool keepInclude;
        readonly bool collectDuplicates;
        int pos;
        int line = 1;

        public LibconfigParser(string text, string what, bool keepInclude,
            bool collectDuplicates)
        {
            s = text.TrimStart('\uFEFF');   // tolerate a BOM
            this.what = what;
            this.keepInclude = keepInclude;
            this.collectDuplicates = collectDuplicates;
        }

        LpcRuntimeException Error(string msg) => Err(what, line, msg);
        bool Eof => pos >= s.Length;
        char Peek => Eof ? '\0' : s[pos];

        void SkipSpaceAndComments()
        {
            while (!Eof)
            {
                char c = s[pos];
                if (c == '\n') { line++; pos++; continue; }
                if (char.IsWhiteSpace(c)) { pos++; continue; }
                if (c == '#')
                {
                    while (!Eof && s[pos] != '\n') pos++;
                    continue;
                }
                if (c == '/' && pos + 1 < s.Length && s[pos + 1] == '/')
                {
                    while (!Eof && s[pos] != '\n') pos++;
                    continue;
                }
                if (c == '/' && pos + 1 < s.Length && s[pos + 1] == '*')
                {
                    pos += 2;
                    bool closed = false;
                    while (!Eof)
                    {
                        if (s[pos] == '\n') line++;
                        if (s[pos] == '*' && pos + 1 < s.Length &&
                            s[pos + 1] == '/')
                        {
                            pos += 2;
                            closed = true;
                            break;
                        }
                        pos++;
                    }
                    if (!closed) throw Error("unterminated /* comment");
                    continue;
                }
                break;
            }
        }

        void Expect(char c)
        {
            SkipSpaceAndComments();
            if (Peek != c) throw Error("expected '" + c + "'");
            pos++;
        }

        bool Eat(char c)
        {
            SkipSpaceAndComments();
            if (Peek != c) return false;
            pos++;
            return true;
        }

        string ParseName()
        {
            SkipSpaceAndComments();
            int start = pos;
            while (!Eof && (char.IsLetterOrDigit(s[pos]) ||
                            s[pos] is '_' or '-' or '.' or '*'))
                pos++;
            if (pos == start) throw Error("expected a name");
            return s[start..pos];
        }

        public LpcMapping ParseTop()
        {
            var root = new LpcMapping();
            ParseSettings(root, top: true);
            SkipSpaceAndComments();
            if (!Eof) throw Error("trailing characters");
            return root;
        }

        // settings until '}' (group) or EOF (top level)
        void ParseSettings(LpcMapping map, bool top)
        {
            var collected = new HashSet<string>();
            while (true)
            {
                SkipSpaceAndComments();
                if (Eof)
                {
                    if (top) return;
                    throw Error("unterminated group");
                }
                if (Peek == '}')
                {
                    if (top) throw Error("unexpected '}'");
                    pos++;
                    return;
                }
                if (Peek == ';' || Peek == ',') { pos++; continue; }
                if (Peek == '@')
                {
                    pos++;
                    string directive = ParseName();
                    if (directive != "include")
                        throw Error("unknown directive @" + directive);
                    SkipSpaceAndComments();
                    if (Peek != '"')
                        throw Error("@include wants a quoted path");
                    string path = ParseString();
                    Eat(';');
                    if (keepInclude)
                    {
                        var key = new LpcString("@include");
                        if (map[key] is LpcArray arr)
                            map[key] = new LpcArray(
                                arr.Items.Concat(new LpcValue[]
                                    { new LpcString(path) }).ToArray());
                        else if (map[key] is LpcUndefined)
                            map[key] = new LpcString(path);
                        else
                            map[key] = new LpcArray(new LpcValue[]
                                { map[key], new LpcString(path) });
                    }
                    continue;
                }
                // a key is a bare name (digit-leading names like
                // 1HSwords included) or a quoted string
                string name = Peek == '"' ? ParseString() : ParseName();
                SkipSpaceAndComments();
                if (Peek != ':' && Peek != '=')
                    throw Error("expected ':' or '=' after \"" +
                                name + "\"");
                pos++;
                var value = ParseValue();
                var mkey = new LpcString(name);
                if (collectDuplicates && !(map[mkey] is LpcUndefined))
                {
                    if (collected.Contains(name) &&
                        map[mkey] is LpcArray prev)
                        map[mkey] = new LpcArray(prev.Items
                            .Concat(new[] { value }).ToArray());
                    else
                    {
                        map[mkey] = new LpcArray(
                            new[] { map[mkey], value });
                        collected.Add(name);
                    }
                }
                else
                    map[mkey] = value;
                Eat(';');
            }
        }

        LpcValue ParseValue()
        {
            SkipSpaceAndComments();
            char c = Peek;
            if (c == '{')
            {
                pos++;
                var map = new LpcMapping();
                ParseSettings(map, top: false);
                return map;
            }
            if (c == '(' || c == '[')
            {
                char close = c == '(' ? ')' : ']';
                pos++;
                var items = new List<LpcValue>();
                while (true)
                {
                    SkipSpaceAndComments();
                    if (Eat(close)) break;
                    if (Eof) throw Error("unterminated list");
                    items.Add(ParseValue());
                    SkipSpaceAndComments();
                    Eat(',');
                    Eat(';');
                }
                return new LpcArray(items.ToArray());
            }
            if (c == '"') return new LpcString(ParseString());
            if (c == '<')
            {
                // Angle-quoted string <" ... ">: raw script text.
                // The content is verbatim up to the closing ">
                // (bare quotes inside are literal -- the script
                // carries its own string literals), so this is a
                // raw scan, not a quoted-string parse. A \">
                // does not terminate.
                int save = pos;
                pos++;
                SkipSpaceAndComments();
                if (Peek == '"')
                {
                    pos++;
                    int startText = pos;
                    while (!Eof)
                    {
                        if (s[pos] == '\n') line++;
                        if (s[pos] == '"' &&
                            (pos == startText || s[pos - 1] != '\\'))
                        {
                            int q = pos + 1;
                            while (q < s.Length &&
                                   (s[q] == ' ' || s[q] == '\t'))
                                q++;
                            if (q < s.Length && s[q] == '>')
                            {
                                string text = s[startText..pos];
                                pos = q + 1;
                                return new LpcString(text);
                            }
                        }
                        pos++;
                    }
                    throw Error("unterminated <\" ... \"> string");
                }
                pos = save;
            }
            // scalar token: number / boolean / bare identifier,
            // terminated by whitespace, a structural character, or
            // an attached // or /* comment
            int start = pos;
            while (!Eof && !char.IsWhiteSpace(s[pos]) &&
                   s[pos] is not (';' or ',' or '}' or ')' or ']') &&
                   !(s[pos] == '/' && pos + 1 < s.Length &&
                     pos > start && (s[pos + 1] == '/' ||
                                     s[pos + 1] == '*')))
                pos++;
            if (pos == start) throw Error("expected a value");
            return InferScalar(s[start..pos], what, line);
        }

        string ParseString()
        {
            // quoted string; adjacent quoted parts concatenate
            var sb = new StringBuilder();
            while (true)
            {
                SkipSpaceAndComments();
                if (Peek != '"') break;
                int p = pos;
                sb.Append(ParseQuoted(s, ref p, what, line));
                line += s[pos..p].Count(ch => ch == '\n');
                pos = p;
            }
            return sb.ToString();
        }
    }

    // mmorpg_parse_kv(data[, options]) -> mapping.
    // options:
    //   separator  default "=" (":" also common); first occurrence splits,
    //              so values may contain the separator again
    //   comment    line-prefix string; default: both "#" and ";" lines
    //              are comments. Pass "" to disable comments.
    //   sections   default 1: "[name]" starts a nested mapping; keys
    //              before the first section stay at the top level, and a
    //              repeated section merges into the existing mapping.
    //              With sections 0 a "[name]" line is an error.
    //   trim       default 1: trim whitespace around keys and values
    // Values use the same scalar inference as YAML (quoted strings,
    // ints incl. 0x, floats, true/false, null/~ -> 0, leading-zero
    // codes stay strings). Duplicate keys: the later value wins.
    // A non-blank, non-comment line without the separator throws with
    // its line number.
    static LpcValue ParseKv(LpcValue[] a)
    {
        const string what = "mmorpg_parse_kv";
        string text = TextOf(a, what);
        var opts = MmorpgEfuns.OptMap(a, 1, what);
        MmorpgEfuns.CheckKeys(opts, what, "separator", "comment", "sections", "trim");
        string separator = MmorpgEfuns.GetStr(opts, "separator", "=", what);
        if (separator.Length == 0)
            throw new LpcRuntimeException(what + ": \"separator\" must not be empty");
        string comment = MmorpgEfuns.GetStr(opts, "comment", null, what);
        bool sections = MmorpgEfuns.GetInt(opts, "sections", 1, what) != 0;
        bool trim = MmorpgEfuns.GetInt(opts, "trim", 1, what) != 0;

        var root = new LpcMapping();
        var current = root;
        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            int lineNo = i + 1;
            string raw = lines[i].EndsWith("\r") ? lines[i][..^1] : lines[i];
            string line = raw.Trim();
            if (line.Length == 0) continue;
            bool isComment = comment != null
                ? comment.Length > 0 && line.StartsWith(comment)
                : line.StartsWith("#") || line.StartsWith(";");
            if (isComment) continue;
            if (line.StartsWith("[") && line.EndsWith("]"))
            {
                if (!sections)
                    throw Err(what, lineNo, "section header but \"sections\" is 0");
                string name = line[1..^1].Trim();
                if (name.Length == 0)
                    throw Err(what, lineNo, "empty section name");
                var key = new LpcString(name);
                if (root[key] is LpcMapping existing)
                    current = existing;
                else if (root[key] is LpcUndefined)
                {
                    current = new LpcMapping();
                    root[key] = current;
                }
                else
                    throw Err(what, lineNo,
                        "section \"" + name + "\" conflicts with an earlier key");
                continue;
            }
            int at = raw.IndexOf(separator, StringComparison.Ordinal);
            if (at < 0)
                throw Err(what, lineNo, "no \"" + separator + "\" separator");
            string k = raw[..at];
            string v = raw[(at + separator.Length)..];
            if (trim) { k = k.Trim(); v = v.Trim(); }
            if (k.Length == 0)
                throw Err(what, lineNo, "empty key");
            current[new LpcString(k)] = InferScalar(v, what, lineNo);
        }
        return root;
    }

    // ---------- binary grid ----------
    // mmorpg_parse_grid(data[, options]) ->
    //   (["width":, "height":, "blocked": count, "cells": buffer])
    // Generic binary cell map: dimensions read from configurable header
    // offsets, then width*height fixed-size cells, row-major. LPC
    // describes the layout, so formats like GAT (magic + u32le width +
    // u32le height + 20-byte cells whose first byte is the type) need
    // only options, no driver code:
    //   (["header_bytes": 14, "width_offset": 6, "height_offset": 10,
    //     "cell_bytes": 20, "blocked_values": ({ 1, 5 })])
    // options:
    //   header_bytes   offset where cell data starts (default: just past
    //                  the dimension fields)
    //   width_offset   default 0;  height_offset default 4
    //   dim_type       "u16le"|"u32le"|"u16be"|"u32be", default "u32le"
    //   cell_bytes     bytes per cell, default 1
    //   type_offset    offset of the type byte inside a cell, default 0
    //   blocked_values array of type bytes that block, default ({ 1 })
    //   flip_y         nonzero: the file's first row is the bottom row
    // "cells" holds the type bytes in map coordinates (row-major,
    // index y*width+x, after any flip), so LPC can inspect or re-derive
    // semantics the driver does not know. The data length must match
    // header_bytes + width*height*cell_bytes exactly (slice any footer
    // off in LPC first); zero/oversized dimensions throw.
    // mmorpg_map_load(..., (["format": "grid", ...])) takes the same
    // options and builds a map from the blocked set.
    static LpcValue ParseGridEfun(LpcValue[] a)
    {
        const string what = "mmorpg_parse_grid";
        if (a.Length < 1 || a.Length > 2)
            throw new LpcRuntimeException(what + ": expected (data[, options])");
        var opts = MmorpgEfuns.OptMap(a, 1, what);
        MmorpgEfuns.CheckKeys(opts, what, GridOptionKeys);
        var g = ParseGrid(MmorpgEfuns.BytesOf(a[0]), opts, what);
        var info = new LpcMapping();
        info[new LpcString("width")] = new LpcInt(g.Width);
        info[new LpcString("height")] = new LpcInt(g.Height);
        info[new LpcString("blocked")] = new LpcInt(g.Blocked.Count);
        info[new LpcString("cells")] = new LpcBuffer(g.Cells);
        return info;
    }

    internal static readonly string[] GridOptionKeys =
    {
        "header_bytes", "width_offset", "height_offset", "dim_type",
        "cell_bytes", "type_offset", "blocked_values", "flip_y",
    };

    internal sealed record GridData(int Width, int Height,
        HashSet<long> Blocked, byte[] Cells);

    internal static GridData ParseGrid(byte[] data, LpcMapping opts, string what)
    {
        string dimType = MmorpgEfuns.GetStr(opts, "dim_type", "u32le", what)
            .ToLowerInvariant();
        int dimBytes = dimType switch
        {
            "u16le" or "u16be" => 2,
            "u32le" or "u32be" => 4,
            _ => throw new LpcRuntimeException(what + ": unknown \"dim_type\" \"" +
                dimType + "\" (want u16le/u32le/u16be/u32be)"),
        };
        bool bigEndian = dimType.EndsWith("be");
        long widthOffset = MmorpgEfuns.GetInt(opts, "width_offset", 0, what);
        long heightOffset = MmorpgEfuns.GetInt(opts, "height_offset", 4, what);
        long headerBytes = MmorpgEfuns.GetInt(opts, "header_bytes",
            Math.Max(widthOffset, heightOffset) + dimBytes, what);
        long cellBytes = MmorpgEfuns.GetInt(opts, "cell_bytes", 1, what);
        long typeOffset = MmorpgEfuns.GetInt(opts, "type_offset", 0, what);
        bool flipY = MmorpgEfuns.GetInt(opts, "flip_y", 0, what) != 0;
        if (widthOffset < 0 || heightOffset < 0 || headerBytes < 0)
            throw new LpcRuntimeException(what + ": offsets must be >= 0");
        if (cellBytes <= 0)
            throw new LpcRuntimeException(what + ": \"cell_bytes\" must be positive");
        if (typeOffset < 0 || typeOffset >= cellBytes)
            throw new LpcRuntimeException(what +
                ": \"type_offset\" must be inside the cell (0 <= type_offset < cell_bytes)");

        var blockedValues = new HashSet<int> { 1 };
        if (MmorpgEfuns.Has(opts, "blocked_values"))
        {
            if (MmorpgEfuns.Get(opts, "blocked_values") is not LpcArray arr)
                throw new LpcRuntimeException(what + ": \"blocked_values\" must be an array");
            blockedValues = new HashSet<int>();
            foreach (var v in arr.Items)
            {
                long n;
                try { n = Values.ToLong(v); }
                catch (LpcRuntimeException)
                {
                    throw new LpcRuntimeException(what +
                        ": \"blocked_values\" must hold ints 0..255");
                }
                if (n < 0 || n > 255)
                    throw new LpcRuntimeException(what +
                        ": \"blocked_values\" must hold ints 0..255");
                blockedValues.Add((int)n);
            }
        }

        long ReadDim(long offset, string name)
        {
            if (offset + dimBytes > data.Length)
                throw new LpcRuntimeException(what + ": data too short for \"" +
                    name + "\" at offset " + offset);
            long v = 0;
            for (int k = 0; k < dimBytes; k++)
                v |= (long)data[offset + k] << (8 * (bigEndian ? dimBytes - 1 - k : k));
            return v;
        }
        long w = ReadDim(widthOffset, "width_offset");
        long h = ReadDim(heightOffset, "height_offset");
        if (w <= 0 || h <= 0)
            throw new LpcRuntimeException(what + ": grid has zero dimension (" +
                w + "x" + h + ")");
        long cells = w * h;
        long need = headerBytes + cells * cellBytes;
        if (need != data.Length)
            throw new LpcRuntimeException(what + ": size mismatch for " + w + "x" + h +
                " grid (want " + need + " bytes, got " + data.Length + ")");

        var typeBytes = new byte[cells];
        var blocked = new HashSet<long>();
        for (long fileY = 0; fileY < h; fileY++)
        {
            long y = flipY ? h - 1 - fileY : fileY;
            for (long x = 0; x < w; x++)
            {
                long src = headerBytes + (fileY * w + x) * cellBytes + typeOffset;
                byte type = data[src];
                typeBytes[y * w + x] = type;
                if (blockedValues.Contains(type))
                    blocked.Add((y << 32) | (uint)x);
            }
        }
        return new GridData((int)w, (int)h, blocked, typeBytes);
    }
}
