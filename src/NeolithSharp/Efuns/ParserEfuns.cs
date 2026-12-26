using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>Parser package: verb rules (OBJ/WRD/STR patterns) dispatched to
/// can_/direct_/do_ applies on the parsing object.</summary>
public static class ParserEfuns
{
    sealed class Rules
    {
        public Dictionary<string, List<string>> Verbs = new();
        public Dictionary<string, string> Synonyms = new();
    }

    static readonly Dictionary<LpcObjectInstance, Rules> ByObject = new();

    static Rules For(LpcObjectInstance obj)
    {
        if (!ByObject.TryGetValue(obj, out var r)) ByObject[obj] = r = new Rules();
        return r;
    }

    public static void Register(EfunTable t)
    {
        t.Add("parse_init", (i, a) =>
        {
            if (i.CurrentObject != null) For(i.CurrentObject);
            return LpcValue.Zero;
        });
        t.Add("parse_add_rule", (i, a) =>
        {
            var rules = For(i.CurrentObject);
            string verb = Values.ToText(a[0]);
            string pattern = a.Length > 1 ? Values.ToText(a[1]) : "";
            if (!rules.Verbs.TryGetValue(verb, out var list)) rules.Verbs[verb] = list = new List<string>();
            if (!list.Contains(pattern)) list.Add(pattern);
            return LpcValue.Zero;
        });
        t.Add("parse_add_synonym", (i, a) =>
        {
            var rules = For(i.CurrentObject);
            string syn = Values.ToText(a[0]);
            string verb = Values.ToText(a[1]);
            if (!rules.Verbs.ContainsKey(verb))
                throw new LpcRuntimeException("parse_add_synonym: unknown verb " + verb);
            rules.Synonyms[syn] = verb;
            return LpcValue.Zero;
        });
        t.Add("parse_remove", (i, a) =>
        {
            var rules = For(i.CurrentObject);
            rules.Verbs.Remove(Values.ToText(a[0]));
            return LpcValue.Zero;
        });
        t.Add("parse_refresh", (i, a) => LpcValue.Zero);
        t.Add("parse_dump", (i, a) =>
        {
            var sb = new StringBuilder();
            foreach (var (obj, rules) in ByObject)
                foreach (var (verb, patterns) in rules.Verbs)
                    foreach (var p in patterns)
                        sb.Append(obj.ObjectName).Append(": ").Append(verb).Append(' ').Append(p).Append('\n');
            return new LpcString(sb.ToString());
        });
        t.Add("parse_my_rules", (i, a) =>
        {
            var obj = a[0] is LpcObject ov ? ov.Runtime as LpcObjectInstance : i.CurrentObject;
            string verb = Values.ToText(a[1]);
            if (obj == null || !ByObject.TryGetValue(obj, out var rules)) return LpcValue.Zero;
            if (rules.Synonyms.TryGetValue(verb, out var real)) verb = real;
            if (!rules.Verbs.TryGetValue(verb, out var patterns)) return LpcValue.Zero;
            return new LpcArray(patterns.Select(p => (LpcValue)new LpcString(p)).ToArray());
        });
        t.Add("parse_sentence", (i, a) => ParseSentence(i, a));
    }

    static LpcValue ParseSentence(Interpreter i, LpcValue[] a)
    {
        string sentence = Values.ToText(a[0]);
        var objects = a.Length > 2 && a[2] is LpcArray arr
            ? arr.Items.OfType<LpcObject>().Select(o => o.Runtime as LpcObjectInstance).Where(o => o != null).ToList()
            : i.CurrentObject?.Inventory.ToList() ?? new List<LpcObjectInstance>();
        var words = sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return LpcValue.Zero;
        string verb = words[0];
        var self = i.CurrentObject;
        if (self == null || !ByObject.TryGetValue(self, out var rules)) return LpcValue.Zero;
        if (rules.Synonyms.TryGetValue(verb, out var real)) verb = real;
        if (!rules.Verbs.TryGetValue(verb, out var patterns)) return LpcValue.Zero;

        foreach (var pattern in patterns)
        {
            var tokens = pattern.Length == 0 ? Array.Empty<string>() : pattern.Split(' ');
            var args = new List<LpcValue>();
            int w = 1;
            bool ok = true;
            foreach (var token in tokens)
            {
                switch (token)
                {
                    case "STR":
                        if (w >= words.Length) { ok = false; break; }
                        args.Add(new LpcString(string.Join(" ", words.Skip(w))));
                        w = words.Length;
                        break;
                    case "WRD":
                        if (w >= words.Length) { ok = false; break; }
                        args.Add(new LpcString(words[w++]));
                        break;
                    case "OBJ":
                    case "LIV":
                        if (w >= words.Length) { ok = false; break; }
                        var match = objects.FirstOrDefault(o => MatchesId(i, o, words[w]) &&
                            (token != "LIV" || IsLiving(i, o)));
                        if (match == null) { ok = false; break; }
                        args.Add(match.Value);
                        w++;
                        break;
                    default:
                        if (w >= words.Length || words[w] != token) { ok = false; break; }
                        w++;
                        break;
                }
                if (!ok) break;
            }
            if (!ok || w != words.Length) continue;

            string suffix = tokens.Length == 0 ? "" : "_" + string.Join("_", tokens.Select(x => x.ToLowerInvariant()));
            bool sawCanDirect = false, sawDo = false;
            foreach (var prefix in new[] { "can_", "direct_", "do_" })
            {
                string fn = prefix + verb + suffix;
                if (!i.HasFunction(self, fn)) continue;
                if (prefix == "do_") sawDo = true; else sawCanDirect = true;
                LpcValue result;
                try { result = i.CallFunction(self, fn, args.ToArray()); }
                catch { return LpcValue.Zero; }
                // can_/direct_ gate the match; do_ runs for effect and its
                // return value does not un-match the sentence.
                if (prefix != "do_" && (result == null || !result.IsTrue)) { ok = false; break; }
            }
            if (ok)
            {
                if (!sawDo && sawCanDirect)
                    throw new LpcRuntimeException("*Parse accepted, but no do_* function found.\n");
                return new LpcInt(1);
            }
        }
        return LpcValue.Zero;
    }

    static bool IsLiving(Interpreter i, LpcObjectInstance o)
    {
        if (!i.HasFunction(o, "is_living")) return false;
        try
        {
            var r = i.CallFunction(o, "is_living");
            return r is LpcInt li && li.Value != 0 || r is LpcString;
        }
        catch { return false; }
    }

    static bool MatchesId(Interpreter i, LpcObjectInstance obj, string word)
    {
        if (i.HasFunction(obj, "parse_command_id_list"))
        {
            var ids = i.CallFunction(obj, "parse_command_id_list");
            if (ids is LpcArray arr && arr.Items.Any(v => Values.ToText(v) == word)) return true;
        }
        if (i.HasFunction(obj, "id"))
        {
            var r = i.CallFunction(obj, "id", new LpcString(word));
            if (r != null && r.IsTrue) return true;
        }
        return false;
    }
}
