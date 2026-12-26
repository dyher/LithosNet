using System.Text;

namespace NeolithSharp.Core;

/// <summary>
/// LPC runtime value. Int/float/string are value types; array, mapping, object and
/// function values are references. LPC has no null: the "zero" value is integer 0,
/// which is also how "undefined" mapping entries are reported.
/// </summary>
public abstract class LpcValue
{
    public static LpcValue Zero => new LpcInt(0);

    /// <summary>FluffOS truthiness: int 0, float 0.0 and undefined are falsy;
    /// everything else (including "" and empty array/mapping) is truthy.</summary>
    public bool IsTrue => this switch
    {
        LpcInt i => i.Value != 0,
        LpcFloat f => f.Value != 0.0,
        LpcUndefined => false,
        LpcObject o => !o.Destructed,
        _ => true,
    };

    public bool IsUndefined => this is LpcUndefined;

    /// <summary>The LPC "!" operator: falsy values map to 1, truthy to 0.</summary>
    public LpcValue LogicalNot() => IsTrue ? Zero : new LpcInt(1);

    public int TypeId => this switch
    {
        LpcInt => 0,
        LpcFloat => 1,
        LpcString => 2,
        LpcArray => 3,
        LpcObject o => o.Destructed ? 0 : 4,
        LpcMapping => 5,
        LpcFunction => 6,
        LpcBuffer => 7,
        LpcClass => 8,
        _ => 0,
    };
}

/// <summary>FluffOS "undefined": result of reading a missing mapping key.
/// Falsy, equal to int 0, but distinct for the ?? / ??= operators.</summary>
public sealed class LpcUndefined : LpcValue
{
    public static readonly LpcUndefined Instance = new();
    private LpcUndefined() { }
    public override string ToString() => "0";
}

public sealed class LpcInt : LpcValue
{
    public readonly long Value;
    public LpcInt(long value) { Value = value; }
    public override string ToString() => Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

public sealed class LpcFloat : LpcValue
{
    public readonly double Value;
    public LpcFloat(double value) { Value = value; }
    public string Format() => ExactFixed(Value, 6);
    /// <summary>C printf %f: exact decimal expansion of the binary double.</summary>
    public static string ExactFixed(double v, int prec)
    {
        if (double.IsNaN(v)) return "nan";
        if (double.IsInfinity(v)) return v > 0 ? "inf" : "-inf";
        long bits = BitConverter.DoubleToInt64Bits(v);
        bool neg = bits < 0;
        int exp = (int)((bits >> 52) & 0x7ff);
        long frac = bits & ((1L << 52) - 1);
        System.Numerics.BigInteger mant;
        int e2;
        if (exp == 0) { mant = frac; e2 = -1074; }
        else { mant = frac | (1L << 52); e2 = exp - 1075; }
        // scaled = round(mant * 2^e2 * 10^prec)
        var num = mant * System.Numerics.BigInteger.Pow(10, prec);
        System.Numerics.BigInteger scaled;
        if (e2 >= 0) scaled = num << e2;
        else
        {
            int sh = -e2;
            var q = num >> sh;
            var rem = num - (q << sh);
            var half = System.Numerics.BigInteger.One << (sh - 1);
            if (rem > half || (rem == half && !q.IsEven)) q += 1;
            scaled = q;
        }
        string digits = scaled.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(prec + 1, '0');
        string body = prec == 0 ? digits : digits.Substring(0, digits.Length - prec) + "." + digits.Substring(digits.Length - prec);
        return neg ? "-" + body : body;
    }
    public override string ToString() => Format();
}

/// <summary>
/// LPC string: an immutable, counted byte span (it may contain NUL bytes).
/// C# strings are used for LPC source text; runtime strings are bytes.
/// </summary>
public sealed class LpcString : LpcValue
{
    public static readonly LpcString Empty = new(Array.Empty<byte>());

    public byte[] Bytes;

    public LpcString(byte[] bytes) { Bytes = bytes; }
    public LpcString(ReadOnlySpan<byte> bytes) { Bytes = bytes.ToArray(); }
    public LpcString(string text) { Bytes = Encoding.UTF8.GetBytes(text); }

    public int Length => Bytes.Length;

    public static LpcString FromString(string s) => new(Encoding.UTF8.GetBytes(s));

    /// <summary>Text view of the bytes (invalid sequences become U+FFFD).</summary>
    public override string ToString() => Encoding.UTF8.GetString(Bytes);

    public ReadOnlySpan<byte> Span => Bytes;

    public LpcString Concat(LpcString other)
    {
        var b = new byte[Bytes.Length + other.Bytes.Length];
        Bytes.CopyTo(b, 0);
        other.Bytes.CopyTo(b, Bytes.Length);
        return new LpcString(b);
    }

    public bool ByteEquals(LpcString other) => Span.SequenceEqual(other.Span);

    public int ByteCompare(LpcString other) => Span.SequenceCompareTo(other.Span);
}

/// <summary>LPC array: a fixed-size, mutable-by-index sequence of values.</summary>
public sealed class LpcArray : LpcValue
{
    public LpcValue[] Items;
    public LpcArray(LpcValue[] items) { Items = items; }
    public LpcArray(int size) { Items = new LpcValue[size]; for (int i = 0; i < size; i++) Items[i] = LpcValue.Zero; }
    public int Length => Items.Length;
    public static LpcArray Empty => new(Array.Empty<LpcValue>());

    public LpcArray ShallowCopy() => new((LpcValue[])Items.Clone());
}

/// <summary>A reference to a LPC object (one loaded instance of a program).</summary>
public sealed class LpcObject : LpcValue
{
    public readonly string FileName;      // canonical object name, e.g. "/d/start"
    public int RefCount = 1;
    public bool Destructed;
    public bool IsClone => FileName.Contains('#');
    public object Runtime;                // slot for the driver-side object record
    public LpcObject(string fileName) { FileName = fileName; }
    public override string ToString() => FileName;
}

/// <summary>A callable function value: object + function name (plus optional bound args).</summary>
public sealed class LpcFunction : LpcValue
{
    public readonly LpcObject Owner;
    public readonly string Name;          // "foo" for local, "obj->foo" call_other form handled separately
    public readonly LpcObject Target;      // call_other target, may equal Owner
    public LpcValue[] BoundArgs;
    public object CodeProgram;   // Program the function body lives in (bound closures)
    public bool IsBoundCopy;     // bind() copy: distinct identity

    public LpcFunction(LpcObject owner, string name, LpcObject target = null, LpcValue[] boundArgs = null)
    {
        Owner = owner; Name = name; Target = target ?? owner; BoundArgs = boundArgs ?? Array.Empty<LpcValue>();
    }

    public override string ToString() => Target.FileName + "->" + Name;
}

/// <summary>Native promise (FluffOS async package).</summary>
public sealed class LpcPromise : LpcValue
{
    public int State;   // 0 pending, 1 fulfilled, 2 rejected
    public LpcValue Result;
    public bool Cancelled;
    public bool BodyOwned;
    public object ParkedFrame;
    public readonly List<object> Handlers = new();   // interpreter-side handler records
    public WeakReference<LpcPromise> AdoptedSource;
    public string Kind;
    public LpcValue Owner;
    public Func<bool> OwnerAlive;
    public long CreatedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public long Seq;
    static long _seq;
    public static readonly List<WeakReference<LpcPromise>> Registry = new();
    public LpcPromise() { Seq = ++_seq; lock (Registry) Registry.Add(new WeakReference<LpcPromise>(this)); }
    public string TypeTag;
    string ResultText() => Result is LpcPromise rp
        ? (rp.TypeTag != null ? "PROMISE<" + rp.TypeTag + ">" : "PROMISE") +
          (rp.State == 0 ? "( pending )" : rp.State == 1 ? "( fulfilled )" : "( rejected )")
        : Values.ToText(Result ?? Zero);
    public override string ToString()
    {
        string head = TypeTag != null ? "PROMISE<" + TypeTag + ">" : "PROMISE";
        return State switch
        {
            0 => head + "( pending )",
            1 => head + "( fulfilled: " + ResultText() + " )",
            _ => head + "( rejected: " + ResultText() + " )",
        };
    }
}

/// <summary>LPC buffer: a mutable byte array distinct from string.</summary>
public sealed class LpcBuffer : LpcValue
{
    public byte[] Bytes;
    public LpcBuffer(byte[] bytes) { Bytes = bytes; }
    public LpcBuffer(int size) { Bytes = new byte[size]; }
    public int Length => Bytes.Length;
}

/// <summary>LPC class instance (MudOS "class", declared with class X { ... }).</summary>
public sealed class LpcClass : LpcValue
{
    public readonly string Name;
    public readonly LpcValue[] Fields;
    public LpcClass(string name, LpcValue[] fields) { Name = name; Fields = fields; }
}

/// <summary>
/// LPC mapping: a hash table keyed by arbitrary LPC values. Iteration order
/// follows the hash table, like MudOS/FluffOS; insertion order is not promised.
/// </summary>
public sealed class LpcMapping : LpcValue
{
    private readonly List<KeyValuePair<LpcValue, LpcValue>> _entries = new();
    private readonly Dictionary<LpcValue, int> _index = new(ValueComparer.Instance);

    public int Count => _entries.Count;

    public LpcValue this[LpcValue key]
    {
        get => _index.TryGetValue(key, out var i) ? _entries[i].Value : LpcUndefined.Instance;
        set
        {
            if (_index.TryGetValue(key, out var i)) _entries[i] = new(key, value);
            else { _index[key] = _entries.Count; _entries.Add(new(key, value)); }
        }
    }

    public bool Contains(LpcValue key) => _index.ContainsKey(key);

    public bool RemoveIdentity(LpcValue key)
    {
        for (int i = 0; i < _entries.Count; i++)
            if (ReferenceEquals(_entries[i].Key, key))
            {
                _entries.RemoveAt(i);
                _index.Clear();
                for (int j = 0; j < _entries.Count; j++) _index[_entries[j].Key] = j;
                return true;
            }
        return false;
    }

    public bool Remove(LpcValue key)
    {
        if (!_index.TryGetValue(key, out var i)) return false;
        _entries.RemoveAt(i);
        _index.Remove(key);
        for (int j = i; j < _entries.Count; j++) _index[_entries[j].Key] = j;
        return true;
    }

    public List<LpcValue> Keys() => _entries.Select(e => e.Key).ToList();
    public List<LpcValue> Values() => _entries.Select(e => e.Value).ToList();
    public List<KeyValuePair<LpcValue, LpcValue>> Entries() => new(_entries);

    public LpcMapping Copy()
    {
        var m = new LpcMapping();
        foreach (var e in _entries) m[e.Key] = e.Value;
        return m;
    }

    /// <summary>Union: values of <paramref name="b"/> overwrite <paramref name="a"/>.</summary>
    public static LpcMapping Union(LpcMapping a, LpcMapping b)
    {
        foreach (var e in b._entries.ToList()) a[e.Key] = e.Value;
        return a;
    }
}

/// <summary>
/// Equality for mapping keys and "==": int/float compare numerically, strings by
/// content, arrays/mappings/classes recursively by content, objects and functions
/// by identity.
/// </summary>
public sealed class ValueComparer : IEqualityComparer<LpcValue>
{
    public static readonly ValueComparer Instance = new();

    public bool Equals(LpcValue a, LpcValue b)
    {
        // Aggregate keys are identity keys: two empty mappings are distinct
        // keys, and mutating a key mapping does not lose the entry.
        if (a is LpcArray or LpcMapping or LpcClass or LpcBuffer || b is LpcArray or LpcMapping or LpcClass or LpcBuffer)
            return ReferenceEquals(a, b);
        return Values.Equal(a, b);
    }

    public int GetHashCode(LpcValue v) => HashDepth(v, 0);

    int HashDepth(LpcValue v, int depth)
    {
        if (depth > 32) return 31;
        unchecked
        {
            switch (v)
            {
                case null: return 0;
                case LpcInt i: return i.Value.GetHashCode();
                case LpcFloat f: return f.Value.GetHashCode();
                case LpcString s: return HashBytes(s.Bytes);
                case LpcObject o: return o.FileName.GetHashCode();
                case LpcFunction fn: return HashCode.Combine(fn.Target.FileName, fn.Name);
                case LpcArray arr: return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(arr);
                case LpcMapping m: return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(m);
                case LpcClass c: return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(c);
                case LpcPromise p: return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(p);
                case LpcBuffer b: return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(b);
                default: return 0;
            }
        }
    }

    private static int HashBytes(byte[] bytes)
    {
        unchecked
        {
            int h = 5381;
            foreach (var b in bytes) h = ((h << 5) + h) ^ b;
            return h;
        }
    }
}
