using NeolithSharp.Core;

namespace NeolithSharp.Lpc;

/// <summary>Minimal FluffOS hooks: join-point registry with BEFORE/DECIDE
/// handlers for call_other:miss and event handlers for object:create/destruct.</summary>
public sealed class HookRegistry
{
    public sealed class Hook
    {
        public int Id;
        public string Point = "";
        public LpcValue Action;
        public LpcMapping Spec;
        public int Flags;
        public long Count;
        public long Errors;
        public LpcObjectInstance Owner;
    }

    readonly List<Hook> _hooks = new();
    int _nextId = 1;
    public IReadOnlyList<Hook> All => _hooks;
    public void DetachOwnedBy(LpcObjectInstance owner) => _hooks.RemoveAll(h => h.Owner == owner);

    public int Attach(string point, LpcValue action, LpcMapping spec, int flags, LpcObjectInstance owner = null)
    {
        if ((flags & 0x60) != 0) throw new LpcRuntimeException("hook_attach: reserved flag");
        if (point.StartsWith("efun:"))
        {
            string pat = point.Substring(5);
            int star = pat.IndexOf('*');
            if (star >= 0 && star != pat.Length - 1)
                throw new LpcRuntimeException("hook_attach: bad efun pattern " + pat);
        }
        bool isMiss = point is "call_other:miss" or "apply:miss";
        if (isMiss && (flags & 0x14) != 0)
            throw new LpcRuntimeException("hook_attach: AROUND/FAIL_CLOSED not allowed on " + point);
        if ((isMiss || point == "function") &&
            !(spec != null && (spec.Contains(new LpcString("object")) || spec.Contains(new LpcString("target")))))
            throw new LpcRuntimeException("hook_attach: " + point + " requires object or target");
        if (action is LpcString act && (act.ToString() == "count" || act.ToString() == "time") &&
            (flags & 0x05) != 0)
            throw new LpcRuntimeException("hook_attach: count/time action cannot DECIDE or AROUND");
        if (spec != null && spec.Contains(new LpcString("object")) && spec.Contains(new LpcString("target")))
            throw new LpcRuntimeException("hook_attach: object and target are mutually exclusive");
        if (spec != null)
            foreach (var key in new[] { "object", "target" })
                if (spec[new LpcString(key)] is LpcString pat)
                {
                    string p = pat.ToString();
                    int star = p.IndexOf('*');
                    if (star >= 0 && star != p.Length - 1)
                        throw new LpcRuntimeException("hook_attach: bad object pattern " + p);
                }
        var h = new Hook { Id = _nextId++, Point = point, Action = action, Spec = spec, Flags = flags, Owner = owner };
        _hooks.Add(h);
        return h.Id;
    }

    public bool Detach(int id) => _hooks.RemoveAll(h => h.Id == id) > 0;
    public bool IsAttached(int id) => _hooks.Any(h => h.Id == id);

    bool Matches(Hook h, LpcObjectInstance target, string function)
    {
        if (h.Spec == null) return true;
        if (function != null && h.Spec.Contains(new LpcString("function")) && h.Spec[new LpcString("function")] is LpcString fs)
        {
            string pat = fs.ToString();
            if (pat.EndsWith("*")) { if (!function.StartsWith(pat[..^1])) return false; }
            else if (pat != function) return false;
        }
        foreach (var key in new[] { "object", "target" })
        {
            if (h.Spec.Contains(new LpcString(key)))
            {
                var ov = h.Spec[new LpcString(key)];
                if (ov is LpcObject lo) return lo.Runtime == target ||
                    (lo.Runtime is LpcObjectInstance pin && !pin.IsClone && target != null && pin.Program.FileName == target.Program.FileName);
                if (ov is LpcString os)
                {
                    string pat = os.ToString();
                    string name = (target?.ObjectName ?? "").TrimStart('/').Split('#')[0];
                    pat = pat.TrimStart('/');
                    if (pat == "*") return true;
                    if (pat.EndsWith("*")) return name.StartsWith(pat[..^1]);
                    if (pat.EndsWith("/")) return name.StartsWith(pat);
                    return name == pat;
                }
            }
        }
        return true;
    }

    public bool LastHandlerError;
    LpcValue Invoke(Interpreter i, Hook h, LpcValue[] args)
    {
        LastHandlerError = false;
        // Budget already spent by an enclosing handler: skip this handler
        // entirely rather than charging it an instant eval error.
        if (i.HookDepth > 0 && i.EvalCost > i.MaxEvalCost) return LpcValue.Zero;
        h.Count++;
        if (h.Action is LpcString) return LpcValue.Zero;   // "count"/"time" aggregation
        // The outermost handler runs on its own eval budget; nested handlers
        // share it. The caller's budget is restored when the hook call ends,
        // so exhaustion stops at the hook that owns it.
        bool outermost = i.HookDepth == 0;
        long savedCost = i.EvalCost;
        if (outermost) i.EvalCost = 0;
        i.HookDepth++;
        try { return Driver.Efuns.ArrayEfuns.Apply(i, h.Action, args); }
        catch (ProceedBodyException pb) { throw pb.Inner; }
        catch { h.Errors++; LastHandlerError = true; return LpcValue.Zero; }
        finally
        {
            i.HookDepth--;
            if (outermost) i.EvalCost = savedCost;
        }
    }

    public void FireEvent(Interpreter i, string point, LpcObjectInstance ob, string cause = null)
    {
        foreach (var h in _hooks.Where(h => h.Point == point).ToArray())
        {
            if (!Matches(h, ob, null)) continue;
            var args = cause == null
                ? new LpcValue[] { new LpcInt(h.Id), ob.Value }
                : new LpcValue[] { new LpcInt(h.Id), ob.Value, new LpcString(cause) };
            Invoke(i, h, args);
        }
    }

    /// <summary>Returns (handled, value): DECIDE handler returning ({value}) wins;
    /// any matching BEFORE handler makes the miss return undefined.</summary>
    public bool HasPoint(string point) => _hooks.Any(h => h.Point == point);
    public bool HasEfunHooks => _hooks.Any(h => h.Point.StartsWith("efun:"));
    public readonly HashSet<int> ActiveHooks = new();

    public List<Hook> Matching(string point, LpcObjectInstance target, string function, string origin = null) =>
        _hooks.Where(h => h.Point == point && !ActiveHooks.Contains(h.Id) && Matches(h, target, function) &&
            (origin == null || h.Spec == null || !h.Spec.Contains(new LpcString("origin")) ||
             (h.Spec[new LpcString("origin")] is LpcString os && os.ToString() == origin))).ToList();

    public static string EfunDispatchName(string name) =>
        name is "new" or "clone_object" ? "_new" : name;

    public List<Hook> MatchingEfun(string name, LpcObjectInstance caller, LpcObjectInstance argObject = null) =>
        _hooks.Where(h =>
        {
            if (!h.Point.StartsWith("efun:")) return false;
            string pat = h.Point.Substring(5);
            string dispatch = EfunDispatchName(name);
            bool NameMatch(string n) => pat == "*" || (pat.EndsWith("*") ? n.StartsWith(pat[..^1]) : pat == n);
            bool nameOk = NameMatch(name) || NameMatch(dispatch) ||
                          (dispatch == "_new" && NameMatch("clone_object"));
            if (!nameOk || ActiveHooks.Contains(h.Id)) return false;
            // caller_object pins to the calling object
            if (h.Spec != null && h.Spec.Contains(new LpcString("caller_object")) &&
                h.Spec[new LpcString("caller_object")] is LpcObject co)
                return co.Runtime == caller;
            // object/target filter matches the efun's object argument when
            // present, else the caller
            return Matches(h, argObject ?? caller, name);
        }).ToList();

    public LpcValue InvokeHook(Interpreter i, Hook h, LpcObjectInstance caller, LpcObjectInstance target,
                               string function, LpcValue[] args, LpcValue result = null, bool withResult = false)
    {
        var list = new List<LpcValue>
        {
            new LpcInt(h.Id), caller?.Value ?? LpcValue.Zero, caller?.Value ?? LpcValue.Zero,
            target?.Value ?? LpcValue.Zero, new LpcString(function), new LpcArray(args),
        };
        if (withResult) list.Add(result ?? LpcValue.Zero);
        ActiveHooks.Add(h.Id);
        try { return Invoke(i, h, list.ToArray()); }
        finally { ActiveHooks.Remove(h.Id); }
    }

    public (bool, LpcValue) FireMiss(Interpreter i, LpcObjectInstance caller, LpcObjectInstance target,
                                     string function, LpcValue[] args, string reason)
    {
        if (i.SuppressMissHooks > 0) return (false, LpcUndefined.Instance);
        bool any = _hooks.Any(h => h.Point == "call_other:miss");
        foreach (var h in _hooks.Where(h => h.Point == "call_other:miss").ToArray())
        {
            if (!Matches(h, target, function)) continue;
            var result = Invoke(i, h, new LpcValue[]
            {
                new LpcInt(h.Id), caller?.Value ?? LpcValue.Zero, caller?.Value ?? LpcValue.Zero,
                target.Value, new LpcString(function), new LpcArray(args), new LpcString(reason),
            });
            if ((h.Flags & 0x01) != 0 && result is LpcArray arr && arr.Length > 0)
                return (true, arr.Items[0]);
        }
        return (any, LpcUndefined.Instance);
    }

    /// <summary>Driver apply of a missing function (e.g. present() probing
    /// id()). DECIDE returning ({value}) answers the apply.</summary>
    public (bool, LpcValue) FireApplyMiss(Interpreter i, LpcObjectInstance target,
                                          string function, LpcValue[] args)
    {
        bool any = false;
        foreach (var h in _hooks.Where(h => h.Point == "apply:miss").ToArray())
        {
            if (!Matches(h, target, function)) continue;
            any = true;
            var result = Invoke(i, h, new LpcValue[]
            {
                new LpcInt(h.Id), target.Value, target.Value,
                target.Value, new LpcString(function), new LpcArray(args),
                new LpcString("undefined"), new LpcString("driver"),
            });
            if ((h.Flags & 0x01) != 0 && result is LpcArray arr && arr.Length > 0)
                return (true, arr.Items[0]);
        }
        return (any, LpcUndefined.Instance);
    }
}
