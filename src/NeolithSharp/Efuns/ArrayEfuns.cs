using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>Array and mapping efuns.</summary>
public static class ArrayEfuns
{
    public static void Register(EfunTable t)
    {
        t.Add("allocate", (i, a) => Allocate(i, Values.ToLong(a[0]), a.Length > 1 ? a[1] : null));
        t.Add("filter", (i, a) => FilterArray(i, a));
        t.Add("filter_array", (i, a) => FilterArray(i, a));
        t.Add("map", (i, a) => MapArray(i, a));
        t.Add("map_array", (i, a) => MapArray(i, a));
        t.Add("sort_array", (i, a) => SortArray(i, a));
        t.Add("member_array", (i, a) => MemberArray(i, a));
        t.Add("unique_array", (i, a) => UniqueArray(i, a));
        t.Add("unique_mapping", (i, a) => UniqueMapping(i, a));
        t.Add("keys", (i, a) => a[0] is LpcMapping m ? new LpcArray(m.Keys().ToArray()) : LpcArray.Empty);
        t.Add("values", (i, a) => a[0] is LpcMapping m ? new LpcArray(m.Values().ToArray()) : LpcArray.Empty);
        t.Add("map_delete", (i, a) => { if (a[0] is LpcMapping m) m.Remove(a[1]); return LpcValue.Zero; });
        t.Add("allocate_mapping", (i, a) => AllocateMapping((int)Values.ToLong(a[0]), a));
        t.Add("arrayp", (i, a) => Bool(a[0] is LpcArray));
        t.Add("mapp", (i, a) => Bool(a[0] is LpcMapping));
        t.Add("pointerp", (i, a) => Bool(a[0] is LpcArray));
        t.Add("sizeof_array", (i, a) => a[0] is LpcArray arr ? new LpcInt(arr.Length) : LpcValue.Zero);
        t.Add("copy", (i, a) => { if (a[0] is LpcMapping cm && cm.Count > i.Config.MaxMappingSize) throw new LpcRuntimeException("Mapping too large"); return DeepCopy(a[0]); });
        t.Add("deep_copy", (i, a) => DeepCopy(a[0]));
        t.Add("each", (i, a) => Each(i, a));
        t.Add("max", (i, a) => MinMax(a, true));
        t.Add("min", (i, a) => MinMax(a, false));
        t.Add("reverse_array", (i, a) => a[0] is LpcArray arr ? new LpcArray(System.Linq.Enumerable.Reverse(arr.Items).ToArray()) : LpcValue.Zero);
        t.Add("shuffle", (i, a) => Shuffle(i, a));
        t.Add("element_of", (i, a) => a[0] is LpcArray arr && arr.Length > 0 ? arr.Items[i.Loop.Random(arr.Length)] : throw new LpcRuntimeException("element_of: empty array"));
        t.Add("flat_array", (i, a) => FlatArray(a[0]));
        t.Add("array_union", (i, a) => SetOp(a, 0));
        t.Add("array_intersect", (i, a) => SetOp(a, 1));
        t.Add("array_difference", (i, a) => SetOp(a, 2));
        t.Add("array_xor", (i, a) => SetOp(a, 3));
        t.Add("array_subset", (i, a) => SetOp(a, 4));
        t.Add("array_sum", (i, a) => ArraySum(i, a));
    }

    static LpcValue Bool(bool b) => b ? new LpcInt(1) : LpcValue.Zero;

    static LpcValue Allocate(Interpreter i, long n, LpcValue fill)
    {
        if (n < 0 || n > i.Config.MaxArraySize)
            throw new LpcRuntimeException("Illegal array size " + n + " (max " + i.Config.MaxArraySize + ")");
        var arr = new LpcArray((int)n);
        if (fill is LpcFunction) for (int k = 0; k < n; k++) arr.Items[k] = Apply(i, fill, new LpcInt(k));
        else if (fill != null) for (int k = 0; k < n; k++) arr.Items[k] = fill;
        return arr;
    }

    static LpcValue AllocateMapping(int n, LpcValue[] a)
    {
        var m = new LpcMapping();
        if (a.Length > 1 && a[1] is LpcFunction f)
        {
            // allocate_mapping(n, (: key, value :)) -- not fully supported; returns empty
        }
        return m;
    }

    // map/filter fn forms: function, "name" (this_object), "name", ob|path, extras...
    static (LpcValue Fn, LpcValue[] Extras) ResolveMapFn(Interpreter i, LpcValue[] a)
    {
        if (a[1] is LpcString && a.Length > 2 && (a[2] is LpcObject || a[2] is LpcString))
        {
            var obj = a[2] is LpcObject ? a[2] : i.Objects.LoadObject(Values.ToText(a[2]), i.CurrentObject)?.Value;
            return (new LpcArray(new LpcValue[] { obj, a[1] }), a.Skip(3).ToArray());
        }
        return (a[1], a.Skip(2).ToArray());
    }

    static LpcValue FilterArray(Interpreter i, LpcValue[] a)
    {
        var (fn, extras) = ResolveMapFn(i, a);
        if (a[0] is LpcMapping m)
        {
            var outMap = new LpcMapping();
            foreach (var e in m.Entries())
                if (Apply(i, fn, new[] { e.Key, e.Value }.Concat(extras).ToArray()).IsTrue) outMap[e.Key] = e.Value;
            return outMap;
        }
        var arr = a[0] as LpcArray ?? throw new LpcRuntimeException("filter: first argument must be an array");
        var result = new List<LpcValue>();
        for (int k = 0; k < arr.Length; k++)
            if (Apply(i, fn, new[] { arr.Items[k] }.Concat(extras).ToArray()).IsTrue) result.Add(arr.Items[k]);
        return new LpcArray(result.ToArray());
    }

    static LpcValue MapArray(Interpreter i, LpcValue[] a)
    {
        var (fn, extras) = ResolveMapFn(i, a);
        if (a[0] is LpcMapping m)
        {
            var outMap = new LpcMapping();
            foreach (var e in m.Entries()) outMap[e.Key] = Apply(i, fn, new[] { e.Key, e.Value }.Concat(extras).ToArray());
            return outMap;
        }
        if (a[0] is LpcString str)
        {
            var outBytes = new List<byte>();
            foreach (var cl in Graphemes.Split(str.Bytes))
            {
                var clusterBytes = str.Bytes.AsSpan(cl.ByteOffset, cl.ByteLength).ToArray();
                int cp = Graphemes.Codepoints(clusterBytes) is { Count: > 0 } cps ? cps[0] : 0;
                long r = Values.ToLong(Apply(i, fn, new LpcValue[] { new LpcInt(cp) }.Concat(extras).ToArray()));
                if (r == 0) outBytes.AddRange(clusterBytes);
                else outBytes.AddRange(System.Text.Encoding.UTF8.GetBytes(char.ConvertFromUtf32((int)r)));
            }
            return new LpcString(outBytes.ToArray());
        }
        var arr = a[0] as LpcArray ?? throw new LpcRuntimeException("map: first argument must be an array or mapping");
        var res = new LpcValue[arr.Length];
        for (int k = 0; k < arr.Length; k++)
            res[k] = Apply(i, fn, new[] { arr.Items[k] }.Concat(extras).ToArray());
        return new LpcArray(res);
    }

    /// <summary>Invoke a function value: LpcFunction, efun name string, or object+name pair.</summary>
    public static LpcValue Apply(Interpreter i, LpcValue fn, params LpcValue[] args)
    {
        switch (fn)
        {
            case LpcFunction f: return i.CallFunctionValue(f, args);
            case LpcString s:
                if (i.Efuns.IsEfun(s.ToString())) return i.InvokeEfun(s.ToString(), args);
                i.NextOrigin = "efun";
                return i.CallFunction(i.CurrentObject, s.ToString(), args);
            case LpcArray pair when pair.Length == 2:
                {
                    var obj = i.Objects.ObjectFromValue(pair.Items[0]);
                    string name = Values.ToText(pair.Items[1]);
                    if (obj == null) throw new LpcRuntimeException("Bad function array target");
                    return i.CallOther(obj, name, args);
                }
            default:
                return fn;
        }
    }

    static LpcValue UniqueMapping(Interpreter i, LpcValue[] a)
    {
        var arr = a[0] as LpcArray ?? throw new LpcRuntimeException("unique_mapping: first argument must be an array");
        var order = new List<(LpcValue Key, List<LpcValue> List)>();
        foreach (var item in arr.Items)
        {
            LpcValue key;
            try { key = Apply(i, a[1], item); }
            catch (LpcRuntimeException e) when (a[1] is LpcString) { key = LpcValue.Zero; _ = e; }
            var entry = order.FirstOrDefault(e => e.Key is LpcArray or LpcMapping or LpcClass
                ? ReferenceEquals(e.Key, key) : Values.Equal(e.Key, key));
            if (entry.List == null) { entry = (key, new List<LpcValue>()); order.Add(entry); }
            entry.List.Insert(0, item);
        }
        var m = new LpcMapping();
        foreach (var e in order.OrderBy(e => e.Key, Comparer<LpcValue>.Create((x, y) => Values.Compare(x, y)))) m[e.Key] = new LpcArray(e.List.ToArray());
        return m;
    }

    static LpcValue SortArray(Interpreter i, LpcValue[] a)
    {
        var arr = a[0] as LpcArray ?? throw new LpcRuntimeException("sort_array: first argument must be an array");
        var items = arr.Items.ToArray();
        // sort_array(arr) / sort_array(arr, 0): natural order;
        // sort_array(arr, fn): the comparator returns <0, 0 or >0.
        if (a.Length > 1 && a[1] is not LpcInt)
        {
            var fn = a[1];
            for (int x = 1; x < items.Length; x++)
            {
                var cur = items[x]; int y = x - 1;
                while (y >= 0 && Values.ConvertToInt(Apply(i, fn, items[y], cur)) > 0) { items[y + 1] = items[y]; y--; }
                items[y + 1] = cur;
            }
        }
        else
        {
            // sort_array(arr, 1) ascending, (arr, -1) descending, (arr, 0) natural.
            long dir = a.Length > 1 ? Values.ToLong(a[1]) : 0;
            Array.Sort(items, (x, y) => dir < 0 ? Values.Compare(y, x) : Values.Compare(x, y));
        }
        return new LpcArray(items);
    }

    static LpcValue MemberArray(Interpreter i, LpcValue[] a)
    {
        // member_array(needle, haystack [, start]) -- second argument is the array.
        long startL = a.Length > 2 ? Values.ToLong(a[2]) : 0;
        if (a[1] is LpcString str)
        {
            if (startL > int.MaxValue) throw new LpcRuntimeException("member_array: start index out of range");
            int start = (int)startL;
            long needle = Values.ToLong(a[0]);
            if (needle < 0 || needle > 255) return new LpcInt(-1);
            for (int k = Math.Max(0, start); k < str.Bytes.Length; k++)
                if (str.Bytes[k] == needle) return new LpcInt(k);
            return new LpcInt(-1);
        }
        if (a[1] is LpcBuffer buf)
        {
            if (startL > int.MaxValue) throw new LpcRuntimeException("member_array: start index out of range");
            int start = (int)startL;
            long needle = Values.ToLong(a[0]);
            if (needle < 0 || needle > 255) return new LpcInt(-1);
            for (int k = Math.Max(0, start); k < buf.Length; k++)
                if (buf.Bytes[k] == needle) return new LpcInt(k);
            return new LpcInt(-1);
        }
        var arr = a[1] as LpcArray ?? throw new LpcRuntimeException("member_array: second argument must be an array");
        long flags = a.Length > 3 ? Values.ToLong(a[3]) : 0;
        bool reverse = (flags & 2) != 0, predicate = (flags & 4) != 0;
        bool Match(LpcValue v) => predicate ? Apply(i, a[0], v).IsTrue : Values.Equal(v, a[0]);
        if (reverse)
        {
            int hi = arr.Length - 1 - (int)Math.Max(0, startL);
            for (int k = hi; k >= 0; k--) if (Match(arr.Items[k])) return new LpcInt(k);
            return new LpcInt(-1);
        }
        if (startL >= arr.Length) return new LpcInt(-1);
        for (int k = (int)Math.Max(0, startL); k < arr.Length; k++)
            if (Match(arr.Items[k])) return new LpcInt(k);
        return new LpcInt(-1);
    }

    static LpcValue UniqueArray(Interpreter i, LpcValue[] a)
    {
        var arr = a[0] as LpcArray ?? throw new LpcRuntimeException("unique_array: first argument must be an array");
        var sep = a[1];
        var groups = new List<(LpcValue Key, LpcArray Items)>();
        foreach (var item in arr.Items)
        {
            var key = Values.Equal(sep, LpcValue.Zero) ? item : Apply(i, sep, item);
            int idx = groups.FindIndex(g => Values.Equal(g.Key, key));
            if (idx < 0) groups.Add((key, new LpcArray(new[] { item })));
            else groups[idx] = (groups[idx].Key, new LpcArray(groups[idx].Items.Items.Append(item).ToArray()));
        }
        return new LpcArray(groups.Select(g => (LpcValue)g.Items).ToArray());
    }

    static LpcValue Copy(LpcValue v) => v switch
    {
        LpcArray a => new LpcArray(a.Items.ToArray()),
        LpcMapping m => m.Copy(),
        LpcBuffer b => new LpcBuffer(b.Bytes.ToArray()),
        _ => v,
    };

    // FluffOS copy() is a deep copy with a nesting depth cap.
    static LpcValue DeepCopy(LpcValue v, int depth = 0)
    {
        if (depth > 100) throw new LpcRuntimeException("copy: structure nested too deep");
        return v switch
        {
            LpcArray a => new LpcArray(a.Items.Select(e => DeepCopy(e, depth + 1)).ToArray()),
            LpcMapping m => DeepCopyMapping(m, depth),
            LpcBuffer b => new LpcBuffer(b.Bytes.ToArray()),
            LpcClass c => new LpcClass(c.Name, c.Fields.Select(e => DeepCopy(e, depth + 1)).ToArray()),
            _ => v,
        };
    }

    static LpcMapping DeepCopyMapping(LpcMapping m, int depth)
    {
        var outMap = new LpcMapping();
        foreach (var e in m.Entries()) outMap[DeepCopy(e.Key, depth + 1)] = DeepCopy(e.Value, depth + 1);
        return outMap;
    }

    static LpcValue Each(Interpreter i, LpcValue[] a)
    {
        var m = a[0] as LpcMapping;
        if (m == null) return LpcArray.Empty;
        var entries = m.Entries();
        int index = i.NextEachIndex(m);
        if (index >= entries.Count) return LpcArray.Empty;
        var e = entries[index];
        return new LpcArray(new[] { e.Key, e.Value });
    }

    static LpcValue MinMax(LpcValue[] a, bool max)
    {
        if (a[0] is LpcArray arr)
        {
            if (arr.Length == 0) throw new LpcRuntimeException((max ? "max" : "min") + ": empty array");
            int bestIdx = 0;
            for (int k = 1; k < arr.Length; k++)
            {
                int c = Values.Compare(arr.Items[k], arr.Items[bestIdx]);
                if (max ? c > 0 : c < 0) bestIdx = k;
            }
            if (a.Length > 1 && Values.ToLong(a[1]) != 0) return new LpcInt(bestIdx);
            return arr.Items[bestIdx];
        }
        if (a.Length >= 2)
        {
            int c = Values.Compare(a[0], a[1]);
            return max ? (c >= 0 ? a[0] : a[1]) : (c <= 0 ? a[0] : a[1]);
        }
        return a.Length > 0 ? a[0] : LpcValue.Zero;
    }

    static LpcValue Shuffle(Interpreter i, LpcValue[] a)
    {
        var arr = a[0] as LpcArray;
        if (arr == null) return LpcValue.Zero;
        var items = arr.Items.ToArray();
        for (int k = items.Length - 1; k > 0; k--)
        {
            int j = i.Loop.Random(k + 1);
            (items[k], items[j]) = (items[j], items[k]);
        }
        return new LpcArray(items);
    }

    static LpcValue FlatArray(LpcValue v)
    {
        if (v is not LpcArray arr) return v;
        var result = new List<LpcValue>();
        foreach (var item in arr.Items)
        {
            if (item is LpcArray inner) result.AddRange(inner.Items);
            else result.Add(item);
        }
        return new LpcArray(result.ToArray());
    }

    static LpcValue SetOp(LpcValue[] a, int op)
    {
        var x = a[0] as LpcArray ?? LpcArray.Empty;
        var y = a[1] as LpcArray ?? LpcArray.Empty;
        bool Contains(LpcArray arr, LpcValue v) => arr.Items.Any(it => Values.Equal(it, v));
        var result = new List<LpcValue>();
        switch (op)
        {
            case 0: // union
                result.AddRange(x.Items);
                foreach (var v in y.Items) if (!Contains(new LpcArray(result.ToArray()), v)) result.Add(v);
                break;
            case 1: // intersect
                foreach (var v in x.Items) if (Contains(y, v) && !Contains(new LpcArray(result.ToArray()), v)) result.Add(v);
                break;
            case 2: // difference
                foreach (var v in x.Items) if (!Contains(y, v) && !Contains(new LpcArray(result.ToArray()), v)) result.Add(v);
                break;
            case 3: // xor
                foreach (var v in x.Items) if (!Contains(y, v) && !Contains(new LpcArray(result.ToArray()), v)) result.Add(v);
                foreach (var v in y.Items) if (!Contains(x, v) && !Contains(new LpcArray(result.ToArray()), v)) result.Add(v);
                break;
            case 4: // subset
                foreach (var v in x.Items) if (!Contains(y, v)) return LpcValue.Zero;
                return new LpcInt(1);
        }
        return new LpcArray(result.ToArray());
    }

    static LpcValue ArraySum(Interpreter i, LpcValue[] a)
    {
        var arr = a[0] as LpcArray;
        if (arr == null || arr.Length == 0) return LpcValue.Zero;
        LpcValue acc = arr.Items[0];
        for (int k = 1; k < arr.Length; k++) acc = i.AddValues(acc, arr.Items[k]);
        return acc;
    }
}
