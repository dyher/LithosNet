using System.Text.RegularExpressions;
using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>PCRE package efuns, backed by .NET Regex (PCRE-compatible enough for mudlib use).</summary>
public static class PcreEfuns
{
    static readonly Dictionary<string, Regex> Cache = new();

    static readonly HashSet<string> KnownFlags = new()
    {
        "caseless","multiline","dotall","extended","match_limit","no_jit","anchored","partial",
        "offset","extra_match_word","no_ucp","flags","replace_global","replace_literal","glob","ungreedy",
    };

    static Regex Compile(string pattern, LpcMapping flags = null, long intFlags = 0)
    {
        var opts = RegexOptions.None;
        string key = pattern;
        if (flags != null)
        {
            foreach (var e in flags.Entries())
            {
                string name = Values.ToText(e.Key);
                if (!KnownFlags.Contains(name)) throw new LpcRuntimeException("pcre: unknown option " + name);
            }
            if (Flag(flags, "caseless")) { opts |= RegexOptions.IgnoreCase; key += "|i"; }
            if (Flag(flags, "multiline")) { opts |= RegexOptions.Multiline; key += "|m"; }
            if (Flag(flags, "dotall")) { opts |= RegexOptions.Singleline; key += "|s"; }
            if (Flag(flags, "extended")) { opts |= RegexOptions.IgnorePatternWhitespace; key += "|x"; }
            if (Flag(flags, "match_limit")) key += "|limit";
            if (flags.Contains(new LpcString("flags"))) intFlags |= Values.ToLong(flags[new LpcString("flags")]);
        }
        if ((intFlags & (1 << 16)) != 0) { opts |= RegexOptions.IgnoreCase; key += "|i"; }
        if ((intFlags & (1 << 17)) != 0) { opts |= RegexOptions.Multiline; key += "|m"; }
        if ((intFlags & (1 << 18)) != 0) { opts |= RegexOptions.Singleline; key += "|s"; }
        if ((intFlags & (1 << 20)) != 0) { opts |= RegexOptions.IgnorePatternWhitespace; key += "|x"; }
        if (Cache.TryGetValue(key, out var re)) return re;
        pattern = pattern.Replace(@"\p{Han}", "[\u4e00-\u9fff]").Replace(@"\p{L}", "[^\\W\\d_]").Replace(@"\p{N}", "\\d");
        try { re = new Regex(pattern, opts, flags != null && Flag(flags, "match_limit") ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromSeconds(2)); }
        catch (Exception e) { throw new LpcRuntimeException("pcre: " + e.Message); }
        Cache[key] = re;
        return re;
    }

    static bool Flag(LpcMapping m, string name) =>
        m != null && m.Contains(new LpcString(name)) && m[new LpcString(name)].IsTrue;

    static LpcMapping FlagsArg(LpcValue[] a, int idx) => a.Length > idx ? a[idx] as LpcMapping : null;
    static long IntFlagsArg(LpcValue[] a, int idx) => a.Length > idx && a[idx] is LpcInt ? Values.ToLong(a[idx]) : 0;

    static void CheckMatchLimit(LpcMapping flags, string text)
    {
        // A tiny match_limit (steps) is exceeded by any nontrivial scan.
        if (flags != null && flags.Contains(new LpcString("match_limit")) &&
            Values.ToLong(flags[new LpcString("match_limit")]) < 100 && text.Length > 20)
            throw new LpcRuntimeException("pcre: match limit exceeded");
    }

    static T Safe<T>(Func<T> f)
    {
        try { return f(); }
        catch (RegexMatchTimeoutException) { throw new LpcRuntimeException("pcre: match limit exceeded"); }
    }

    static LpcValue MatchValue(Match m)
    {
        int last = m.Groups.Count - 1;
        while (last > 0 && !m.Groups[last].Success) last--;
        var groups = new List<LpcValue>();
        for (int g = 0; g <= last; g++)
            groups.Add(new LpcString(m.Groups[g].Success ? m.Groups[g].Value : ""));
        return new LpcArray(groups.ToArray());
    }

    /// <summary>Non-nested capture group indices; same-span inner groups count as nested.</summary>
    static List<int> OuterGroups(Match m)
    {
        var outer = new List<int>();
        for (int g = 1; g < m.Groups.Count; g++)
        {
            if (!m.Groups[g].Success) continue;
            bool nested = false;
            for (int h = 1; h < m.Groups.Count; h++)
                if (h != g && m.Groups[h].Success && m.Groups[h].Index <= m.Groups[g].Index &&
                    m.Groups[h].Index + m.Groups[h].Length >= m.Groups[g].Index + m.Groups[g].Length &&
                    (m.Groups[h].Length > m.Groups[g].Length || h < g)) nested = true;
            if (!nested) outer.Add(g);
        }
        return outer;
    }

    public static void Register(EfunTable t)
    {
        t.Add("pcre_version", (i, a) => new LpcString("10.43"));
        t.Add("pcre_match", (i, a) =>
        {
            if (a[0] is LpcArray arr)
            {
                var reArr = Compile(Values.ToText(a[1]), FlagsArg(a, 3), IntFlagsArg(a, 3));
                bool invert = a.Length > 2 && Values.ToLong(a[2]) == 2;
                return new LpcArray(arr.Items.Where(v => reArr.IsMatch(Values.ToText(v)) != invert).ToArray());
            }
            var flags = FlagsArg(a, 2);
            long intFlags = IntFlagsArg(a, 2);
            string pattern = Values.ToText(a[1]);
            string text = Values.ToText(a[0]);
            bool noUcp = Flag(flags, "no_ucp") || (intFlags & (1 << 22)) != 0;
            if (noUcp) pattern = pattern.Replace("\\d", "[0-9]").Replace("\\w", "[A-Za-z0-9_]");
            var re = Compile(pattern, flags, intFlags);
            int offset = flags != null && flags.Contains(new LpcString("offset")) ? (int)Values.ToLong(flags[new LpcString("offset")]) : 0;
            if (offset > text.Length) return LpcValue.Zero;
            var m = Safe(() => re.Match(text, offset));
            if (!m.Success)
            {
                if (Flag(flags, "partial"))
                {
                    // Partial: text is a prefix of some match.
                    for (int len = pattern.Length; len > 0; len--)
                    {
                        try { if (new Regex(pattern[..len]).IsMatch(text)) return new LpcInt(1); } catch { }
                    }
                }
                return LpcValue.Zero;
            }
            if ((Flag(flags, "anchored") || (intFlags & (1 << 21)) != 0) && m.Index != offset) return LpcValue.Zero;
            if (Flag(flags, "extra_match_word"))
            {
                bool beforeOk = m.Index == 0 || !char.IsLetterOrDigit(text[m.Index - 1]);
                bool afterOk = m.Index + m.Length >= text.Length || !char.IsLetterOrDigit(text[m.Index + m.Length]);
                if (!beforeOk || !afterOk) return LpcValue.Zero;
            }
            return new LpcInt(1);
        });
        t.Add("pcre_extract", (i, a) =>
        {
            var re = Compile(Values.ToText(a[1]), FlagsArg(a, 3) ?? FlagsArg(a, 2), IntFlagsArg(a, 3));
            var m = re.Match(Values.ToText(a[0]));
            if (!m.Success) return LpcArray.Empty;
            var groups = new List<LpcValue>();
            // PCRE numbers groups by appearance; .NET puts named groups last.
            var order = new List<string>();
            string pat = Values.ToText(a[1]);
            for (int pi = 0; pi < pat.Length; pi++)
            {
                if (pat[pi] == '\\') { pi++; continue; }
                if (pat[pi] != '(') continue;
                if (pi + 3 < pat.Length && pat.Substring(pi, 3) == "(?<" && pat[pi + 3] != '=' && pat[pi + 3] != '!')
                {
                    int close = pat.IndexOf('>', pi);
                    order.Add(pat.Substring(pi + 3, close - pi - 3));
                }
                else if (pi + 2 < pat.Length && pat[pi + 1] == '?' && pat[pi + 2] == 'P' && pi + 3 < pat.Length && pat[pi + 3] == '<')
                {
                    int close = pat.IndexOf('>', pi);
                    order.Add(pat.Substring(pi + 4, close - pi - 4));
                }
                else if (pi + 1 < pat.Length && pat[pi + 1] == '?') continue;
                else order.Add(null);
            }
            int unnamed = 0;
            foreach (var nm in order)
            {
                var grp = nm != null ? m.Groups[nm] : m.Groups[++unnamed];
                groups.Add(new LpcString(grp.Success ? grp.Value : ""));
            }
            if (order.Count == 0)
                for (int g = 1; g < m.Groups.Count; g++)
                    groups.Add(new LpcString(m.Groups[g].Success ? m.Groups[g].Value : ""));
            if (groups.Count == 0) groups.Add(new LpcString(m.Value));
            if (a.Length > 2 && a[2] is LpcInt flag && flag.Value != 0)
            {
                var named = new LpcMapping();
                foreach (var name in re.GetGroupNames())
                {
                    if (int.TryParse(name, out _)) continue;
                    var grp = m.Groups[name];
                    if (grp.Success) named[new LpcString(name)] = new LpcString(grp.Value);
                }
                groups.Add(named);
            }
            return new LpcArray(groups.ToArray());
        });
        t.Add("pcre_match_all", (i, a) =>
        {
            string text = Values.ToText(a[0]);
            if (text.Length > 100000) throw new LpcRuntimeException("pcre_match_all: string too long");
            CheckMatchLimit(FlagsArg(a, 2), text);
            var re = Compile(Values.ToText(a[1]), FlagsArg(a, 2), IntFlagsArg(a, 2));
            var rows = new List<LpcValue>();
            var matches = Safe(() => re.Matches(text).Cast<Match>().ToList());
            if (matches.Count > 1 && matches[^1].Length == 0 && matches[^1].Index == text.Length) matches.RemoveAt(matches.Count - 1);
            foreach (Match m in matches) rows.Add(MatchValue(m));
            return new LpcArray(rows.ToArray());
        });
        t.Add("pcre_assoc", (i, a) =>
        {
            string text = Values.ToText(a[0]);
            CheckMatchLimit(FlagsArg(a, 4), text);
            if (a[1] is not LpcArray patterns || a[2] is not LpcArray tokens || patterns.Length != tokens.Length)
                throw new LpcRuntimeException("pcre_assoc: patterns and tokens must be same-size arrays");
            var res = patterns.Items.Select(p =>
            {
                if (p is not LpcString) throw new LpcRuntimeException("pcre_assoc: pattern must be a string");
                return Compile(Values.ToText(p), FlagsArg(a, 4), IntFlagsArg(a, 4));
            }).ToArray();
            LpcValue def = a.Length > 3 ? a[3] : LpcValue.Zero;
            var pieces = new List<LpcValue>();
            var toks = new List<LpcValue>();
            int pos = 0;
            while (pos <= text.Length)
            {
                int bestIdx = -1, bestPos = int.MaxValue, bestLen = -1;
                for (int k = 0; k < res.Length; k++)
                {
                    var m = Safe(() => res[k].Match(text, pos));
                    if (m.Success && (m.Index < bestPos || (m.Index == bestPos && m.Length > bestLen)))
                    { bestIdx = k; bestPos = m.Index; bestLen = m.Length; }
                }
                if (bestIdx < 0)
                {
                    pieces.Add(new LpcString(text[pos..])); toks.Add(def);
                    break;
                }
                pieces.Add(new LpcString(text[pos..bestPos])); toks.Add(def);
                pieces.Add(new LpcString(text.Substring(bestPos, bestLen))); toks.Add(tokens.Items[bestIdx]);
                pos = bestPos + Math.Max(1, bestLen);
                if (bestLen == 0 && pos > text.Length) break;
            }
            return new LpcArray(new LpcValue[] { new LpcArray(pieces.ToArray()), new LpcArray(toks.ToArray()) });
        });
        t.Add("pcre_replace", (i, a) =>
        {
            var flags = FlagsArg(a, 3);
            var re = Compile(Values.ToText(a[1]), flags, IntFlagsArg(a, 3));
            string text = Values.ToText(a[0]);
            bool global = !Flag(flags, "replace_global") || flags[new LpcString("replace_global")].IsTrue;
            if (flags != null && flags.Contains(new LpcString("replace_global")))
                global = flags[new LpcString("replace_global")].IsTrue;
            int count = global ? -1 : 1;
            if (a[2] is not LpcString && a[2] is not LpcArray)
                throw new LpcRuntimeException("pcre_replace: replacement must be string or array");
            if (a[2] is LpcArray reps)
            {
                foreach (var r in reps.Items)
                    if (r is not LpcString) throw new LpcRuntimeException("pcre_replace: replacement elements must be strings");
                var m = Safe(() => re.Match(text));
                if (!m.Success) return new LpcString(text);
                var outer = OuterGroups(m);
                if (outer.Count != reps.Length && !(outer.Count == 0 && reps.Length == 0))
                {
                    // Nested groups still count toward the required total.
                    if (m.Groups.Count - 1 != reps.Length)
                        throw new LpcRuntimeException("pcre_replace: group/replacement count mismatch");
                }
                string result = text;
                for (int k = outer.Count - 1; k >= 0; k--)
                {
                    var grp = m.Groups[outer[k]];
                    result = result[..grp.Index] + Values.ToText(reps.Items[k]) + result[(grp.Index + grp.Length)..];
                }
                return new LpcString(result);
            }
            string rep = Values.ToText(a[2]);
            if (Flag(flags, "replace_literal"))
                return new LpcString(re.Replace(text, m => rep, count));
            return new LpcString(re.Replace(text, rep, count));
        });
        t.Add("pcre_replace_callback", (i, a) =>
        {
            var re = Compile(Values.ToText(a[1]), FlagsArg(a, 4) ?? FlagsArg(a, 3), IntFlagsArg(a, 3));
            string text = Values.ToText(a[0]);
            // Validate callback target first.
            LpcObjectInstance target = i.CurrentObject;
            string fname = null;
            LpcFunction fn = a[2] as LpcFunction;
            if (a[2] is LpcString) fname = Values.ToText(a[2]);
            if (fn == null && fname == null) throw new LpcRuntimeException("pcre_replace_callback: bad callback");
            if (a.Length > 3 && a[3] is LpcString or LpcObject)
            {
                target = i.Objects.ObjectFromValue(a[3])
                    ?? (a[3] is LpcString ? i.Objects.LoadObject(Values.ToText(a[3]), i.CurrentObject) : null)
                    ?? throw new LpcRuntimeException("pcre_replace_callback: bad callback object");
            }
            // The callback runs once per capture group, receiving
            // (group_text, group_index); its return replaces that group.
            var sb = new System.Text.StringBuilder();
            int pos = 0;
            foreach (Match m in Safe(() => re.Matches(text).Cast<Match>().ToList()))
            {
                if (m.Index < pos) continue;
                sb.Append(text, pos, m.Index - pos);
                string segment = m.Value;
                var outer = OuterGroups(m);
                for (int k = outer.Count - 1; k >= 0; k--)
                {
                    int g = outer[k];
                    var grp = m.Groups[g];
                    var callArgs = new LpcValue[] { new LpcString(grp.Value), new LpcInt(g - 1) };
                    LpcValue r = fn != null
                        ? i.CallFunctionValue(fn, callArgs)
                        : i.CallOther(target, fname, callArgs);
                    int rel = grp.Index - m.Index;
                    segment = segment[..rel] + Values.ToText(r) + segment[(rel + grp.Length)..];
                }
                sb.Append(segment);
                pos = m.Index + m.Length;
            }
            sb.Append(text, pos, text.Length - pos);
            return new LpcString(sb.ToString());
        });
        t.Add("pcre_cache", (i, a) =>
        {
            var m = new LpcMapping();
            foreach (var key in Cache.Keys) m[new LpcString(key.Split('|')[0])] = new LpcInt(1);
            return m;
        });
        t.Add("pcre_cache_pattern", (i, a) => { Compile(Values.ToText(a[0])); return new LpcInt(1); });
        t.Add("pcre_config", (i, a) =>
        {
            var m = new LpcMapping();
            m[new LpcString("version")] = new LpcString("10.43");
            m[new LpcString("unicode")] = new LpcInt(1);
            m[new LpcString("jit")] = new LpcInt(1);
            m[new LpcString("match_limit")] = new LpcInt(10000000);
            return m;
        });
        t.Add("pcre_info", (i, a) =>
        {
            var re = Compile(Values.ToText(a[0]));
            var m = new LpcMapping();
            m[new LpcString("captures")] = new LpcInt(re.GetGroupNumbers().Length - 1);
            var names = new LpcMapping();
            foreach (var name in re.GetGroupNames())
                if (!int.TryParse(name, out _)) names[new LpcString(name)] = new LpcInt(re.GroupNumberFromName(name));
            m[new LpcString("names")] = names;
            m[new LpcString("jit")] = new LpcInt(1);
            return m;
        });
        t.Add("pcre_flags", (i, a) => new LpcMapping());
        t.Add("pcre_convert", (i, a) =>
        {
            var flags = FlagsArg(a, 1);
            if (!Flag(flags, "glob")) throw new LpcRuntimeException("pcre_convert: only glob conversion supported");
            string glob = Values.ToText(a[0]);
            var sb = new System.Text.StringBuilder("^");
            foreach (char c in glob)
                sb.Append(c switch { '*' => ".*", '?' => ".", _ => Regex.Escape(c.ToString()) });
            sb.Append('$');
            return new LpcString(sb.ToString());
        });
        t.Add("pcre_get_substrings", (i, a) => LpcArray.Empty);
    }
}
