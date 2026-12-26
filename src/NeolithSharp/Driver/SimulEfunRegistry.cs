namespace NeolithSharp.Driver;

using NeolithSharp.Lpc;

/// <summary>
/// Registry of simulated efuns: LPC functions in the simul_efun object that
/// stand in for efuns not implemented natively. Native efuns always win.
/// </summary>
public sealed class SimulEfunRegistry
{
    LpcObjectInstance _simulObject;
    readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);

    public void SetSimulObject(LpcObjectInstance obj) => _simulObject = obj;

    public LpcObjectInstance SimulObject => _simulObject;

    /// <summary>Discover which functions the simul_efun object defines.</summary>
    public void Refresh()
    {
        _names.Clear();
        if (_simulObject?.Program == null) return;
        foreach (var fn in _simulObject.Program.Functions)
            _names[fn.Name] = fn.Name;
    }

    public bool Has(string name) => _names.ContainsKey(name) && _simulObject != null && !_simulObject.Destructed;

    public LpcObjectInstance Resolve(string name) => Has(name) ? _simulObject : null;

    public IEnumerable<string> Names => _names.Keys;
}
