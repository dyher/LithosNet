namespace NeolithSharp.Core;

/// <summary>
/// A pass-by-reference cell. FluffOS "T_REF" is an lvalue forwarded into the
/// callee: reads dereference it and writes store through it. The getter/setter
/// pair abstracts every lvalue shape (local slot, global slot, array element,
/// mapping value, class field, string character) so the VM resolves nothing.
/// </summary>
public sealed class LpcRef : LpcValue
{
    readonly Func<LpcValue> _get;
    readonly Action<LpcValue> _set;

    public LpcRef(Func<LpcValue> get, Action<LpcValue> set) { _get = get; _set = set; }

    public LpcValue Get() => _get();
    public void Set(LpcValue v) => _set(v);

    /// <summary>Follow a chain of refs to the underlying value (read).</summary>
    public LpcValue Deref()
    {
        LpcValue v = _get();
        while (v is LpcRef r) v = r._get();
        return v;
    }

    /// <summary>Follow a chain of refs and store at the innermost cell (write).</summary>
    public void DerefSet(LpcValue value)
    {
        LpcRef cell = this;
        LpcValue inner = _get();
        while (inner is LpcRef next) { cell = next; inner = next._get(); }
        cell._set(value);
    }
}
