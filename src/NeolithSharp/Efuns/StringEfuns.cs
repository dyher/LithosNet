using System.Globalization;
using System.Text;
using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>String efuns: manipulation, search, explode/implode, sprintf, sscanf.</summary>
public static class StringEfuns
{
    public static void Register(EfunTable t)
    {
        t.Add("strlen", (i, a) => Str(a, 0) is var s ? new LpcInt(LetterLen(s)) : LpcValue.Zero);
        t.Add("sizeof", (i, a) => Sizeof(a[0]));
        t.Add("lower_case", (i, a) => Mutate(Str(a, 0), b => (byte)char.ToLowerInvariant((char)b)));
        t.Add("upper_case", (i, a) => Mutate(Str(a, 0), b => (byte)char.ToUpperInvariant((char)b)));
        t.Add("capitalize", (i, a) =>
        {
            var s = Str(a, 0).Bytes.ToArray();
            if (s.Length > 0) s[0] = (byte)char.ToUpperInvariant((char)s[0]);
            return new LpcString(s);
        });
        t.Add("explode", (i, a) => Explode(Str(a, 0), Str(a, 1), reversible: i.Config.ReversibleExplodeString, sane: i.Config.SaneExplodeString));
        t.Add("explode_reversible", (i, a) => Explode(Str(a, 0), Str(a, 1), reversible: true));
        t.Add("implode", (i, a) => Implode(i, a));
        t.Add("replace_string", (i, a) => ReplaceString(Str(a, 0), Str(a, 1), Str(a, 2), a.Length > 3 ? Values.ToLong(a[3]) : 0, a.Length > 4 ? Values.ToLong(a[4]) : -1));
        t.Add("strsrch", (i, a) => new LpcInt(StrSrch(Str(a, 0), a[1], a.Length > 2 && Values.ToLong(a[2]) != 0)));
        t.Add("repeat_string", (i, a) => Repeat(Str(a, 0), Values.ToLong(a[1]), i.Config.MaxStringLength));
        t.Add("trim", (i, a) =>
        {
            var str = Str(a, 0).ToString();
            var set = a.Length > 1 ? Str(a, 1).ToString() : " \t\n\r";
            int lo = 0, hi = str.Length;
            while (lo < hi && set.Contains(str[lo])) lo++;
            while (hi > lo && set.Contains(str[hi - 1])) hi--;
            return new LpcString(str.Substring(lo, hi - lo));
        });
        t.Add("ltrim", (i, a) => TrimSet(a, true, false));
        t.Add("rtrim", (i, a) => TrimSet(a, false, true));
        t.Add("sprintf", (i, a) => Sprintf(a, i));
        t.Add("printf", (i, a) =>
        {
            string text = Sprintf(a, i).ToString();
            i.Write(text);
            return LpcValue.Zero;
        });
        t.Add("strcmp", (i, a) => new LpcInt(Math.Sign(Str(a, 0).ByteCompare(Str(a, 1)))));
        t.Add("stringp", (i, a) => Bool(a[0] is LpcString));
        t.Add("crypt", (i, a) => Crypt(Str(a, 0), a.Length > 1 ? Str(a, 1) : null));
        t.Add("oldcrypt", (i, a) => new LpcString(OldCrypt.Crypt(Str(a, 0).Bytes, a.Length > 1 ? Str(a, 1).Bytes : null)));
        t.Add("set_bit", (i, a) => { long b = Values.ToLong(a[1]); if (b < 0 || b > 12000) throw new LpcRuntimeException("Bad bit index"); return SetBit(Str(a, 0), (int)b, true); });
        t.Add("clear_bit", (i, a) =>
        {
            long bit = Values.ToLong(a[1]);
            if (bit > 12000) throw new LpcRuntimeException("clear_bit() bit requested : " + bit + " > maximum bits: 12000\n");
            if (bit < 0) throw new LpcRuntimeException("Bad argument 2 (negative) to clear_bit().\n");
            var s = Str(a, 0);
            // FluffOS: clearing a bit past the end returns the string
            // unmodified (unlike set_bit, it never extends it).
            if (bit / 6 >= s.Length) return s;
            byte ch = s.Bytes[bit / 6];
            if (ch > 0x3f + ' ' || ch < ' ')
                throw new LpcRuntimeException("Illegal bit pattern in clear_bit character " + (bit / 6) + "\n");
            return SetBit(s, (int)bit, false);
        });
        t.Add("test_bit", (i, a) =>
        {
            long bit = Values.ToLong(a[1]);
            if (bit < 0 || bit > int.MaxValue) return Bool(false);
            return Bool(TestBit(Str(a, 0), (int)bit));
        });
        t.Add("next_bit", (i, a) => { var bs = Str(a, 0); long fromL = a.Length > 1 ? Values.ToLong(a[1]) : -1; if (fromL >= int.MaxValue) return new LpcInt(-1); int from = (int)fromL; for (int b = from + 1; b < bs.Bytes.Length * 8; b++) if (TestBit(bs, b)) return new LpcInt(b); return new LpcInt(-1); });
        t.Add("hash", (i, a) => a.Length > 1 && a[1] is LpcString
            ? new LpcString(CryptoHash(Values.ToText(a[0]), Str(a, 1).Bytes))
            : new LpcInt(HashStr(Str(a, 0), a.Length > 1 ? (int)Values.ToLong(a[1]) : 0)));
        t.Add("char_to_utf8", (i, a) => CharToUtf8(a));
        t.Add("utf8_to_char", (i, a) => Utf8ToChar(a));
        t.Add("to_int", (i, a) => new LpcInt(Values.ConvertToInt(a[0])));
        t.Add("to_float", (i, a) => new LpcFloat(Values.ConvertToFloat(a[0])));
        t.Add("intp", (i, a) => Bool(a[0] is LpcInt || a[0] is LpcUndefined || (a[0] is LpcObject io && io.Destructed)));
        t.Add("floatp", (i, a) => Bool(a[0] is LpcFloat));
        t.Add("string_decode", (i, a) =>
        {
            string charset = NormalizeCharset(a.Length > 1 ? Values.ToText(a[1]) : "utf-8");
            var bytes = a[0] is LpcBuffer buf ? buf.Bytes : a[0] is LpcArray arr ? arr.Items.Select(v => (byte)Values.ToLong(v)).ToArray() : Str(a, 0).Bytes;
            int blen = bytes.Length;
            while (blen > 1 && bytes[blen - 1] == 0) blen--;
            if (blen != bytes.Length) bytes = bytes.Take(blen).ToArray();
            if (CharsetTables.IsTableCharset(charset)) return new LpcString(CharsetTables.Decode(bytes, charset));
            Encoding enc;
            try { enc = charset == "iso-8859-1" ? Encoding.Latin1 : charset == "us-ascii" ? Encoding.ASCII : Encoding.GetEncoding(charset); }
            catch { throw new LpcRuntimeException("string_decode: unknown charset " + charset); }
            return new LpcString(enc.GetString(bytes));
        });
        t.Add("string_encode", (i, a) =>
        {
            string charset = NormalizeCharset(a.Length > 1 ? Values.ToText(a[1]) : "utf-8");
            string text = a[0] is LpcBuffer buf ? Encoding.UTF8.GetString(buf.Bytes) : Str(a, 0).ToString();
            if (CharsetTables.IsTableCharset(charset)) return new LpcBuffer(CharsetTables.Encode(text, charset));
            Encoding enc;
            try { enc = charset == "iso-8859-1" ? Encoding.Latin1 : charset == "us-ascii" ? Encoding.ASCII : Encoding.GetEncoding(charset); }
            catch { throw new LpcRuntimeException("string_encode: unknown charset " + charset); }
            return new LpcBuffer(enc.GetBytes(text));
        });
        t.Add("string_difference", (i, a) => StringDifference(Str(a, 0), Str(a, 1)));
        t.Add("strwidth", (i, a) => new LpcInt(Graphemes.DisplayWidth(Str(a, 0).Bytes)));
        t.Add("sprintf_old", (i, a) => Sprintf(a, i));
        t.Add("terminal_colour", TerminalColour);
        t.Add("base_name", (i, a) => BaseName(a.Length > 0 ? a[0] : i.CurrentObject?.Value));
        t.Add("function_owner", (i, a) => a[0] is LpcFunction f ? f.Owner : LpcValue.Zero);
        t.Add("assemble_class", (i, a) => new LpcClass("", (a[0] as LpcArray)?.Items.ToArray() ?? Array.Empty<LpcValue>()));
        t.Add("fetch_class_member", (i, a) =>
        {
            if (a[0] is not LpcClass c) throw new LpcRuntimeException("fetch_class_member: not a class");
            long idx = Values.ToLong(a[1]);
            if (idx < 0 || idx >= c.Fields.Length) throw new LpcRuntimeException("Class index out of bounds");
            return c.Fields[idx];
        });
        t.Add("store_class_member", (i, a) =>
        {
            if (a[0] is not LpcClass c) throw new LpcRuntimeException("store_class_member: not a class");
            long idx = Values.ToLong(a[1]);
            if (idx < 0 || idx >= c.Fields.Length) throw new LpcRuntimeException("store_class_member: index out of bounds");
            c.Fields[idx] = a[2];
            return a[0];
        });
        t.Add("function_exists", (i, a) => FunctionExists(i, a));
        t.Add("functions", (i, a) => Functions(i, a));
    }

    static LpcValue FunctionExists(Interpreter i, LpcValue[] a)
    {
        string name = Values.ToText(a[0]);
        var obj = a.Length > 1 ? i.Objects.ObjectFromValue(a[1]) : i.CurrentObject;
        if (obj == null) return LpcValue.Zero;
        var fn = i.Objects.FindFunction(obj, name);
        if (fn == null) return LpcValue.Zero;
        bool inclPrivate = a.Length > 2 && Values.ToLong(a[2]) != 0;
        if (!inclPrivate && (fn.IsPrivate || fn.IsProtected || fn.IsStatic)) return LpcValue.Zero;
        string owner = string.IsNullOrEmpty(fn.ProgramOwner) ? obj.ObjectName.Split('#')[0] : fn.ProgramOwner;
        if (owner.EndsWith(".lpc")) owner = owner[..^4];
        else if (owner.EndsWith(".c")) owner = owner[..^2];
        return new LpcString(owner);
    }

    static LpcValue Functions(Interpreter i, LpcValue[] a)
    {
        var obj = i.Objects.ObjectFromValue(a[0]);
        if (obj == null) return LpcArray.Empty;
        long flag = a.Length > 1 ? Values.ToLong(a[1]) : 0;
        var fns = obj.Program.Functions.Where(f => !f.Name.Contains("@") && !f.Name.StartsWith("__"));
        if ((flag & 2) != 0)
            fns = fns.Where(f => string.IsNullOrEmpty(f.ProgramOwner) || f.ProgramOwner == obj.Program.FileName);
        if ((flag & 1) == 0)
            return new LpcArray(fns.Select(f => (LpcValue)new LpcString(f.Name)).ToArray());
        return new LpcArray(fns.Select(f =>
        {
            var row = new List<LpcValue> { new LpcString(f.Name), new LpcInt(f.ArgCount), new LpcString(f.ReturnType ?? "mixed") };
            foreach (var pt in f.ParamTypes) row.Add(new LpcString(pt));
            return (LpcValue)new LpcArray(row.ToArray());
        }).ToArray());
    }

    static LpcValue BaseName(LpcValue v)
    {
        if (v is LpcString s) return new LpcString((Util.CanonicalPath(s.ToString()) ?? "/").Split('#')[0]);
        if (v is LpcObject o) return new LpcString(o.FileName.Split('#')[0]);
        return LpcValue.Zero;
    }

    static LpcString Str(LpcValue[] a, int idx)
    {
        if (idx >= a.Length) throw new LpcRuntimeException("Missing string argument");
        return a[idx] as LpcString ?? LpcString.FromString(Values.ToText(a[idx]));
    }

    static LpcValue Bool(bool b) => b ? new LpcInt(1) : LpcValue.Zero;

    /// <summary>sizeof(): array/mapping/string/buffer length; 0 for other types.</summary>
    public static LpcValue Sizeof(LpcValue v) => v switch
    {
        LpcString s => new LpcInt(Graphemes.Split(s.Bytes).Count),
        LpcArray a => new LpcInt(a.Length),
        LpcMapping m => new LpcInt(m.Count),
        LpcBuffer b => new LpcInt(b.Length),
        LpcClass c => new LpcInt(c.Fields.Length),
        _ => LpcValue.Zero,
    };

    /// <summary>
    /// strlen() in FluffOS counts characters (extended grapheme clusters), not
    /// bytes. We approximate with UTF-8 code point counting.
    /// </summary>
    static int LetterLen(LpcString s) => Graphemes.Split(s.Bytes).Count;

    static LpcString Mutate(LpcString s, Func<byte, byte> f)
    {
        var copy = s.Bytes.ToArray();
        for (int i = 0; i < copy.Length; i++) copy[i] = f(copy[i]);
        return new LpcString(copy);
    }

    // FluffOS explode_string: non-reversible explode strips all leading
    // delimiters (no empty fields for them) and all but one trailing
    // delimiter (the rest become empty fields); explode_reversible keeps
    // every empty field so implode(explode_reversible(s, d), d) == s.
    public static LpcValue Explode(LpcString str, LpcString delim, bool reversible = false, bool sane = true)
    {
        if (str.Length == 0) return LpcArray.Empty;
        if (delim.Length == 0)
        {
            // FluffOS: explode by grapheme cluster when delimiter is empty.
            var chars = Graphemes.Split(str.Bytes)
                .Select(c => (LpcValue)new LpcString(str.Bytes.AsSpan(c.ByteOffset, c.ByteLength).ToArray()))
                .ToArray();
            return new LpcArray(chars);
        }
        byte[] src = str.Bytes, del = delim.Bytes;
        int start = 0, end = src.Length;
        int numLeading = 0;
        while (end - start >= del.Length && src.AsSpan(start, del.Length).SequenceEqual(del))
        {
            start += del.Length;
            numLeading++;
        }
        if (!reversible) numLeading = sane ? Math.Max(0, numLeading - 1) : 0;
        int numTrailing = 0;
        while (end - start > del.Length && src.AsSpan(end - del.Length, del.Length).SequenceEqual(del))
        {
            end -= del.Length;
            numTrailing++;
        }
        if (numTrailing > 0 && !reversible) numTrailing--;
        if (end <= start)
        {
            if (reversible && numLeading > 0)
                return new LpcArray(Enumerable.Repeat<LpcValue>(LpcString.Empty, numLeading + 1).ToArray());
            return LpcArray.Empty;
        }
        var parts = new List<LpcValue>();
        for (int i = 0; i < numLeading; i++) parts.Add(LpcString.Empty);
        // Delimiter matches must sit on grapheme-cluster boundaries.
        var bounds = new HashSet<int>(Graphemes.Split(src).Select(c => c.ByteOffset)) { src.Length };
        int pos = start;
        while (true)
        {
            int idx = FindBytes(src, del, pos);
            while (idx >= 0 && !(bounds.Contains(idx) && bounds.Contains(idx + del.Length)))
                idx = FindBytes(src, del, idx + 1);
            if (idx < 0 || idx + del.Length > end) break;
            parts.Add(new LpcString(src.AsSpan(pos, idx - pos).ToArray()));
            pos = idx + del.Length;
        }
        parts.Add(new LpcString(src.AsSpan(pos, end - pos).ToArray()));
        for (int i = 0; i < numTrailing; i++) parts.Add(LpcString.Empty);
        return new LpcArray(parts.ToArray());
    }

    static int FindBytes(byte[] haystack, byte[] needle, int start)
    {
        if (needle.Length == 0) return -1;
        for (int i = start; i + needle.Length <= haystack.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < needle.Length; j++) if (haystack[i + j] != needle[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }

    static LpcValue Implode(Interpreter i, LpcValue[] a)
    {
        var arr = a[0] as LpcArray ?? LpcArray.Empty;
        // Function separator: fold. implode(arr, fn [, init])
        if (a.Length > 1 && a[1] is LpcFunction)
        {
            if (arr.Length == 0) return a.Length > 2 ? a[2] : LpcValue.Zero;
            LpcValue acc = a.Length > 2 ? a[2] : arr.Items[0];
            for (int k = a.Length > 2 ? 0 : 1; k < arr.Length; k++)
                acc = ArrayEfuns.Apply(i, a[1], acc, arr.Items[k]);
            return acc;
        }
        if (a.Length > 2) throw new LpcRuntimeException("implode: starting value only with function separator");
        var delim = a.Length > 1 ? Str(a, 1) : LpcString.Empty;
        var ms = new MemoryStream();
        bool first = true;
        foreach (var item in arr.Items)
        {
            if (item is not LpcString part) continue;   // non-strings are skipped
            if (!first) ms.Write(delim.Bytes);
            ms.Write(part.Bytes);
            first = false;
        }
        return new LpcString(ms.ToArray());
    }

    // 4 args: count = max replacements (0 = all).
    // 5 args: replace only matches in [first, last] (1-based; first < 1 = from
    // start, last == 0 = to end, first > last (last != 0) = unchanged).
    static LpcValue ReplaceString(LpcString subject, LpcString from, LpcString to, long count, long last = -1)
    {
        if (from.Length == 0) return subject;
        long first = 1;
        if (last >= 0)
        {
            first = Math.Max(count, 1);
            if (last != 0 && first > last) return subject;
            if (last == 0) last = long.MaxValue;
        }
        else
        {
            last = count > 0 ? count : long.MaxValue;
        }
        var ms = new MemoryStream();
        int start = 0;
        long match = 0;
        while (true)
        {
            int idx = FindBytes(subject.Bytes, from.Bytes, start);
            if (idx < 0) break;
            match++;
            ms.Write(subject.Bytes, start, idx - start);
            if (match >= first && match <= last) ms.Write(to.Bytes);
            else ms.Write(subject.Bytes, idx, from.Length);
            start = idx + from.Length;
        }
        ms.Write(subject.Bytes, start, subject.Length - start);
        return new LpcString(ms.ToArray());
    }

    /// <summary>strsrch(): byte offset of needle, or -1. Accepts int (byte value) as needle too.</summary>
    static long StrSrch(LpcString haystack, LpcValue needle, bool reverse = false)
    {
        if (needle is LpcInt n)
        {
            if (n.Value < 0 || n.Value > 0x10FFFF || (n.Value >= 0xD800 && n.Value <= 0xDFFF))
                throw new LpcRuntimeException("strsrch: invalid codepoint");
            if (n.Value == 0) return Graphemes.Split(haystack.Bytes).Count;
            var ndBytes = System.Text.Encoding.UTF8.GetBytes(char.ConvertFromUtf32((int)n.Value));
            var cls = Graphemes.Split(haystack.Bytes);
            int bytePos = -1, pos2 = FindBytes(haystack.Bytes, ndBytes, 0);
            while (pos2 >= 0) { bytePos = pos2; if (!reverse) break; pos2 = FindBytes(haystack.Bytes, ndBytes, pos2 + 1); }
            if (bytePos < 0) return -1;
            return cls.Count(c => c.ByteOffset < bytePos);
        }
        var nd = needle as LpcString ?? LpcString.FromString(Values.ToText(needle));
        // FluffOS matches on grapheme-cluster boundaries: a lone LF never
        // matches inside a CRLF cluster. The result is a cluster index.
        var clusters = Graphemes.Split(haystack.Bytes);
        var starts = new HashSet<int>(clusters.Select(c => c.ByteOffset)) { haystack.Length };
        int found = -1;
        int pos = FindBytes(haystack.Bytes, nd.Bytes, 0);
        while (pos >= 0)
        {
            if (starts.Contains(pos) && starts.Contains(pos + nd.Length))
            {
                int ci = 0;
                while (ci < clusters.Count && clusters[ci].ByteOffset < pos) ci++;
                if (!reverse) return ci;
                found = ci;
            }
            pos = FindBytes(haystack.Bytes, nd.Bytes, pos + 1);
        }
        return found;
    }

    static LpcValue Repeat(LpcString s, long n, long maxLen)
    {
        if (n <= 0 || s.Length == 0) return LpcString.Empty;
        long total = Math.Min(n * s.Length, maxLen > 0 ? maxLen : 1000000);
        var bytes = new byte[total];
        for (long i = 0; i < total; i++) bytes[i] = s.Bytes[i % s.Length];
        return new LpcString(bytes);
    }

    static bool IsSpace(byte b) => b == ' ' || b == '\t' || b == '\n' || b == '\r' || b == '\f' || b == '\v';

    static LpcValue TrimSet(LpcValue[] a, bool left, bool right)
    {
        var str = Str(a, 0).ToString();
        var set = a.Length > 1 ? Str(a, 1).ToString() : " \t\n\r";
        int lo = 0, hi = str.Length;
        if (left) while (lo < hi && set.Contains(str[lo])) lo++;
        if (right) while (hi > lo && set.Contains(str[hi - 1])) hi--;
        return new LpcString(str.Substring(lo, hi - lo));
    }
    static LpcValue Trim(LpcString s, bool left, bool right)
    {
        int start = 0, end = s.Length - 1;
        if (left) while (start <= end && IsSpace(s.Bytes[start])) start++;
        if (right) while (end >= start && IsSpace(s.Bytes[end])) end--;
        if (end < start) return LpcString.Empty;
        return new LpcString(s.Bytes.AsSpan(start, end - start + 1).ToArray());
    }

    // ---- sprintf ----

    static int VisibleLen(string s)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\x1B' && i + 1 < s.Length && s[i + 1] == '[')
            {
                int j = i + 2;
                while (j < s.Length && !char.IsLetter(s[j])) j++;
                i = j;
                continue;
            }
            sb.Append(s[i]);
        }
        return Graphemes.DisplayWidth(sb.ToString());
    }

    static string PadField(string s, int width, bool left, bool center, string padStr = null, int padWidthOverride = -1)
    {
        int vis = VisibleLen(s);
        if (width <= vis) return s;
        int pad = width - vis;
        string MakePad(int n, bool startFromRight)
        {
            if (string.IsNullOrEmpty(padStr)) return new string(' ', n);
            int padWidth = padWidthOverride > 0 ? padWidthOverride : Graphemes.DisplayWidth(padStr);
            if (padWidth <= 0) return new string(' ', n);
            var b = new StringBuilder();
            int padded = 0;
            while (padded + padWidth <= n) { b.Append(padStr); padded += padWidth; }
            if (padded < n)
            {
                // Truncate pad string below leftover width at grapheme boundary.
                int leftover = n - padded;
                var clusters = Graphemes.Split(System.Text.Encoding.UTF8.GetBytes(padStr));
                foreach (var cl in clusters)
                {
                    string cs = System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(padStr), cl.ByteOffset, cl.ByteLength);
                    int cw = Graphemes.DisplayWidth(cs);
                    if (cw > leftover) break;
                    b.Append(cs); padded += cw; leftover -= cw;
                }
                if (padded < n)
                {
                    string spaces = new string(' ', n - padded);
                    return startFromRight ? spaces + b.ToString() : b.ToString() + spaces;
                }
            }
            return b.ToString();
        }
        if (center)
        {
            int l = left ? pad / 2 : (pad + 1) / 2;
            return MakePad(l, true) + s + MakePad(pad - l, false);
        }
        return left ? s + MakePad(pad, false) : MakePad(pad, true) + s;
    }

    static bool HasFlag(string spec, char flag)
    {
        bool seenDigit = false;
        for (int k = 1; k < spec.Length; k++)
        {
            char ch = spec[k];
            if (ch == '\'')
            {
                int qj = k + 1;
                while (qj < spec.Length)
                {
                    if (spec[qj] == '\\') { qj += 2; continue; }
                    if (spec[qj] == '\'') break;
                    qj++;
                }
                if (qj < spec.Length) { k = qj; continue; }
            }
            if (ch == flag && !(flag == '0' && seenDigit)) return true;
            if (char.IsDigit(ch) || ch == '.') seenDigit = true;
        }
        return false;
    }

    static string ExtractPadStr(string spec)
    {
        int qi = spec.IndexOf('\'');
        if (qi < 0) return null;
        var sb = new StringBuilder();
        for (int k = qi + 1; k < spec.Length; k++)
        {
            if (spec[k] == '\\' && k + 1 < spec.Length) { sb.Append(spec[k + 1]); k++; continue; }
            if (spec[k] == '\'') return sb.ToString();
            sb.Append(spec[k]);
        }
        return null;
    }

    /// <summary>
    /// Pad string plus its effective width, emulating sprintf.cc: each
    /// backslash escape decrements both the byte length used for the width
    /// measurement and the width itself, so an escaped pad over-pads.
    /// </summary>
    static (string Pad, int Width) ExtractPadInfo(string spec)
    {
        int qi = spec.IndexOf('\'');
        if (qi < 0) return (null, -1);
        var raw = new StringBuilder();
        int escapes = 0;
        for (int k = qi + 1; k < spec.Length; k++)
        {
            if (spec[k] == '\\' && k + 1 < spec.Length) { raw.Append(spec[k]); raw.Append(spec[k + 1]); escapes++; k++; continue; }
            if (spec[k] == '\'') break;
            raw.Append(spec[k]);
        }
        string pad = ExtractPadStr(spec);
        if (escapes == 0) return (pad, -1);
        byte[] rawBytes = System.Text.Encoding.UTF8.GetBytes(raw.ToString());
        int padLen = Math.Max(0, rawBytes.Length - escapes);
        string measured = System.Text.Encoding.UTF8.GetString(rawBytes, 0, Math.Min(padLen, rawBytes.Length));
        int width = Graphemes.DisplayWidth(measured) - escapes;
        return (pad, width);
    }

    static string PadFieldSpec(string s, int width, bool left, bool center, string spec)
    {
        var (pad, padWidth) = ExtractPadInfo(spec);
        return PadField(s, width, left, center, pad, padWidth);
    }

    static string WrapField(string s, int width)
    {
        if (width <= 0) return s;
        var outLines = new List<string>();
        foreach (var para in s.Split('\n'))
        {
            string rest = para;
            while (Graphemes.DisplayWidth(rest) > width)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(rest);
                var clusters = Graphemes.Split(bytes);
                var texts = clusters.Select(cl => System.Text.Encoding.UTF8.GetString(bytes, cl.ByteOffset, cl.ByteLength)).ToArray();
                var widths = texts.Select(t => Graphemes.DisplayWidth(t)).ToArray();
                // Truncate below width, at least first cluster.
                int cut = 0, w = 0;
                while (cut < texts.Length)
                {
                    if (cut > 0 && w + widths[cut] > width) break;
                    w += widths[cut]; cut++;
                    if (w >= width) break;
                }
                if (cut >= texts.Length) break;
                // If cut falls inside a narrow word, backtrack to word start
                // (or overflow the whole word if it starts the line).
                bool IsWord(string t) => t.Length > 0 && (char.IsLetterOrDigit(t[0]) && Graphemes.DisplayWidth(t) == 1);
                if (IsWord(texts[cut]) && IsWord(texts[cut - 1]))
                {
                    int wordStart = cut - 1;
                    while (wordStart > 0 && IsWord(texts[wordStart - 1])) wordStart--;
                    bool prefixHasNonSpace = texts.Take(wordStart).Any(t => t != " ");
                    if (wordStart > 0 && prefixHasNonSpace) cut = wordStart;
                    else if (wordStart == 0)
                    {
                        int wordEnd = cut;
                        while (wordEnd < texts.Length && (IsWord(texts[wordEnd]) || ".,!?;:)".Contains(texts[wordEnd]))) wordEnd++;
                        cut = wordEnd;
                    }
                    // else: leading-space indent, hard wrap at width
                }
                else
                {
                    // Backtrack to last line-break opportunity at or before cut
                    // when the next cluster cannot start a line segment cleanly:
                    // break after space / around wide clusters is already at cut.
                    if (texts[cut] != " " && widths[cut] < 2 && widths[cut - 1] < 2 && texts[cut - 1] != " ")
                    {
                        for (int k = cut; k > 0; k--)
                        {
                            if (texts[k - 1] == " " || widths[k - 1] >= 2 || (k < texts.Length && widths[k] >= 2))
                            {
                                if (texts.Take(k).Any(t => t != " ")) { cut = k; break; }
                            }
                        }
                    }
                }
                string line = string.Concat(texts.Take(cut)).TrimEnd();
                outLines.Add(line);
                rest = string.Concat(texts.Skip(cut)).TrimStart(' ');
                if (rest.Length == 0) break;
            }
            if (rest.Length > 0 || para.Length == 0) outLines.Add(rest);
        }
        return string.Join("\n", outLines);
    }

    public static LpcValue Sprintf(LpcValue[] a, Interpreter interp = null)
    {
        var fmt = a[0] as LpcString ?? throw new LpcRuntimeException("sprintf: format must be a string");
        int limit = interp != null && interp.Config.MaxStringLength > 0 ? interp.Config.MaxStringLength : 1000000;
        var text = fmt.ToString();
        var sb = new StringBuilder();
        var wrapFields = new List<(string[] Lines, int Width)>();
        int argIndex = 1;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c != '%') { sb.Append(c); continue; }
            i++;
            if (i >= text.Length) { sb.Append('%'); break; }
            if (text[i] == '%') { sb.Append('%'); continue; }
            var spec = new StringBuilder("%");
            bool seenDot = false, widthSet = false;
            while (i < text.Length)
            {
                char ch = text[i];
                if (ch == '-' || ch == '+' || ch == ' ' || ch == '#' || ch == '|' || ch == '=' || ch == '@' || ch == ':')
                { spec.Append(ch); i++; continue; }
                if (ch == '0' && !seenDot && !widthSet && i + 1 < text.Length && (char.IsDigit(text[i + 1]) || text[i + 1] == '*'))
                { spec.Append(ch); i++; continue; }
                if (ch == '\'')
                {
                    int j = i + 1;
                    while (j < text.Length)
                    {
                        if (text[j] == '\\') { j += 2; continue; }
                        if (text[j] == '\'') break;
                        j++;
                    }
                    if (j >= text.Length) break;
                    spec.Append(text.Substring(i, j - i + 1));
                    i = j + 1;
                    continue;
                }
                if (ch == '*')
                {
                    i++;
                    long w = argIndex < a.Length ? Values.ToLong(a[argIndex++]) : 0;
                    if (!seenDot && w < 0) { if (!HasFlag(spec.ToString(), '-')) spec.Append('-'); w = -w; }
                    if (w < 0) w = 0;
                    if (!seenDot && w > limit) throw new LpcRuntimeException("*String too long\n");
                    if (seenDot && w > 1000000) w = 1000000;   // huge precision: no truncation
                    int specLenBeforeWidth = spec.Length;
                    spec.Append(w);
                    widthSet = true;
                    if (i < text.Length && char.IsDigit(text[i]))
                    {
                        // FluffOS: digits after '*' overwrite the star width/precision.
                        spec.Length = specLenBeforeWidth;
                        while (i < text.Length && char.IsDigit(text[i])) spec.Append(text[i++]);
                    }
                    continue;
                }
                if (char.IsDigit(ch))
                {
                    while (i < text.Length && char.IsDigit(text[i])) spec.Append(text[i++]);
                    widthSet = true;
                    continue;
                }
                if (ch == '.') { spec.Append(ch); seenDot = true; i++; continue; }
                break;
            }
            if (i >= text.Length) { sb.Append(spec); break; }
            char conv = text[i];
            if (ParseWidth(spec.ToString()) > limit) throw new LpcRuntimeException("*String too long\n");
            LpcValue arg = argIndex < a.Length ? a[argIndex] : LpcValue.Zero;
            argIndex++;
            switch (conv)
            {
                case 'd': case 'i':
                    {
                        long v = arg is LpcFloat fl ? (long)fl.Value : Values.ConvertToInt(arg);
                        string sp = spec.ToString();
                        int width = ParseWidth(sp);
                        bool left = HasFlag(sp, '-');
                        bool zero = HasFlag(sp, '0') && !left;
                        bool plus = HasFlag(sp, '+');
                        string body = (v == long.MinValue ? "9223372036854775808" : Math.Abs(v).ToString(System.Globalization.CultureInfo.InvariantCulture));
                        string sign = v < 0 ? "-" : plus ? "+" : "";
                        body = sign + body;
                        if (HasFlag(sp, '|')) body = PadFieldSpec(body, width, left, center: true, sp);
                        else if (ExtractPadStr(sp) != null) body = PadFieldSpec(body, width, left, false, sp);
                        else if (width > body.Length)
                            body = left ? body.PadRight(width) : (zero ? sign + body.Substring(sign.Length).PadLeft(width - sign.Length, '0') : body.PadLeft(width));
                        sb.Append(body);
                        break;
                    }
                case 'x': case 'X': case 'o': case 'b':
                    {
                        long v = Values.ConvertToInt(arg);
                        string s = conv switch
                        {
                            'x' => v.ToString("x"), 'X' => v.ToString("X"), 'o' => Convert.ToString(v, 8), 'b' => Convert.ToString(v, 2),
                            _ => v.ToString(),
                        };
                        string sp = spec.ToString();
                        int width = ParseWidth(sp);
                        bool left = HasFlag(sp, '-');
                        bool zero = HasFlag(sp, '0') && !left;
                        if (ExtractPadStr(sp) != null || HasFlag(sp, '|')) s = PadFieldSpec(s, width, left, HasFlag(sp, '|'), sp);
                        else if (width > s.Length)
                            s = left ? s.PadRight(width) : (zero ? s.PadLeft(width, '0') : s.PadLeft(width));
                        sb.Append(s);
                        break;
                    }
                case 'f': case 'g': case 'e': case 'E':
                    {
                        double v = Values.ToDouble(arg);
                        int prec = ParsePrecision(spec.ToString());
                        int p = prec >= 0 ? Math.Min(1000, prec) : 6;
                        { string fs = conv == 'f' ? LpcFloat.ExactFixed(v, p) : v.ToString((conv == 'g' ? "G" : "E") + p, System.Globalization.CultureInfo.InvariantCulture); sb.Append(PadFieldSpec(fs, ParseWidth(spec.ToString()), HasFlag(spec.ToString(), '-'), HasFlag(spec.ToString(), '|'), spec.ToString())); }
                        break;
                    }
                case 's':
                    {
                        string s = arg is LpcString ls ? ls.ToString() : Values.ToText(arg);
                        if (HasFlag(spec.ToString(), '#'))
                        {
                            var sp0 = spec.ToString();
                            int indent = sb.Length - (sb.ToString().LastIndexOf('\n') + 1);
                            sb.Append(TableMode(s, ParseWidth(sp0), Math.Max(0, ParsePrecision(sp0)), ExtractPadInfo(sp0).Pad, HasFlag(sp0, '-'), HasFlag(sp0, '|'), indent, ExtractPadInfo(sp0).Width));
                            break;
                        }
                        int width = ParseWidth(spec.ToString());
                        bool leftAlign = HasFlag(spec.ToString(), '-');
                        int maxLen = ParsePrecision(spec.ToString());
                        bool wrapMode = HasFlag(spec.ToString(), '=');
                        if (wrapMode && maxLen >= 0) { width = maxLen; maxLen = -1; }
                        if (maxLen >= 0)
                        {
                            var sb2 = new System.Text.StringBuilder();
                            int w2 = 0;
                            foreach (var cl in Graphemes.Split(System.Text.Encoding.UTF8.GetBytes(s)))
                            {
                                string cs2 = System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(s), cl.ByteOffset, cl.ByteLength);
                                int cw = Graphemes.DisplayWidth(cs2);
                                if (w2 + cw > maxLen) break;
                                sb2.Append(cs2); w2 += cw;
                            }
                            s = sb2.ToString();
                        }
                        if (HasFlag(spec.ToString(), '=') && leftAlign && System.Text.RegularExpressions.Regex.Matches(text, "%[-=0-9.*]*s").Cast<System.Text.RegularExpressions.Match>().Count(m => m.Value.Contains('=')) >= 2)
                        {
                            var lines = WrapField(s, width).Split('\n').Select(l => l.TrimEnd()).ToArray();
                            sb.Append("\u0001" + wrapFields.Count + "\u0002");
                            wrapFields.Add((lines, width));
                        }
                        else
                        {
                            if (HasFlag(spec.ToString(), '='))
                                s = leftAlign && !HasFlag(spec.ToString(), '|')
                                    ? WrapField(s, width)
                                    : string.Join("\n", WrapField(s, width).Split('\n').Select(l => PadFieldSpec(l, width, leftAlign, HasFlag(spec.ToString(), '|'), spec.ToString())));
                            else s = PadFieldSpec(s, width, leftAlign, HasFlag(spec.ToString(), '|'), spec.ToString());
                            sb.Append(s);
                        }
                        break;
                    }
                case 'c':
                    {
                        long cp = Values.ConvertToInt(arg);
                        if (cp < 0 || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF))
                            throw new LpcRuntimeException("sprintf: invalid codepoint for %c");
                        string cs = char.ConvertFromUtf32((int)cp);
                        sb.Append(PadFieldSpec(cs, ParseWidth(spec.ToString()), HasFlag(spec.ToString(), '-'), HasFlag(spec.ToString(), '|'), spec.ToString()));
                        break;
                    }
                case 'O':
                    {
                        string s = ObText(arg, interp);
                        int width = ParseWidth(spec.ToString());
                        s = PadFieldSpec(s, width, HasFlag(spec.ToString(), '-'), HasFlag(spec.ToString(), '|'), spec.ToString());
                        sb.Append(s);
                        break;
                    }
                default:
                    sb.Append(Values.ToText(arg));
                    break;
            }
        }
        if (wrapFields.Count == 0)
        {
            string result = sb.ToString();
            // Content past the maximum string length is cut off, as %O is;
            // only an over-large field width is an error.
            if (result.Length > limit) result = result.Substring(0, limit);
            return new LpcString(result);
        }
        {
            string raw = sb.ToString();
            var segments = new List<string>();
            int pos = 0;
            for (int fi = 0; fi < wrapFields.Count; fi++)
            {
                string marker = "\u0001" + fi + "\u0002";
                int mi = raw.IndexOf(marker, pos, StringComparison.Ordinal);
                segments.Add(raw.Substring(pos, mi - pos));
                pos = mi + marker.Length;
            }
            segments.Add(raw.Substring(pos));
            int rows = wrapFields.Max(f => f.Lines.Length);
            var outSb = new StringBuilder();
            for (int r = 0; r < rows; r++)
            {
                outSb.Append(segments[0]);
                for (int fi = 0; fi < wrapFields.Count; fi++)
                {
                    var (lines, width) = wrapFields[fi];
                    string line = r < lines.Length ? lines[r] : "";
                    if (fi < wrapFields.Count - 1)
                    {
                        int colWidth = Math.Max(width, lines.Length > 0 ? lines[0].Length : 0);
                        outSb.Append(line.PadRight(colWidth));
                        string sep = segments[fi + 1];
                        int overflow = Math.Max(0, line.Length - colWidth);
                        if (overflow < sep.Length) outSb.Append(sep.Substring(overflow));
                    }
                    else
                    {
                        outSb.Append(line);
                        outSb.Append(segments[fi + 1]);
                    }
                }
            }
            string wrapped = outSb.ToString();
            if (wrapped.Length > limit) wrapped = wrapped.Substring(0, limit);
            return new LpcString(wrapped);
        }
    }

    static string TruncateBelowWidth(string s, int maxWidth)
    {
        if (s.Length == 0) return s;
        var bytes = System.Text.Encoding.UTF8.GetBytes(s);
        var clusters = Graphemes.Split(bytes);
        var sb = new StringBuilder();
        int w = 0;
        foreach (var cl in clusters)
        {
            string cs = System.Text.Encoding.UTF8.GetString(bytes, cl.ByteOffset, cl.ByteLength);
            int cw = Graphemes.DisplayWidth(cs);
            if (w > 0 && w + cw > maxWidth) break;
            sb.Append(cs); w += cw;
            if (w >= maxWidth) break;
        }
        return sb.ToString();
    }

    static string TableMode(string s, int fs, int pres, string padStr, bool left, bool center, int indent, int padWidth = -1)
    {
        var entries = s.Split('\n').ToList();
        if (entries.Count > 0 && entries[^1].Length == 0) entries.RemoveAt(entries.Count - 1);
        int n = Math.Max(1, entries.Count);
        if (entries.Count == 0) entries.Add("");
        int itemsPerColumn;
        if (pres == 0)
        {
            int maxWidth = entries.Max(e => Graphemes.DisplayWidth(e));
            pres = maxWidth + 2 > 0 ? fs / (maxWidth + 2) : 1;
            if (pres == 0) pres = 1;
            itemsPerColumn = (n - 1) / pres + 1;
            if (n > pres && n % pres != 0) pres -= (pres - n % pres) / itemsPerColumn;
            if (pres < 1) pres = 1;
        }
        else itemsPerColumn = (n - 1) / pres + 1;
        int size = pres > 0 ? fs / pres : fs;
        int remainder = pres > 0 ? fs % pres : 0;
        if (n < pres) { remainder += (pres - n) * size; pres = n; }
        int rows = itemsPerColumn;
        var lines = new List<string>();
        for (int r = 0; r < rows; r++)
        {
            var line = new StringBuilder();
            if (r > 0) line.Append(' ', indent);
            int renderedCols = 0;
            for (int c = 0; c < pres; c++)
            {
                int idx = c * itemsPerColumn + r;
                bool emptyColumn = c * itemsPerColumn >= n;
                if (idx >= n && !(emptyColumn && r == 0)) break;
                string e = idx < n ? entries[idx] : "";
                if (Graphemes.DisplayWidth(e) > size) e = TruncateBelowWidth(e, size);
                bool trailing = padStr != null || c < pres - 1;
                if (center)
                {
                    string justified = PadField(e, size, left, true, padStr, padWidth);
                    if (!trailing)
                    {
                        int ew = Graphemes.DisplayWidth(e);
                        int l = left ? Math.Max(0, size - ew) / 2 : (Math.Max(0, size - ew) + 1) / 2;
                        justified = justified.Substring(0, Math.Min(justified.Length, l + e.Length));
                    }
                    line.Append(justified);
                }
                else if (left)
                {
                    line.Append(trailing ? PadField(e, size, true, false, padStr, padWidth) : e);
                }
                else
                {
                    line.Append(PadField(e, size, false, false, padStr));
                }
                renderedCols = c + 1;
            }
            if (padStr != null)
            {
                for (int c = renderedCols; c < pres; c++)
                    line.Append(PadField("", size, false, false, padStr));
                if (remainder > 0) line.Append(PadField("", remainder, true, false, padStr));
            }
            lines.Add(line.ToString());
        }
        return string.Join("\n", lines);
    }

    static int ParseWidth(string spec)
    {
        for (int k = 1; k < spec.Length; k++)
        {
            char ch = spec[k];
            if (ch == '\'')
            {
                int qj = k + 1;
                while (qj < spec.Length)
                {
                    if (spec[qj] == '\\') { qj += 2; continue; }
                    if (spec[qj] == '\'') break;
                    qj++;
                }
                k = qj;
                continue;
            }
            if (ch == '.') return 0;
            if (char.IsDigit(ch))
            {
                // Leading zero flag: %02x width is 2, %0x width 0.
                var digits = new string(spec.Skip(k).TakeWhile(c => char.IsDigit(c)).ToArray());
                return (int)Math.Min(1000000L, long.TryParse(digits, out var dv) ? dv : 1000000L);
            }
        }
        return 0;
    }

    static int ParsePrecision(string spec)
    {
        int dot = spec.IndexOf('.');
        if (dot < 0) return -1;
        var digits = new string(spec.Skip(dot + 1).TakeWhile(c => char.IsDigit(c)).ToArray());
        return digits.Length == 0 ? 0 : (int)Math.Min(1000000L, long.TryParse(digits, out var dv) ? dv : 1000000L);
    }

    /// <summary>%O: MudOS-style dump of a value (strings quoted and escaped).</summary>
    public static string ObText(LpcValue v, Interpreter interp = null) => ObText(v, 0, interp);

    // Depth cap mirrors FluffOS MAX_SAVE_SVALUE_DEPTH so self-referential
    // structures truncate with "..." instead of overflowing the C# stack.
    const int MaxObDepth = 40;

    static string ObText(LpcValue v, int depth, Interpreter interp = null)
    {
        if (depth > MaxObDepth) return "...";
        switch (v)
        {
            case LpcString s:
                {
                    var sb = new StringBuilder("\"");
                    for (int bi = 0; bi < s.Bytes.Length;)
                    {
                        byte b = s.Bytes[bi];
                        if (b < 0x80) { sb.Append(Util.QuoteByte(b)); bi++; continue; }
                        int len = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : b >= 0xC0 ? 2 : 1;
                        if (len > 1 && bi + len <= s.Bytes.Length)
                        {
                            string decoded = System.Text.Encoding.UTF8.GetString(s.Bytes, bi, len);
                            if (decoded.Length > 0 && decoded[0] != '\uFFFD') { sb.Append(decoded); bi += len; continue; }
                        }
                        sb.Append(Util.QuoteByte(b)); bi++;
                    }
                    sb.Append('"');
                    return sb.ToString();
                }
            case LpcArray a:
                {
                    if (a.Length == 0) return "({ })";
                    string ind = new string(' ', (depth + 1) * 2);
                    var parts = a.Items.Select(x => ind + ObText(x, depth + 1, interp)).ToArray();
                    return "({ /* sizeof() == " + a.Length + " */\n" + string.Join(",\n", parts) + "\n" + new string(' ', depth * 2) + "})";
                }
            case LpcMapping m:
                {
                    if (m.Count == 0) return "([ ])";
                    string ind = new string(' ', (depth + 1) * 2);
                    var parts = m.Entries().Select(e => ind + ObText(e.Key, depth + 1, interp) + " : " + ObText(e.Value, depth + 1, interp) + ",").ToArray();
                    return "([ /* sizeof() == " + m.Count + " */\n" + string.Join("\n", parts) + "\n" + new string(' ', depth * 2) + "])";
                }
            case LpcFunction f:
                {
                    var tgt = interp?.Objects.ObjectFromValue(f.Target);
                    if (tgt == null || tgt.Destructed) return "(: 0 :)";
                    string fname = f.Name.StartsWith("__expr") || f.Name.StartsWith("__lambda") ? "<code>($1)" : f.Name;
                    string bound = f.BoundArgs.Length > 0 ? ", " + string.Join(", ", f.BoundArgs.Select(x => ObText(x, depth + 1, interp))) : "";
                    return "(: " + fname + bound + " :)";
                }
            case LpcObject o:
                {
                    if (o.Destructed) return "0";
                    if (interp?.Objects.MasterObject != null && interp.HasFunction(interp.Objects.MasterObject, "object_name"))
                    {
                        interp.SuppressMissHooks++;
                        try
                        {
                            var r = interp.CallFunction(interp.Objects.MasterObject, "object_name", o);
                            if (r is LpcString rs && rs.ToString().Length > 0)
                                return o.FileName + " (\"" + rs.ToString().Replace("\\", "\\\\").Replace("\"", "\\\"") + "\")";
                        }
                        catch { }
                        finally { interp.SuppressMissHooks--; }
                    }
                    return o.FileName;
                }
            default:
                return Values.ToText(v);
        }
    }

    // ---- crypt ----

    static LpcValue Crypt(LpcString text, LpcString seed) =>
        new LpcString(UnixCrypt.Crypt(text.ToString(), seed?.ToString() ?? ""));

    // ---- terminal_colour ----

    /// <summary>
    /// FluffOS terminal_colour(string, mapping, int|void wrap, int|void indent):
    /// the text is split on "%^" delimiters; each segment is offered to the
    /// current object's terminal_colour_replace() (when defined) and the
    /// result (or the segment itself) is looked up in the colour mapping. A
    /// hit is replaced by the mapping's code (zero display width); a miss
    /// passes through as literal text, so unknown tokens print as their
    /// name. With a wrap width the result is word-wrapped by display
    /// columns (never splitting a grapheme cluster): a wrap-inserted or
    /// explicit newline is preceded by the RESET code and followed by the
    /// colour active at the start of the continued word plus indent spaces.
    /// A negative wrap fills each line out to the width with spaces.
    /// Arguments are type-checked like a compiled call, including through
    /// an efun pointer ("Bad argument N to terminal_colour() ...").
    /// </summary>
    static LpcValue TerminalColour(Interpreter interp, LpcValue[] a)
    {
        if (a.Length < 1 || a[0] is not LpcString input)
            throw BadArg(1, "string", a.Length > 0 ? a[0] : null);
        if (a.Length < 2 || a[1] is not LpcMapping colours)
            throw BadArg(2, "mapping", a.Length > 1 ? a[1] : null);
        long? wrapArg = OptionalIntArg(a, 2);
        long? indentArg = OptionalIntArg(a, 3);

        string text = input.ToString();
        bool hasDelimiter = text.Contains("%^");
        long wrap = 0, indent = 0;
        bool fillout = false;
        if (wrapArg.HasValue)
        {
            indent = indentArg ?? 0;
            wrap = Math.Clamp(wrapArg.Value, -(16L << 20), 16L << 20);
            if (wrap < 0) { wrap = -wrap; fillout = true; }
            if (wrap == 1) wrap = 2;
            if (wrap != 0 && (indent < 0 || indent >= wrap - 1)) indent = wrap - 2;
        }
        if (!hasDelimiter && wrap == 0) return input;

        // Segments between "%^" delimiters; empty segments drop out.
        var parts = hasDelimiter
            ? text.Split(new[] { "%^" }, StringSplitOptions.RemoveEmptyEntries)
            : new[] { text };
        if (parts.Length == 0) return LpcString.Empty;

        string reset = (colours[new LpcString("RESET")] as LpcString)?.ToString();
        if (string.IsNullOrEmpty(reset))
        {
            reset = "\x1b[49;49m\x1b[0;10m";
            colours[new LpcString("RESET")] = new LpcString(reset);
        }

        // Resolve each segment to literal text or a zero-width colour code.
        var segments = new List<(string Text, bool IsCode)>();
        var obj = interp.CurrentObject;
        bool hasReplace = obj != null && interp.HasFunction(obj, "terminal_colour_replace");
        foreach (string part in parts)
        {
            string rep = null;
            if (hasReplace)
            {
                try
                {
                    if (interp.CallFunction(obj, "terminal_colour_replace", new LpcString(part)) is LpcString r)
                        rep = r.ToString();
                }
                catch (LpcRuntimeException) { /* safe_apply: error means no replacement */ }
            }
            string key = rep ?? part;
            if (colours[new LpcString(key)] is LpcString code)
                segments.Add((code.ToString(), true));
            else if (rep != null)
                segments.Add((rep, true));
            else
                segments.Add((part, false));
        }

        if (wrap == 0)
            return new LpcString(string.Concat(segments.Select(s => s.Text)));
        string wrapped = WrapColoured(segments, reset, (int)wrap, (int)indent, fillout);
        int maxLen = interp.Config.MaxStringLength > 0 ? interp.Config.MaxStringLength : 1000000;
        if (wrapped.Length > maxLen) wrapped = wrapped.Substring(0, maxLen);
        return new LpcString(wrapped);
    }

    static LpcRuntimeException BadArg(int n, string expected, LpcValue got) =>
        new("Bad argument " + n + " to terminal_colour() Expected: " + expected +
            " Got: " + Values.TypeName(got) + ".\n");

    static long? OptionalIntArg(LpcValue[] a, int idx)
    {
        if (a.Length <= idx || a[idx] is LpcUndefined) return null;
        if (a[idx] is LpcInt v) return v.Value;
        throw BadArg(idx + 1, "int", a[idx]);
    }

    static string WrapColoured(List<(string Text, bool IsCode)> segments, string reset,
                               int wrap, int indent, bool fillout)
    {
        var output = new StringBuilder();
        var line = new StringBuilder();
        string curColour = "", colourAtStartWord = "";
        long col = 0, start = -1, spaceCol = 0;
        int spaceBufLen = 0;   // line length just past the last recorded space

        // True when no literal text remains after segment si / cluster ci.
        bool AtEnd(int si, int ci, List<string> clusters) =>
            ci + 1 >= clusters.Count &&
            !segments.Skip(si + 1).Any(s => !s.IsCode && s.Text.Length > 0);

        void EmitBreak(string head, long padFrom, string followColour, bool addIndent)
        {
            output.Append(head).Append(reset);
            if (fillout && padFrom < wrap) output.Append(' ', (int)(wrap - padFrom));
            output.Append('\n').Append(followColour);
            if (addIndent) output.Append(' ', indent);
        }

        for (int si = 0; si < segments.Count; si++)
        {
            var (segText, isCode) = segments[si];
            if (isCode)
            {
                line.Append(segText);
                curColour = segText == reset ? "" : curColour + segText;
                continue;
            }
            var clusters = new List<string>();
            var en = StringInfo.GetTextElementEnumerator(segText);
            while (en.MoveNext()) clusters.Add(en.GetTextElement());

            for (int ci = 0; ci < clusters.Count; ci++)
            {
                string cluster = clusters[ci];
                char c = cluster[0];
                if (c == '\n')
                {
                    bool addIndent = !AtEnd(si, ci, clusters);
                    EmitBreak(line.ToString(), col, curColour, addIndent);
                    line.Clear();
                    col = addIndent ? indent : 0;
                    start = -1;
                    spaceCol = 0;
                    continue;
                }
                int width = Graphemes.DisplayWidth(cluster);
                bool dropped = col <= start && (c == ' ' || c == '\t');
                long colBefore = col;
                if (!dropped)
                {
                    line.Append(cluster);
                    col += c == '\t' ? 1 + (8 - (int)(col % 8)) : width;
                }
                if ((c == ' ' || c == '\t') && !dropped)
                {
                    spaceCol = col;
                    spaceBufLen = line.Length;
                    colourAtStartWord = curColour;
                }
                if (col <= wrap) continue;

                // Line overflowed: break at the last space if there is one,
                // else hard-break in front of the overflowing cluster.
                bool atEnd = AtEnd(si, ci, clusters);
                if (spaceCol != 0)
                {
                    string head = line.ToString(0, spaceBufLen - 1);
                    string rest = line.ToString(spaceBufLen, line.Length - spaceBufLen);
                    long newCol = col - spaceCol;
                    EmitBreak(head, spaceCol, colourAtStartWord, newCol != 0 || !atEnd);
                    line.Clear().Append(rest);
                    col = newCol + (newCol != 0 || !atEnd ? indent : 0);
                }
                else
                {
                    string head = line.ToString(0, line.Length - cluster.Length);
                    EmitBreak(head, colBefore, curColour, !atEnd || width != 0);
                    line.Clear().Append(cluster);
                    col = width + indent;
                }
                start = indent;
                spaceCol = 0;
            }
        }
        output.Append(line);
        return output.ToString();
    }

    // ---- bit strings ----

    public static LpcValue SetBit(LpcString s, int bit, bool value)
    {
        if (bit < 0) throw new LpcRuntimeException("Bad bit index " + bit);
        int byteIndex = bit / 6;   // MudOS packs 6 bits per character
        int shift = bit % 6;
        int len = byteIndex + 1;
        var bytes = new byte[Math.Max(len, s.Length)];
        Array.Copy(s.Bytes, bytes, s.Length);
        for (int i = s.Length; i < bytes.Length; i++) bytes[i] = (byte)' ';
        int cur = bytes[byteIndex] - ' ';
        if (value) cur |= 1 << shift; else cur &= ~(1 << shift);
        bytes[byteIndex] = (byte)(cur + ' ');
        return new LpcString(bytes);
    }

    public static bool TestBit(LpcString s, int bit)
    {
        if (bit < 0) throw new LpcRuntimeException("Bad bit index " + bit);
        int byteIndex = bit / 6, shift = bit % 6;
        if (byteIndex >= s.Length) return false;
        return ((s.Bytes[byteIndex] - ' ') & (1 << shift)) != 0;
    }

    /// <summary>MudOS hash(): a simple, stable string hash.</summary>
    public static long HashStr(LpcString s, int max)
    {
        long h = 0;
        foreach (var b in s.Bytes) h = (h * 31 + b) & 0x7FFFFFFF;
        if (max > 0) h %= max;
        return h;
    }

    static LpcValue CharToUtf8(LpcValue[] a)
    {
        if (a[0] is LpcArray arr)
        {
            var sb = new StringBuilder();
            foreach (var v in arr.Items) sb.Append(char.ConvertFromUtf32((int)Values.ToLong(v)));
            return new LpcString(sb.ToString());
        }
        return new LpcString(char.ConvertFromUtf32((int)Values.ToLong(a[0])));
    }

    static LpcValue Utf8ToChar(LpcValue[] a)
    {
        var s = a[0] as LpcString;
        if (s == null) return LpcArray.Empty;
        var text = s.ToString();
        var list = new List<LpcValue>();
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length)
            {
                list.Add(new LpcInt(char.ConvertToUtf32(text[i], text[i + 1])));
                i++;
            }
            else list.Add(new LpcInt(text[i]));
        }
        return new LpcArray(list.ToArray());
    }

    static LpcValue StringDifference(LpcString a, LpcString b)
    {
        var x = a.ToString(); var y = b.ToString();
        var d = new int[x.Length + 1, y.Length + 1];
        for (int i = 0; i <= x.Length; i++) d[i, 0] = i;
        for (int j = 0; j <= y.Length; j++) d[0, j] = j;
        for (int i = 1; i <= x.Length; i++)
            for (int j = 1; j <= y.Length; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (x[i - 1] == y[j - 1] ? 0 : 1));
        return new LpcInt(d[x.Length, y.Length]);
    }

    // ---- sscanf ----

    /// <summary>
    /// sscanf() with FluffOS semantics: %s %d %x %f %(regex) %%, optional '*'
    /// skip flag. Targets are local/global slots encoded as (slot+1) or -(global+1).
    /// Returns the number of assignments.
    /// </summary>
    public static int Sscanf(LpcValue sourceV, LpcValue patternV, List<int> slots, Interpreter interp, Interpreter.Frame frame, List<LpcRef> refTargets = null)
    {
        var source = sourceV as LpcString ?? throw new LpcRuntimeException("sscanf: argument 1 must be a string");
        var pattern = patternV as LpcString ?? throw new LpcRuntimeException("sscanf: argument 2 must be a string");
        byte[] input = source.Bytes;
        int pos = 0;
        int matches = 0;
        int targetIndex = 0;
        var fmt = pattern.Bytes;
        int fi = 0;

        void Assign(LpcValue v)
        {
            if (targetIndex >= slots.Count) throw new LpcRuntimeException("Too few arguments to sscanf()");
            int slot = slots[targetIndex++];
            if (refTargets != null) refTargets[targetIndex - 1].Set(v);
            else if (slot > 0) frame.Locals[slot - 1] = v;
            else interp.CurrentObject.SetVar(-slot - 1, v);
        }

        try
        {
            while (fi < fmt.Length)
            {
                // Handle a literal run up to the next %.
                if (fmt[fi] != '%')
                {
                    if (pos >= input.Length || input[pos] != fmt[fi]) return matches;
                    pos++; fi++;
                    continue;
                }
                fi++;
                if (fi < fmt.Length && fmt[fi] == '%')
                {
                    if (pos >= input.Length || input[pos] != '%') return matches;
                    pos++; fi++;
                    continue;
                }
                bool skip = fi < fmt.Length && fmt[fi] == '*';
                if (skip) fi++;
                if (fi >= fmt.Length) throw new LpcRuntimeException("Format string cannot end in '%' in sscanf()");
                char conv = (char)fmt[fi++];
                switch (conv)
                {
                    case 'd':
                        {
                            int start = pos;
                            while (pos < input.Length && (input[pos] == ' ' || input[pos] == '\t')) pos++;
                            if (pos < input.Length && (input[pos] == '-' || input[pos] == '+')) pos++;
                            int digitsStart = pos;
                            while (pos < input.Length && input[pos] >= '0' && input[pos] <= '9') pos++;
                            if (pos == digitsStart) { pos = start; return matches; }
                            long v = long.TryParse(Encoding.ASCII.GetString(input, start, pos - start).Trim(), out var pv) ? pv : (Encoding.ASCII.GetString(input, start, pos - start).TrimStart().StartsWith("-") ? -long.MaxValue : long.MaxValue);
                            if (!skip) { Assign(new LpcInt(v)); matches++; }
                            break;
                        }
                    case 'x':
                        {
                            int start = pos;
                            while (pos < input.Length && (input[pos] == ' ' || input[pos] == '\t')) pos++;
                            bool neg = false;
                            if (pos < input.Length && (input[pos] == '-' || input[pos] == '+')) { neg = input[pos] == '-'; pos++; }
                            if (pos + 1 < input.Length && input[pos] == '0' && (input[pos + 1] == 'x' || input[pos + 1] == 'X')) pos += 2;
                            int digitsStart = pos;
                            while (pos < input.Length && Uri.IsHexDigit((char)input[pos])) pos++;
                            if (pos == digitsStart) { pos = start; return matches; }
                            long v = Convert.ToInt64(Encoding.ASCII.GetString(input, digitsStart, pos - digitsStart), 16);
                            if (neg) v = -v;
                            if (!skip) { Assign(new LpcInt(v)); matches++; }
                            break;
                        }
                    case 'f':
                        {
                            int start = pos;
                            while (pos < input.Length && (input[pos] == ' ' || input[pos] == '\t')) pos++;
                            int tokenStart = pos;
                            if (pos < input.Length && (input[pos] == '-' || input[pos] == '+')) pos++;
                            while (pos < input.Length && char.IsDigit((char)input[pos])) pos++;
                            if (pos < input.Length && input[pos] == '.') { pos++; while (pos < input.Length && char.IsDigit((char)input[pos])) pos++; }
                            if (pos < input.Length && (input[pos] == 'e' || input[pos] == 'E'))
                            {
                                int save = pos; pos++;
                                if (pos < input.Length && (input[pos] == '-' || input[pos] == '+')) pos++;
                                if (pos < input.Length && char.IsDigit((char)input[pos])) { while (pos < input.Length && char.IsDigit((char)input[pos])) pos++; }
                                else pos = save;
                            }
                            if (pos == tokenStart) { pos = start; return matches; }
                            double v = double.Parse(Encoding.ASCII.GetString(input, tokenStart, pos - tokenStart), System.Globalization.CultureInfo.InvariantCulture);
                            if (!skip) { Assign(new LpcFloat(v)); matches++; }
                            break;
                        }
                    case 's':
                        {
                            // %s captures up to the next format element. That may
                            // be a %-specifier or a literal character ("(%s)").
                            int next = FindNextFormat(fmt, fi);
                            if (next >= fmt.Length)
                            {
                                // No further %-specifier: if a literal character
                                // follows in the format, %s stops at its first
                                // occurrence; otherwise it takes the rest.
                                if (fi < fmt.Length)
                                {
                                    int lit = Array.IndexOf(input, fmt[fi], pos);
                                    if (lit < 0) return matches;
                                    if (!skip) { Assign(new LpiStringSlice(input, pos, lit - pos).Value); matches++; }
                                    pos = lit;
                                    break;
                                }
                                if (!skip) { Assign(new LpiStringSlice(input, pos, input.Length - pos).Value); matches++; }
                                pos = input.Length;
                                break;
                            }
                            // FluffOS rejects two adjacent %s in one format.
                            if (next == fi && next + 1 < fmt.Length && fmt[next + 1] == 's')
                                throw new LpcRuntimeException("Illegal to have 2 adjacent %s's in format string in sscanf()");
                            // Literal text between %s and the next specifier:
                            // %s stops at its first occurrence.
                            if (next > fi)
                            {
                                int lit = -1;
                                for (int k = pos; k + (next - fi) <= input.Length; k++)
                                {
                                    bool eq = true;
                                    for (int j = 0; j < next - fi; j++) if (input[k + j] != fmt[fi + j]) { eq = false; break; }
                                    if (eq) { lit = k; break; }
                                }
                                if (lit < 0) return matches;
                                if (!skip) { Assign(new LpiStringSlice(input, pos, lit - pos).Value); matches++; }
                                pos = lit + (next - fi);
                                fi = next;
                                break;
                            }
                            int found = MatchFrom(input, pos, fmt, next);
                            if (found < 0) return matches;
                            if (!skip) { Assign(new LpiStringSlice(input, pos, found - pos).Value); matches++; }
                            pos = found;
                            fi = next;
                            break;
                        }
                    case '(':
                        {
                            int depth = 1, start = fi;
                            while (fi < fmt.Length && depth > 0)
                            {
                                if (fmt[fi] == '(') depth++;
                                else if (fmt[fi] == ')') depth--;
                                if (depth > 0) fi++;
                            }
                            string regex = Encoding.UTF8.GetString(fmt, start, fi - start);
                            fi++;   // skip ')'
                            var m = System.Text.RegularExpressions.Regex.Match(source.ToString().Substring(0), "\\G" + regex);
                            int byteOffset = Encoding.UTF8.GetByteCount(source.ToString().Substring(0, Math.Max(0, pos is var pp && pp <= source.ToString().Length ? 0 : 0)));
                            // Operate on remaining text after pos bytes.
                            string rest = Encoding.UTF8.GetString(input, pos, input.Length - pos);
                            var mm = System.Text.RegularExpressions.Regex.Match(rest, "\\G" + regex);
                            if (!mm.Success) return matches;
                            if (!skip) { Assign(new LpcString(Encoding.UTF8.GetString(input, pos, Encoding.UTF8.GetByteCount(rest.Substring(0, mm.Length))))); matches++; }
                            pos += Encoding.UTF8.GetByteCount(mm.Value);
                            break;
                        }
                    default:
                        throw new LpcRuntimeException("Bad type : '%" + conv + "' in sscanf() format string");
                }
            }
            // Trailing unassigned input goes into the last target, like MudOS.
            if (pos < input.Length && targetIndex < slots.Count)
            {
                Assign(new LpiStringSlice(input, pos, input.Length - pos).Value);
                matches++;
            }
            return matches;
        }
        catch (LpcRuntimeException) { throw; }
    }

    sealed class LpiStringSlice
    {
        public LpcValue Value;
        public LpiStringSlice(byte[] b, int start, int count) => Value = new LpcString(b.AsSpan(start, Math.Max(0, count)).ToArray());
    }

    static int FindNextFormat(byte[] fmt, int from)
    {
        for (int i = from; i < fmt.Length; i++) if (fmt[i] == '%') return i;
        return fmt.Length;
    }

    /// <summary>Position in input where the next format specifier can match.</summary>
    static int MatchFrom(byte[] input, int start, byte[] fmt, int fmtPos)
    {
        // fmtPos points at '%'
        if (fmtPos + 1 >= fmt.Length) return input.Length;
        char conv = (char)fmt[fmtPos + 1];
        if (conv == '*' && fmtPos + 2 < fmt.Length) conv = (char)fmt[fmtPos + 2];
        for (int i = start; i < input.Length; i++)
        {
            switch (conv)
            {
                case 'd': if (char.IsDigit((char)input[i]) || input[i] == '-' || input[i] == '+') return i; break;
                case 'f': if (char.IsDigit((char)input[i]) || input[i] == '-' || input[i] == '+' || input[i] == '.') return i; break;
                case 'x': if (Uri.IsHexDigit((char)input[i]) || input[i] == '-' || input[i] == '+') return i; break;
                case '%': if (input[i] == '%') return i; break;
                case 's': return i;
                default: if (input[i] == fmt[fmtPos + 1]) return i; break;
            }
        }
        return input.Length;
    }

    public static string NormalizeCharset(string cs) => cs.ToLowerInvariant() switch
    {
        "utf8" => "utf-8",
        "utf16" => "utf-16",
        "utf16le" => "utf-16le",
        "utf16be" => "utf-16be",
        "latin-1" or "latin1" or "iso-8859-1" or "iso8859-1" => "iso-8859-1",
        "ascii" or "us-ascii" => "us-ascii",
        var x => x,
    };

    static string CryptoHash(string algo, byte[] data)
    {
        byte[] digest = algo.ToLowerInvariant() switch
        {
            "md5" => System.Security.Cryptography.MD5.HashData(data),
            "sha1" => System.Security.Cryptography.SHA1.HashData(data),
            "sha256" => System.Security.Cryptography.SHA256.HashData(data),
            "sha384" => System.Security.Cryptography.SHA384.HashData(data),
            "sha512" => System.Security.Cryptography.SHA512.HashData(data),
            "md4" => Md4(data),
            "ripemd160" => Ripemd160(data),
            "sha224" => Sha224(data),
            "sha3-224" => Sha3(data, 224),
            "blake2s256" => Blake2(data, 32, false),
            "sm3" => Sm3(data),
            "blake2b512" => Blake2(data, 64, true),
            "sha3-256" => System.Security.Cryptography.SHA3_256.HashData(data),
            "sha3-384" => System.Security.Cryptography.SHA3_384.HashData(data),
            "sha3-512" => System.Security.Cryptography.SHA3_512.HashData(data),
            _ => throw new LpcRuntimeException("hash: unknown algorithm " + algo),
        };
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    static uint Rol(uint x, int n) => (x << n) | (x >> (32 - n));
    static uint Ror(uint x, int n) => (x >> n) | (x << (32 - n));

    static byte[] Md4(byte[] data)
    {
        var msg = new List<byte>(data) { 0x80 };
        while (msg.Count % 64 != 56) msg.Add(0);
        msg.AddRange(BitConverter.GetBytes((long)data.Length * 8));
        uint a0 = 0x67452301, b0 = 0xefcdab89, c0 = 0x98badcfe, d0 = 0x10325476;
        for (int chunk = 0; chunk < msg.Count; chunk += 64)
        {
            var x = new uint[16];
            for (int j = 0; j < 16; j++) x[j] = BitConverter.ToUInt32(msg.ToArray(), chunk + j * 4);
            uint a = a0, b = b0, c = c0, d = d0;
            void Step(ref uint aa, uint bb, uint cc, uint dd, int k, int s, int round)
            {
                uint f = round switch { 1 => (bb & cc) | (~bb & dd), 2 => (bb & cc) | (bb & dd) | (cc & dd), _ => bb ^ cc ^ dd };
                uint add = round switch { 1 => 0u, 2 => 0x5a827999u, _ => 0x6ed9eba1u };
                aa = Rol(aa + f + x[k] + add, s);
            }
            int[] s1 = { 3, 7, 11, 19 }, s2 = { 3, 5, 9, 13 }, s3 = { 3, 9, 11, 15 };
            for (int j = 0; j < 16; j += 4)
            {
                Step(ref a, b, c, d, j, s1[0], 1); Step(ref d, a, b, c, j + 1, s1[1], 1);
                Step(ref c, d, a, b, j + 2, s1[2], 1); Step(ref b, c, d, a, j + 3, s1[3], 1);
            }
            int[] o2 = { 0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15 };
            for (int j = 0; j < 16; j += 4)
            {
                Step(ref a, b, c, d, o2[j], s2[0], 2); Step(ref d, a, b, c, o2[j + 1], s2[1], 2);
                Step(ref c, d, a, b, o2[j + 2], s2[2], 2); Step(ref b, c, d, a, o2[j + 3], s2[3], 2);
            }
            int[] o3 = { 0, 8, 4, 12, 2, 10, 6, 14, 1, 9, 5, 13, 3, 11, 7, 15 };
            for (int j = 0; j < 16; j += 4)
            {
                Step(ref a, b, c, d, o3[j], s3[0], 3); Step(ref d, a, b, c, o3[j + 1], s3[1], 3);
                Step(ref c, d, a, b, o3[j + 2], s3[2], 3); Step(ref b, c, d, a, o3[j + 3], s3[3], 3);
            }
            a0 += a; b0 += b; c0 += c; d0 += d;
        }
        return BitConverter.GetBytes(a0).Concat(BitConverter.GetBytes(b0)).Concat(BitConverter.GetBytes(c0)).Concat(BitConverter.GetBytes(d0)).ToArray();
    }

    static byte[] Sha224(byte[] data)
    {
        uint[] k = {
            0x428a2f98,0x71374491,0xb5c0fbcf,0xe9b5dba5,0x3956c25b,0x59f111f1,0x923f82a4,0xab1c5ed5,
            0xd807aa98,0x12835b01,0x243185be,0x550c7dc3,0x72be5d74,0x80deb1fe,0x9bdc06a7,0xc19bf174,
            0xe49b69c1,0xefbe4786,0x0fc19dc6,0x240ca1cc,0x2de92c6f,0x4a7484aa,0x5cb0a9dc,0x76f988da,
            0x983e5152,0xa831c66d,0xb00327c8,0xbf597fc7,0xc6e00bf3,0xd5a79147,0x06ca6351,0x14292967,
            0x27b70a85,0x2e1b2138,0x4d2c6dfc,0x53380d13,0x650a7354,0x766a0abb,0x81c2c92e,0x92722c85,
            0xa2bfe8a1,0xa81a664b,0xc24b8b70,0xc76c51a3,0xd192e819,0xd6990624,0xf40e3585,0x106aa070,
            0x19a4c116,0x1e376c08,0x2748774c,0x34b0bcb5,0x391c0cb3,0x4ed8aa4a,0x5b9cca4f,0x682e6ff3,
            0x748f82ee,0x78a5636f,0x84c87814,0x8cc70208,0x90befffa,0xa4506ceb,0xbef9a3f7,0xc67178f2 };
        uint[] h = { 0xc1059ed8, 0x367cd507, 0x3070dd17, 0xf70e5939, 0xffc00b31, 0x68581511, 0x64f98fa7, 0xbefa4fa4 };
        var msg = new List<byte>(data) { 0x80 };
        while (msg.Count % 64 != 56) msg.Add(0);
        long bits = (long)data.Length * 8;
        for (int j = 7; j >= 0; j--) msg.Add((byte)(bits >> (j * 8)));
        for (int chunk = 0; chunk < msg.Count; chunk += 64)
        {
            var w = new uint[64];
            for (int j = 0; j < 16; j++) w[j] = (uint)(msg[chunk + j * 4] << 24 | msg[chunk + j * 4 + 1] << 16 | msg[chunk + j * 4 + 2] << 8 | msg[chunk + j * 4 + 3]);
            for (int j = 16; j < 64; j++)
            {
                uint s0 = Ror(w[j - 15], 7) ^ Ror(w[j - 15], 18) ^ (w[j - 15] >> 3);
                uint s1 = Ror(w[j - 2], 17) ^ Ror(w[j - 2], 19) ^ (w[j - 2] >> 10);
                w[j] = w[j - 16] + s0 + w[j - 7] + s1;
            }
            uint a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
            for (int j = 0; j < 64; j++)
            {
                uint s1 = Ror(e, 6) ^ Ror(e, 11) ^ Ror(e, 25);
                uint ch = (e & f) ^ (~e & g);
                uint t1 = hh + s1 + ch + k[j] + w[j];
                uint s0 = Ror(a, 2) ^ Ror(a, 13) ^ Ror(a, 22);
                uint maj = (a & b) ^ (a & c) ^ (b & c);
                uint t2 = s0 + maj;
                hh = g; g = f; f = e; e = d + t1; d = c; c = b; b = a; a = t1 + t2;
            }
            h[0] += a; h[1] += b; h[2] += c; h[3] += d; h[4] += e; h[5] += f; h[6] += g; h[7] += hh;
        }
        var outBytes = new List<byte>();
        for (int j = 0; j < 7; j++) { outBytes.Add((byte)(h[j] >> 24)); outBytes.Add((byte)(h[j] >> 16)); outBytes.Add((byte)(h[j] >> 8)); outBytes.Add((byte)h[j]); }
        return outBytes.ToArray();
    }

    static byte[] Sha3(byte[] data, int bits)
    {
        // Keccak-f1600 sponge, rate = 1600 - 2*bits.
        int rate = (1600 - 2 * bits) / 8;
        var state = new ulong[25];
        var msg = new List<byte>(data) { 0x06 };
        while (msg.Count % rate != rate - 1) msg.Add(0);
        msg.Add(0x80);
        for (int block = 0; block < msg.Count; block += rate)
        {
            for (int j = 0; j < rate; j++)
                state[j / 8] ^= (ulong)msg[block + j] << (8 * (j % 8));
            KeccakF(state);
        }
        var outBytes = new List<byte>();
        while (outBytes.Count < bits / 8)
        {
            for (int j = 0; j < rate && outBytes.Count < bits / 8; j++)
                outBytes.Add((byte)(state[j / 8] >> (8 * (j % 8))));
            if (outBytes.Count < bits / 8) KeccakF(state);
        }
        return outBytes.ToArray();
    }

    static void KeccakF(ulong[] a)
    {
        ulong[] rc = { 0x1,0x8082,0x800000000000808a,0x8000000080008000,0x808b,0x80000001,0x8000000080008081,0x8000000000008009,0x8a,0x88,0x80008009,0x8000000a,0x8000808b,0x800000000000008b,0x8000000000008089,0x8000000000008003,0x8000000000008002,0x8000000000000080,0x800a,0x800000008000000a,0x8000000080008081,0x8000000000008080,0x80000001,0x8000000080008008 };
        int[] rot = { 0,1,62,28,27, 36,44,6,55,20, 3,10,43,25,39, 41,45,15,21,8, 18,2,61,56,14 };
        int[] pi = { 0,10,20,5,15, 16,1,11,21,6, 7,17,2,12,22, 23,8,18,3,13, 14,24,9,19,4 };
        ulong Rol64(ulong x, int n) => n == 0 ? x : (x << n) | (x >> (64 - n));
        for (int round = 0; round < 24; round++)
        {
            var c = new ulong[5]; var d = new ulong[5];
            for (int x = 0; x < 5; x++) c[x] = a[x] ^ a[x + 5] ^ a[x + 10] ^ a[x + 15] ^ a[x + 20];
            for (int x = 0; x < 5; x++) d[x] = c[(x + 4) % 5] ^ Rol64(c[(x + 1) % 5], 1);
            for (int x = 0; x < 5; x++) for (int y = 0; y < 5; y++) a[x + 5 * y] ^= d[x];
            var b = new ulong[25];
            for (int x = 0; x < 5; x++) for (int y = 0; y < 5; y++)
                b[pi[x + 5 * y]] = Rol64(a[x + 5 * y], rot[x + 5 * y]);
            for (int x = 0; x < 5; x++) for (int y = 0; y < 5; y++)
                a[x + 5 * y] = b[x + 5 * y] ^ (~b[(x + 1) % 5 + 5 * y] & b[(x + 2) % 5 + 5 * y]);
            a[0] ^= rc[round];
        }
    }


    static byte[] Blake2(byte[] data, int outLen, bool is64)
    {
        // BLAKE2b/s unkeyed.
        ulong[] iv = { 0x6a09e667f3bcc908,0xbb67ae8584caa73b,0x3c6ef372fe94f82b,0xa54ff53a5f1d36f1,0x510e527fade682d1,0x9b05688c2b3e6c1f,0x1f83d9abfb41bd6b,0x5be0cd19137e2179 };
        int[] sigma = { 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15, 14,10,4,8,9,15,13,6,1,12,0,2,11,7,5,3, 11,8,12,0,5,2,15,13,10,14,3,6,7,1,9,4, 7,9,3,1,13,12,11,14,2,6,5,10,4,0,15,8, 9,0,5,7,2,4,10,15,14,1,11,12,6,8,3,13, 2,12,6,10,0,11,8,3,4,13,7,5,15,14,1,9, 12,5,1,15,14,13,4,10,0,7,6,3,9,2,8,11, 13,11,7,14,12,1,3,9,5,0,15,4,8,6,2,10, 6,15,14,9,11,3,0,8,12,2,13,7,1,4,10,5, 10,2,8,4,7,6,1,5,15,11,9,14,3,12,13,0 };
        if (!is64)
        {
            var h32 = new uint[8];
            for (int j = 0; j < 8; j++) h32[j] = (uint)(iv[j] >> 32);
            h32[0] ^= 0x01010000u ^ (uint)outLen;
            int blockLen = 64;
            for (int offset = 0; ; offset += blockLen)
            {
                int remaining = data.Length - offset;
                bool last = remaining <= blockLen;
                var block = new byte[blockLen];
                int take = Math.Min(remaining, blockLen);
                if (take > 0) Array.Copy(data, offset, block, 0, take);
                var m = new uint[16];
                for (int j = 0; j < 16; j++) m[j] = BitConverter.ToUInt32(block, j * 4);
                var v = new uint[16];
                Array.Copy(h32, v, 8);
                for (int j = 0; j < 8; j++) v[8 + j] = (uint)(iv[j] >> 32);
                v[12] ^= (uint)(offset + take);
                if (last) v[14] = ~v[14];
                uint Ror32(uint x, int n) => (x >> n) | (x << (32 - n));
                void G32(int a, int b, int c, int d, uint x, uint y)
                {
                    v[a] = v[a] + v[b] + x; v[d] = Ror32(v[d] ^ v[a], 16);
                    v[c] = v[c] + v[d]; v[b] = Ror32(v[b] ^ v[c], 12);
                    v[a] = v[a] + v[b] + y; v[d] = Ror32(v[d] ^ v[a], 8);
                    v[c] = v[c] + v[d]; v[b] = Ror32(v[b] ^ v[c], 7);
                }
                for (int round = 0; round < 10; round++)
                {
                    var s = sigma.Skip(round * 16).Take(16).ToArray();
                    G32(0,4,8,12,m[s[0]],m[s[1]]); G32(1,5,9,13,m[s[2]],m[s[3]]);
                    G32(2,6,10,14,m[s[4]],m[s[5]]); G32(3,7,11,15,m[s[6]],m[s[7]]);
                    G32(0,5,10,15,m[s[8]],m[s[9]]); G32(1,6,11,12,m[s[10]],m[s[11]]);
                    G32(2,7,8,13,m[s[12]],m[s[13]]); G32(3,4,9,14,m[s[14]],m[s[15]]);
                }
                for (int j = 0; j < 8; j++) h32[j] ^= v[j] ^ v[j + 8];
                if (last) break;
            }
            return h32.SelectMany(x => BitConverter.GetBytes(x)).Take(outLen).ToArray();
        }
        var h = (ulong[])iv.Clone();
        h[0] ^= 0x01010000u ^ (uint)outLen;
        int blen = 128;
        for (int offset = 0; ; offset += blen)
        {
            int remaining = data.Length - offset;
            bool last = remaining <= blen;
            var block = new byte[blen];
            int take = Math.Min(remaining, blen);
            if (take > 0) Array.Copy(data, offset, block, 0, take);
            var m = new ulong[16];
            for (int j = 0; j < 16; j++) m[j] = BitConverter.ToUInt64(block, j * 8);
            var v = new ulong[16];
            Array.Copy(h, v, 8); Array.Copy(iv, 0, v, 8, 8);
            v[12] ^= (ulong)(offset + take);
            if (last) v[14] = ~v[14];
            ulong Ror64(ulong x, int n) => (x >> n) | (x << (64 - n));
            void G64(int a, int b, int c, int d, ulong x, ulong y)
            {
                v[a] = v[a] + v[b] + x; v[d] = Ror64(v[d] ^ v[a], 32);
                v[c] = v[c] + v[d]; v[b] = Ror64(v[b] ^ v[c], 24);
                v[a] = v[a] + v[b] + y; v[d] = Ror64(v[d] ^ v[a], 16);
                v[c] = v[c] + v[d]; v[b] = Ror64(v[b] ^ v[c], 63);
            }
            for (int round = 0; round < 12; round++)
            {
                var s = sigma.Skip((round % 10) * 16).Take(16).ToArray();
                G64(0,4,8,12,m[s[0]],m[s[1]]); G64(1,5,9,13,m[s[2]],m[s[3]]);
                G64(2,6,10,14,m[s[4]],m[s[5]]); G64(3,7,11,15,m[s[6]],m[s[7]]);
                G64(0,5,10,15,m[s[8]],m[s[9]]); G64(1,6,11,12,m[s[10]],m[s[11]]);
                G64(2,7,8,13,m[s[12]],m[s[13]]); G64(3,4,9,14,m[s[14]],m[s[15]]);
            }
            for (int j = 0; j < 8; j++) h[j] ^= v[j] ^ v[j + 8];
            if (last) break;
        }
        return h.SelectMany(x => BitConverter.GetBytes(x)).Take(outLen).ToArray();
    }


    static byte[] Sm3(byte[] data)
    {
        uint[] iv = { 0x7380166f,0x4914b2b9,0x172442d7,0xda8a0600,0xa96f30bc,0x163138aa,0xe38dee4d,0xb0fb0e4e };
        var msg = new List<byte>(data) { 0x80 };
        while (msg.Count % 64 != 56) msg.Add(0);
        long bits = (long)data.Length * 8;
        for (int j = 7; j >= 0; j--) msg.Add((byte)(bits >> (j * 8)));
        uint Rol32(uint x, int n) => (x << n) | (x >> (32 - n));
        uint P0(uint x) => x ^ Rol32(x, 9) ^ Rol32(x, 17);
        uint P1(uint x) => x ^ Rol32(x, 15) ^ Rol32(x, 23);
        var h = (uint[])iv.Clone();
        for (int chunk = 0; chunk < msg.Count; chunk += 64)
        {
            var w = new uint[68];
            for (int j = 0; j < 16; j++)
                w[j] = (uint)(msg[chunk + j * 4] << 24 | msg[chunk + j * 4 + 1] << 16 | msg[chunk + j * 4 + 2] << 8 | msg[chunk + j * 4 + 3]);
            for (int j = 16; j < 68; j++)
                w[j] = P1(w[j - 16] ^ w[j - 9] ^ Rol32(w[j - 3], 15)) ^ Rol32(w[j - 13], 7) ^ w[j - 6];
            uint a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
            for (int j = 0; j < 64; j++)
            {
                uint t = j < 16 ? 0x79cc4519u : 0x7a879d8au;
                uint ss1 = Rol32(Rol32(a, 12) + e + Rol32(t, j % 32), 7);
                uint ss2 = ss1 ^ Rol32(a, 12);
                uint tt1 = (j < 16 ? a ^ b ^ c : (a & b) | (a & c) | (b & c)) + d + ss2 + (w[j] ^ w[j + 4]);
                uint tt2 = (j < 16 ? e ^ f ^ g : (e & f) | (~e & g)) + hh + ss1 + w[j];
                d = c; c = Rol32(b, 9); b = a; a = tt1;
                hh = g; g = Rol32(f, 19); f = e; e = P0(tt2);
            }
            h[0] ^= a; h[1] ^= b; h[2] ^= c; h[3] ^= d; h[4] ^= e; h[5] ^= f; h[6] ^= g; h[7] ^= hh;
        }
        return h.SelectMany(x => new[] { (byte)(x >> 24), (byte)(x >> 16), (byte)(x >> 8), (byte)x }).ToArray();
    }

    static byte[] Ripemd160(byte[] data)
    {
        var msg = new List<byte>(data) { 0x80 };
        while (msg.Count % 64 != 56) msg.Add(0);
        msg.AddRange(BitConverter.GetBytes((long)data.Length * 8));
        uint h0 = 0x67452301, h1 = 0xefcdab89, h2 = 0x98badcfe, h3 = 0x10325476, h4 = 0xc3d2e1f0;
        int[] r1 = { 0,1,2,3,4,5,6,7,8,9,10,11,12,13,14,15, 7,4,13,1,10,6,15,3,12,0,9,5,2,14,11,8, 3,10,14,4,9,15,8,1,2,7,0,6,13,11,5,12, 1,9,11,10,0,8,12,4,13,3,7,15,14,5,6,2, 4,0,5,9,7,12,2,10,14,1,3,8,11,6,15,13 };
        int[] r2 = { 5,14,7,0,9,2,11,4,13,6,15,8,1,10,3,12, 6,11,3,7,0,13,5,10,14,15,8,12,4,9,1,2, 15,5,1,3,7,14,6,9,11,8,12,2,10,0,4,13, 8,6,4,1,3,11,15,0,5,12,2,13,9,7,10,14, 12,15,10,4,1,5,8,7,6,2,13,14,0,3,9,11 };
        int[] s1 = { 11,14,15,12,5,8,7,9,11,13,14,15,6,7,9,8, 7,6,8,13,11,9,7,15,7,12,15,9,11,7,13,12, 11,13,6,7,14,9,13,15,14,8,13,6,5,12,7,5, 11,12,14,15,14,15,9,8,9,14,5,6,8,6,5,12, 9,15,5,11,6,8,13,12,5,12,13,14,11,8,5,6 };
        int[] s2 = { 8,9,9,11,13,15,15,5,7,7,8,11,14,14,12,6, 9,13,15,7,12,8,9,11,7,7,12,7,6,15,13,11, 9,7,15,11,8,6,6,14,12,13,5,14,13,13,7,5, 15,5,8,11,14,14,6,14,6,9,12,9,12,5,15,8, 8,5,12,9,12,5,14,6,8,13,6,5,15,13,11,11 };
        uint F(int j, uint x, uint y, uint z) => j switch
        {
            < 16 => x ^ y ^ z,
            < 32 => (x & y) | (~x & z),
            < 48 => (x | ~y) ^ z,
            < 64 => (x & z) | (y & ~z),
            _ => x ^ (y | ~z),
        };
        uint K1(int j) => j switch { < 16 => 0u, < 32 => 0x5a827999u, < 48 => 0x6ed9eba1u, < 64 => 0x8f1bbcdcu, _ => 0xa953fd4eu };
        uint K2(int j) => j switch { < 16 => 0x50a28be6u, < 32 => 0x5c4dd124u, < 48 => 0x6d703ef3u, < 64 => 0x7a6d76e9u, _ => 0u };
        for (int chunk = 0; chunk < msg.Count; chunk += 64)
        {
            var x = new uint[16];
            for (int j = 0; j < 16; j++) x[j] = BitConverter.ToUInt32(msg.ToArray(), chunk + j * 4);
            uint a1 = h0, b1 = h1, c1 = h2, d1 = h3, e1 = h4;
            uint a2 = h0, b2 = h1, c2 = h2, d2 = h3, e2 = h4;
            for (int j = 0; j < 80; j++)
            {
                uint t = Rol(a1 + F(j, b1, c1, d1) + x[r1[j]] + K1(j), s1[j]) + e1;
                a1 = e1; e1 = d1; d1 = Rol(c1, 10); c1 = b1; b1 = t;
                t = Rol(a2 + F(79 - j, b2, c2, d2) + x[r2[j]] + K2(j), s2[j]) + e2;
                a2 = e2; e2 = d2; d2 = Rol(c2, 10); c2 = b2; b2 = t;
            }
            uint t2 = h1 + c1 + d2;
            h1 = h2 + d1 + e2; h2 = h3 + e1 + a2; h3 = h4 + a1 + b2; h4 = h0 + b1 + c2; h0 = t2;
        }
        return BitConverter.GetBytes(h0).Concat(BitConverter.GetBytes(h1)).Concat(BitConverter.GetBytes(h2)).Concat(BitConverter.GetBytes(h3)).Concat(BitConverter.GetBytes(h4)).ToArray();
    }
}
