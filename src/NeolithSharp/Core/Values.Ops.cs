namespace NeolithSharp.Core;

/// <summary>Comparison and conversion helpers shared by the VM and efuns.</summary>
public static class Values
{
    /// <summary>
    /// Type-tag-aware equality for set operations and mapping keys: int 0 and
    /// float 0.0 are DISTINCT (FluffOS alist_cmp breaks ties on the type tag),
    /// while same-kind values compare as with <see cref="Equal"/>.
    /// </summary>
    public static bool StrictEqual(LpcValue a, LpcValue b)
    {
        if (a is LpcInt && b is LpcFloat) return false;
        if (a is LpcFloat && b is LpcInt) return false;
        return Equal(a, b);
    }

    /// <summary>
    /// The == / != operators: like <see cref="Equal"/> but int/float compare
    /// numerically (0.0 == 0). Mapping keys and constant pools keep the
    /// type-strict <see cref="Equal"/> so 0 and 0.0 stay distinct there.
    /// </summary>
    public static bool EqualOperator(LpcValue a, LpcValue b)
    {
        // Only zero crosses the int/float line: 0.0 == 0, but 1.0 != 1.
        if (a is LpcInt ai && b is LpcFloat bf) return ai.Value == 0 && bf.Value == 0.0;
        if (a is LpcFloat af && b is LpcInt bi) return af.Value == 0.0 && bi.Value == 0;
        if (a is LpcUndefined && b is LpcFloat bf2) return bf2.Value == 0.0;
        if (b is LpcUndefined && a is LpcFloat af2) return af2.Value == 0.0;
        return Equal(a, b);
    }

    /// <summary>Type-strict equality for mapping keys / constant pools: 0.0 != 0.</summary>
    public static bool Equal(LpcValue a, LpcValue b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is LpcInt ai && b is LpcInt bi) return ai.Value == bi.Value;
        if (a is LpcFloat af && b is LpcFloat bf) return af.Value == bf.Value;
        // FluffOS == is type-strict for numbers: 0.0 != 0, 1.0 != 1.
        if (a is LpcUndefined && b is LpcInt bi2) return bi2.Value == 0;
        if (b is LpcUndefined && a is LpcInt ai2) return ai2.Value == 0;
        if (a is LpcString s1 && b is LpcString s2) return s1.ByteEquals(s2);
        // LPC == on aggregates is identity (empty array/mapping are shared).
        if (a is LpcArray ar1 && b is LpcArray ar2)
            return ar1.Length == 0 && ar2.Length == 0;
        if (a is LpcObject o1 && b is LpcObject o2) return ReferenceEquals(o1, o2);
        if (a is LpcObject od && od.Destructed && b is LpcInt iz) return iz.Value == 0;
        if (b is LpcObject od2 && od2.Destructed && a is LpcInt iz2) return iz2.Value == 0;
        if (a is LpcFunction f1 && b is LpcFunction f2) return !f1.IsBoundCopy && !f2.IsBoundCopy && f1.BoundArgs.Length == 0 && f2.BoundArgs.Length == 0 && !f1.Name.StartsWith("__expr") && !f1.Name.StartsWith("__lambda") && ReferenceEquals(f1.Owner, f2.Owner) && f1.Name == f2.Name && ReferenceEquals(f1.Target, f2.Target);
        if (a is LpcMapping m1 && b is LpcMapping m2)
            return m1.Count == 0 && m2.Count == 0;
        if (a is LpcClass c1 && b is LpcClass c2)
        {
            if (c1.Name != c2.Name || c1.Fields.Length != c2.Fields.Length) return false;
            for (int i = 0; i < c1.Fields.Length; i++) if (!Equal(c1.Fields[i], c2.Fields[i])) return false;
            return true;
        }
        if (a is LpcBuffer buf1 && b is LpcBuffer buf2) return buf1.Bytes.AsSpan().SequenceEqual(buf2.Bytes);
        return false;
    }

    /// <summary>
    /// Ordering for "<", ">", sort_array() and mapping keys: numbers compare
    /// numerically, strings by bytes, arrays lexicographically. Other types compare
    /// by type id so the result is total.
    /// </summary>
    public static int Compare(LpcValue a, LpcValue b)
    {
        if (a is LpcInt ai && b is LpcInt bi) return ai.Value.CompareTo(bi.Value);
        if (a is LpcFloat af && b is LpcFloat bf) return af.Value.CompareTo(bf.Value);
        if (a is LpcInt a2 && b is LpcFloat b2) return ((double)a2.Value).CompareTo(b2.Value);
        if (a is LpcFloat a3 && b is LpcInt b3) return a3.Value.CompareTo((double)b3.Value);
        if (a is LpcString s1 && b is LpcString s2) return s1.ByteCompare(s2);
        if (a is LpcArray ar1 && b is LpcArray ar2)
        {
            int n = Math.Min(ar1.Length, ar2.Length);
            for (int i = 0; i < n; i++)
            {
                int c = Compare(ar1.Items[i], ar2.Items[i]);
                if (c != 0) return c;
            }
            return ar1.Length.CompareTo(ar2.Length);
        }
        if (a is LpcObject o1 && b is LpcObject o2) return string.CompareOrdinal(o1.FileName, o2.FileName);
        return a.TypeId.CompareTo(b.TypeId);
    }

    /// <summary>Ordering for &lt; &gt; &lt;= &gt;=: incompatible types are a runtime error.</summary>
    public static int CompareStrict(LpcValue a, LpcValue b)
    {
        bool aNum = a is LpcInt or LpcFloat or LpcUndefined;
        bool bNum = b is LpcInt or LpcFloat or LpcUndefined;
        if (aNum && bNum) return Compare(a is LpcUndefined ? LpcValue.Zero : a, b is LpcUndefined ? LpcValue.Zero : b);
        if (a is LpcString && b is LpcString) return Compare(a, b);
        if (a is LpcArray && b is LpcArray) return Compare(a, b);
        throw new LpcRuntimeException("Bad argument type to comparison: " + TypeName(a) + " (" + ToText(a) + ") vs " + TypeName(b) + " (" + ToText(b) + ")");
    }

    public static bool IsNumber(LpcValue v) => v is LpcInt || v is LpcFloat || v is LpcUndefined;

    public static double ToDouble(LpcValue v) => v switch
    {
        LpcInt i => i.Value,
        LpcFloat f => f.Value,
        LpcUndefined => 0.0,
        _ => throw new LpcRuntimeException("Bad argument type: number expected, got " + TypeName(v)),
    };

    public static long ToLong(LpcValue v) => v switch
    {
        LpcInt i => i.Value,
        LpcFloat f => (long)f.Value,
        LpcUndefined => 0,
        _ => throw new LpcRuntimeException("Bad argument type: number expected, got " + TypeName(v)),
    };

    /// <summary>to_int() semantics: strings parse a leading number, arrays/others give 0.</summary>
    public static long ConvertToInt(LpcValue v)
    {
        switch (v)
        {
            case LpcInt i: return i.Value;
            case LpcFloat f: return (long)f.Value;
            case LpcString s:
                {
                    var t = s.ToString().TrimStart();
                    int j = 0;
                    if (j < t.Length && (t[j] == '+' || t[j] == '-')) j++;
                    int start = j;
                    while (j < t.Length && char.IsDigit(t[j])) j++;
                    if (j == start) return 0;
                    long n;
                    return long.TryParse(t.Substring(0, j), out n) ? n : 0;
                }
            case LpcBuffer b: return b.Length;
            default: return 0;
        }
    }

    /// <summary>to_float() semantics.</summary>
    public static double ConvertToFloat(LpcValue v)
    {
        switch (v)
        {
            case LpcInt i: return i.Value;
            case LpcFloat f: return f.Value;
            case LpcString s:
                {
                    var t = s.ToString().TrimStart();
                    int j = 0;
                    if (j < t.Length && (t[j] == '+' || t[j] == '-')) j++;
                    int start = j;
                    while (j < t.Length && (char.IsDigit(t[j]) || t[j] == '.' || t[j] == 'e' || t[j] == 'E' ||
                                            ((t[j] == '+' || t[j] == '-') && j > start && (t[j - 1] == 'e' || t[j - 1] == 'E')))) j++;
                    double d;
                    return j > start && double.TryParse(t.Substring(0, j), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out d) ? d : 0;
                }
            default: return 0;
        }
    }

    /// <summary>Type name as reported by typeof()/error messages.</summary>
    public static string TypeName(LpcValue v) => v switch
    {
        LpcInt => "int",
        LpcFloat => "float",
        LpcString => "string",
        LpcArray => "array",
        LpcObject o => o.Destructed ? "int" : "object",
        LpcMapping => "mapping",
        LpcFunction => "function",
        LpcBuffer => "buffer",
        LpcClass => "class",
        LpcPromise => "promise",
        null => "int",
        _ => "unknown",
    };

    /// <summary>
    /// The text produced when a value is concatenated into a string ("+"),
    /// written by write(), or interpolated by sprintf basics.
    /// </summary>
    public static string ToText(LpcValue v)
    {
        switch (v)
        {
            case LpcInt i: return i.ToString();
            case LpcFloat f: return f.Format();
            case LpcString s: return s.ToString();
            case LpcObject o: return o.Destructed ? "0" : o.FileName;
            case LpcArray a: return "({" + string.Join(", ", a.Items.Select(ToText)) + "})";
            case LpcMapping m: return "([" + string.Join(", ", m.Entries().Select(e => ToText(e.Key) + " : " + ToText(e.Value))) + "])";
            case LpcFunction fn: return fn.ToString();
            case LpcBuffer b: return "buffer(" + b.Length + ")";
            case LpcClass c: return c.Name;
            case LpcPromise p: return p.ToString();
            case LpcUndefined: return "0";
            default: return "";
        }
    }
}

/// <summary>A LPC runtime (non-fatal) error; caught by catch() in LPC.</summary>
public class LpcRuntimeException : Exception
{
    public LpcRuntimeException(string message) : base(message) { }
    /// <summary>Set once master::error_handler has been notified for this error.</summary>
    public bool HandlerNotified;
    /// <summary>throw(value): the exact value catch() yields.</summary>
    public LpcValue ThrownValue;
    public string Trace;
}

/// <summary>Body error crossing a hook handler frame: unwrapped by the
/// hook dispatcher so it reaches the caller, not the fail-open path.</summary>
public sealed class ProceedBodyException : LpcRuntimeException
{
    public readonly LpcRuntimeException Inner;
    public ProceedBodyException(LpcRuntimeException inner) : base(inner.Message)
    {
        Inner = inner;
        ThrownValue = inner.ThrownValue;
        HandlerNotified = inner.HandlerNotified;
    }
}

/// <summary>A LPC compile error.</summary>
public class LpcCompileException : Exception
{
    public readonly int Line;
    public LpcCompileException(string message, int line = 0) : base(line > 0 ? "line " + line + ": " + message : message) { Line = line; }
}
