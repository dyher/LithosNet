using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver;

/// <summary>
/// Owns every loaded LPC object: the object/name tables, the program cache,
/// and the load/clone/destruct lifecycle (mudlib file resolution included).
/// </summary>
public sealed class ObjectManager
{
    public readonly Config Config;
    public Interpreter Interp;
    readonly Dictionary<string, LpcObjectInstance> _byName = new(StringComparer.Ordinal);
    readonly Dictionary<string, Program> _programs = new(StringComparer.Ordinal);
    readonly List<LpcObjectInstance> _all = new();
    readonly PreprocessorFactory _pre;
    public readonly Action<string> Log;
    public int MaxObjects = 0;
    public string MasterObjectName = "/adm/obj/master_demo";
    public Action<string> ShutdownHook;
    public readonly Dictionary<string, object> RuntimeState = new();
    public readonly Dictionary<string, string[]> ClassFields = new(StringComparer.Ordinal);

    public ObjectManager(Config config, PreprocessorFactory pre, Action<string> log)
    {
        Config = config; _pre = pre; Log = log;
    }

    public IEnumerable<LpcObjectInstance> AllObjects => _all;
    public int ObjectCount => _all.Count;
    public int ProgramCount => _programs.Count;
    public LpcObjectInstance MasterObject { get; private set; }
    public LpcObjectInstance SimulObject { get; private set; }
    public long StartMillis = Environment.TickCount64;
    public int SwapCount { get; set; }
    public EventLoop Loop;

    public int CallOut(LpcObjectInstance obj, string function, long delayMillis, LpcValue[] args)
        => Loop.AddCallOut(obj, function, delayMillis, args);

    public long RemoveCallOut(LpcObjectInstance obj, string function) => Loop.RemoveCallOut(0, obj, function);

    public long FindCallOut(LpcObjectInstance obj, string function) => Loop.FindCallOut(0, obj, function);

    public long RemoveCallOutByHandle(LpcObjectInstance obj, int handle) => Loop.RemoveCallOut(handle, obj);
    public long FindCallOutByHandle(LpcObjectInstance obj, int handle) => Loop.FindCallOut(handle, obj);
    public void RemoveAllCallOuts(LpcObjectInstance obj) => Loop.RemoveAllCallOuts(obj);

    // ---- loading ----

    string ExactExt(string raw)
    {
        if (raw.EndsWith(".lpc")) return ".lpc";
        if (raw.EndsWith(".c")) return ".c";
        return null;
    }

    public string FindSourceFileExact(string name, string ext)
    {
        if (ext == null) return FindSourceFile(name);
        string candidate = System.IO.Path.Combine(Config.MudlibDirectory, name.TrimStart('/')) + ext;
        return System.IO.File.Exists(candidate) ? candidate : null;
    }

    public LpcObjectInstance LoadObject(string name, LpcObjectInstance caller = null)
    {
        string exactExt = ExactExt(name);
        name = ResolveObjectName(name, caller);
        if (_byName.TryGetValue(name, out var existing) && !existing.Destructed) return existing;
        if (MaxObjects > 0 && _all.Count >= MaxObjects)
            throw new LpcRuntimeException("Out of memory: max objects (" + MaxObjects + ") reached");
        string sourcePath = FindSourceFileExact(name, exactExt);
        if (sourcePath == null)
        {
            var virt = TryVirtual(name, isClone: false, null);
            if (virt != null) return virt;
            throw new LpcRuntimeException("Could not load object " + name + ": file not found");
        }
        var program = CompileProgram(name, sourcePath);
        var obj = CreateInstance(name, program, isClone: false);
        _byName[name] = obj;
        _all.Add(obj);
        if (FindFunction(obj, "__INIT") != null) Interp.CallFunctionSafe(obj, "__INIT");
        Interp.CallFunctionSafe(obj, "create");
        Interp.Hooks.FireEvent(Interp, "object:create", obj);
        return obj;
    }

    public bool TestLoad(string name, LpcObjectInstance caller = null)
    {
        string exactExt = ExactExt(name);
        name = ResolveObjectName(name, caller);
        string sourcePath = FindSourceFileExact(name, exactExt);
        if (sourcePath == null) return false;
        CompileProgram(name, sourcePath);
        return true;
    }

    public LpcValue LoadObjectValue(string name, LpcObjectInstance caller)
    {
        var obj = LoadObject(name, caller);
        return obj != null ? obj.Value : LpcValue.Zero;
    }

    public LpcObjectInstance CloneObject(string name, LpcObjectInstance caller = null, LpcValue[] createArgs = null)
    {
        string exactExt = ExactExt(name);
        name = ResolveObjectName(name, caller);
        string sourcePath = FindSourceFileExact(name, exactExt);
        if (sourcePath == null)
        {
            var virt = TryVirtual(name, isClone: true, createArgs);
            if (virt != null) return virt;
            throw new LpcRuntimeException("Could not clone " + name + ": file not found");
        }
        if (MaxObjects > 0 && _all.Count >= MaxObjects)
            throw new LpcRuntimeException("Out of memory: max objects (" + MaxObjects + ") reached");
        var program = CompileProgram(name, sourcePath);
        string cloneName = name + "#" + (_cloneCounter++);
        if (DebugObjects && _cloneCounter % 500 == 0)
            Console.Error.WriteLine("[objects] clones=" + _cloneCounter + " all=" + _all.Count + " programs=" + _programs.Count + " last=" + cloneName);
        var obj = CreateInstance(cloneName, program, isClone: true);
        _all.Add(obj);
        if (FindFunction(obj, "__INIT") != null) Interp.CallFunctionSafe(obj, "__INIT");
        Interp.CallFunctionSafe(obj, "create", createArgs ?? Array.Empty<LpcValue>());
        Interp.Hooks.FireEvent(Interp, "object:create", obj);
        return obj;
    }

    int _cloneCounter = 1;
    // NEOLITH_DEBUG_OBJECTS=1: progress lines for slow-boot diagnosis.
    static readonly bool DebugObjects = Environment.GetEnvironmentVariable("NEOLITH_DEBUG_OBJECTS") == "1";
    int _compileCount;

    // Virtual objects: no source file, master compile_object() supplies a
    // base object whose program the virtual instance runs.
    LpcObjectInstance TryVirtual(string name, bool isClone, LpcValue[] args)
    {
        if (MasterObject == null || MasterObject.Destructed) return null;
        if (FindFunction(MasterObject, "compile_object") == null) return null;
        LpcValue r;
        try { r = Interp.CallFunction(MasterObject, "compile_object", new LpcValue[] { new LpcString(name) }); }
        catch (Exception e) { if (DebugObjects) Console.Error.WriteLine("[virtual] "+name+": "+e.Message); return null; }
        var baseObj = ObjectFromValue(r);
        if (baseObj == null) return null;
        string objName = isClone ? name + "#" + (_cloneCounter++) : name;
        var obj = CreateInstance(objName, baseObj.Program, isClone);
        obj.IsVirtual = true;
        if (!isClone) _byName[name] = obj;
        _all.Add(obj);
        if (FindFunction(obj, "__INIT") != null) Interp.CallFunctionSafe(obj, "__INIT");
        if (FindFunction(obj, "virtual_start") != null)
            Interp.CallFunctionSafe(obj, "virtual_start", args ?? Array.Empty<LpcValue>());
        else
            Interp.CallFunctionSafe(obj, "create", args ?? Array.Empty<LpcValue>());
        Interp.Hooks.FireEvent(Interp, "object:create", obj);
        return obj;
    }

    LpcObjectInstance CreateInstance(string name, Program program, bool isClone)
    {
        var obj = new LpcObjectInstance
        {
            Program = program,
            ObjectName = name,
            IsClone = isClone,
            Variables = new LpcValue[program.VariableCount],
        };
        for (int i = 0; i < obj.Variables.Length; i++) obj.Variables[i] = LpcUndefined.Instance;
        obj.Value = new LpcObject(name) { Runtime = obj };
        AssignUid(obj, name);
        foreach (var (index, fn, owner) in program.Initializers)
        {
            try { obj.SetVar(index, Interp.ExecuteInitializer(obj, fn, owner, Array.Empty<LpcValue>())); }
            catch (Exception e) { ReportRuntimeError(e.Message + " (var index " + index + ", vars " + obj.Variables.Length + ")\n" + e.StackTrace, obj, "global initializer"); }
        }
        return obj;
    }

    bool _assigningUid;
    void AssignUid(LpcObjectInstance obj, string name)
    {
        // FluffOS: uid/euid come from master->creator_file(file) at load.
        if (_assigningUid || MasterObject == null || MasterObject.Destructed) return;
        if (FindFunction(MasterObject, "creator_file") == null) return;
        _assigningUid = true;
        try
        {
            string file = name.Split('#')[0];
            var r = Interp.CallFunction(MasterObject, "creator_file", new LpcString(file));
            if (r is LpcString rs && rs.ToString().Length > 0)
            {
                obj.Uid = rs.ToString();
                obj.Euid = rs.ToString();
            }
        }
        catch { }
        finally { _assigningUid = false; }
    }

    /// <summary>Re-run global initializers (reload_object resets variables first).</summary>
    public void RunInitializers(LpcObjectInstance obj)
    {
        foreach (var (index, fn, owner) in obj.Program.Initializers)
        {
            try { obj.SetVar(index, Interp.ExecuteInitializer(obj, fn, owner, Array.Empty<LpcValue>())); }
            catch (Exception e) { ReportRuntimeError(e.Message, obj, "global initializer"); }
        }
    }

    public string ResolveObjectName(string name, LpcObjectInstance caller)
    {
        if (string.IsNullOrEmpty(name)) throw new LpcRuntimeException("Empty object name");
        if (name.StartsWith('/')) return Util.CanonicalPath(name);
        // dhzg (GSE) lib: bare paths like "npc/std/pet" / "item/08/0015" are
        // mudlib-root relative (~850 call sites), not caller-directory relative.
        if (Config.CompatEfuns.Contains("dhzg") && !name.StartsWith("./") && !name.StartsWith("../"))
            return Util.CanonicalPath("/" + name);
        string dir = caller != null ? Util.DirName(caller.ObjectName) : "/";
        return Util.CanonicalPath(dir + name);
    }

    /// <summary>Find the source file for an object name: /path/file.lpc, then /path/file.c.</summary>
    public string FindSourceFile(string name)
    {
        string rel = name.TrimStart('/');
        string basePath = System.IO.Path.Combine(Config.MudlibDirectory, rel);
        foreach (var ext in new[] { ".lpc", ".c" })
        {
            string candidate = basePath + ext;
            if (System.IO.File.Exists(candidate)) return candidate;
        }
        return null;
    }

    Program CompileProgram(string name, string sourcePath)
    {
        if (_programs.TryGetValue(name, out var cached)) { cached.RefCount++; return cached; }
        string source;
        try { source = Config.ReadSource(sourcePath); }
        catch (Exception e) { throw new LpcRuntimeException("Cannot read " + sourcePath + ": " + e.Message); }
        if (DebugObjects && ++_compileCount % 200 == 0)
            Console.Error.WriteLine("[objects] compiles=" + _compileCount + " last=" + name);
        var program = _pre.CompileFile(name, source, sourcePath);
        _programs[name] = program;
        program.RefCount = 1;
        return program;
    }

    /// <summary>Materialize a blueprint for an inherit_program hook result
    /// (redirected path or inline source) and return its program.</summary>
    public Program MaterializeProgram(string name, string source)
    {
        if (_byName.TryGetValue(name, out var existing) && !existing.Destructed)
            return existing.Program;   // already loaded: inline source ignored
        Program program;
        if (source != null)
        {
            program = _pre.CompileFile(name, source, null);
            _programs[name] = program;
        }
        else
        {
            string sourcePath = FindSourceFile(name);
            if (sourcePath == null) return null;
            program = CompileProgram(name, sourcePath);
        }
        if (!_byName.TryGetValue(name, out var obj) || obj.Destructed)
        {
            obj = CreateInstance(name, program, isClone: false);
            _byName[name] = obj;
            _all.Add(obj);
            if (FindFunction(obj, "__INIT") != null) Interp.CallFunctionSafe(obj, "__INIT");
            Interp.CallFunctionSafe(obj, "create");
            Interp.Hooks.FireEvent(Interp, "object:create", obj);
        }
        return program;
    }

    /// <summary>Register a freshly compiled inherit parent as a loaded
    /// blueprint (single program cache), returning the program to merge.</summary>
    public Program RegisterInheritedProgram(string name, Program program)
    {
        if (_byName.TryGetValue(name, out var existing) && !existing.Destructed)
            return existing.Program;
        _programs[name] = program;
        var obj = CreateInstance(name, program, isClone: false);
        _byName[name] = obj;
        _all.Add(obj);
        if (FindFunction(obj, "__INIT") != null) Interp.CallFunctionSafe(obj, "__INIT");
        Interp.CallFunctionSafe(obj, "create");
        Interp.Hooks.FireEvent(Interp, "object:create", obj);
        return program;
    }

    public Program GetProgram(string name) => _programs.TryGetValue(name, out var p) ? p : _pre.GetCachedProgram(name);

    /// <summary>Drop the cached program for an object so its next load recompiles (update / reload).</summary>
    public void InvalidateProgram(string name) => _programs.Remove(name);

    /// <summary>recompile_object: recompile from source and swap the program in
    /// place, preserving variable values by name.</summary>
    public int RecompileObject(LpcObjectInstance obj)
    {
        if (obj.IsClone) throw new LpcRuntimeException("recompile_object: only the master copy may be passed");
        if (Interp.IsExecuting(obj)) throw new LpcRuntimeException("recompile_object: object is currently executing");
        string name = obj.ObjectName.Split('#')[0];
        // Virtual objects wear a virtual name; their program is the backing
        // file's program, so recompile that source.
        string progName = (obj.Program?.FileName ?? name).Split('#')[0];
        string sourcePath = FindSourceFile(progName) ?? FindSourceFile(name);
        if (sourcePath == null) throw new LpcRuntimeException("recompile_object: no source for " + name);
        _programs.Remove(progName);
        _programs.Remove(name);
        _pre.InvalidateInherit(progName);
        _pre.InvalidateInherit(name);
        foreach (var parent in obj.Program?.Inherits ?? Array.Empty<string>())
            _pre.InvalidateInheritRecursive(parent);
        var program = CompileProgram(progName, sourcePath);
        var targets = _all.Where(o => !o.Destructed &&
            (o.ObjectName.Split('#')[0] == name || (o.Program?.FileName ?? "").Split('#')[0] == progName)).Distinct().ToList();
        if (!targets.Contains(obj)) targets.Add(obj);
        int result = targets.Count;
        bool initError = false;
        foreach (var target in targets)
        {
            var oldVars = new Dictionary<string, LpcValue>();
            for (int i = 0; i < target.Program.Variables.Length && i < target.Variables.Length; i++)
                oldVars[target.Program.Variables[i].Name] = target.Variables[i];
            target.Program = program;
            target.Variables = new LpcValue[program.VariableCount];
            for (int i = 0; i < target.Variables.Length; i++) target.Variables[i] = LpcUndefined.Instance;
            foreach (var (index, fn, owner) in program.Initializers)
            {
                try { target.SetVar(index, Interp.ExecuteInitializer(target, fn, owner, Array.Empty<LpcValue>())); }
                catch (Exception e) { initError = true; ReportRuntimeError(e.Message, target, "global initializer"); }
                if (target.Destructed) { /* dropped from count below */ }
            }
            for (int i = 0; i < program.Variables.Length; i++)
                if (oldVars.TryGetValue(program.Variables[i].Name, out var v)) target.Variables[i] = v;
        }
        return initError ? 0 : targets.Count(t => !t.Destructed);
    }

    public FunctionDef FindFunction(LpcObjectInstance obj, string name) => obj?.Program?.FindFunction(name);

    public void Destruct(LpcObjectInstance obj) => Destruct(obj, "efun");

    public void Destruct(LpcObjectInstance obj, string cause)
    {
        if (obj == null || obj.Destructed || obj.Destructing) return;
        obj.Destructing = true;
        try
        {
            // Shadows go first, with cause "shadowed".
            while (obj.Shadowing != null && !obj.Shadowing.Destructed)
            {
                var sh = obj.Shadowing;
                obj.Shadowing = null;
                sh.Shadowed = null;
                Destruct(sh, "shadowed");
            }
            Interp.CallFunctionSafe(obj, "on_destruct");
            if (obj.Destructed) return;
            Interp.Hooks.FireEvent(Interp, "object:destruct", obj, cause);
            Interp.Hooks.DetachOwnedBy(obj);
            // Prepare phase: contents get move_or_destruct() before teardown;
            // a failure backs out and leaves the object intact.
            foreach (var item in obj.Inventory.ToArray())
            {
                if (item.Destructed || item.Environment != obj) continue;
                if (Interp.HasFunction(item, "move_or_destruct"))
                    Interp.CallFunction(item, "move_or_destruct", obj.Environment?.Value ?? LpcValue.Zero);
            }
            // Contents that stayed are destructed with the environment.
            foreach (var item in obj.Inventory.ToArray())
            {
                if (item.Destructed || item.Environment != obj || item.Destructing) continue;
                Destruct(item, "environment");
            }
        }
        catch
        {
            obj.Destructing = false;
            throw;
        }
        Efuns.SocketEfuns.CloseOwnedBy(obj);
        Loop.RemoveAllCallOuts(obj);
        Interp.AbandonParked(obj);
        obj.Destructed = true;
        obj.Value.Destructed = true;
        obj.Environment?.Inventory.Remove(obj);
        obj.Environment = null;
        obj.Inventory.Clear();
        _all.Remove(obj);
        if (obj.ObjectName != null && _byName.TryGetValue(obj.ObjectName, out var cur) && ReferenceEquals(cur, obj))
            _byName.Remove(obj.ObjectName);
        // Blueprint destructed and no clones left: drop the cached program so
        // the next load recompiles from the current source file.
        if (!obj.IsClone && obj.ObjectName != null)
        {
            _programs.Remove(obj.ObjectName);
            _pre.InvalidateInherit(obj.ObjectName);
        }
    }

    public LpcObjectInstance ObjectFromValue(LpcValue v)
    {
        if (v is LpcObject o && !o.Destructed) return o.Runtime as LpcObjectInstance;
        return null;
    }

    public LpcObjectInstance FindObject(string name) => _byName.TryGetValue(name, out var o) ? o : _all.FirstOrDefault(x => x.ObjectName == name && !x.Destructed);

    public void ReportRuntimeError(string message, LpcObjectInstance obj = null, string where = null)
    {
        string prefix = (obj?.ObjectName ?? "") + (where != null ? " (" + where + ")" : "");
        Log((prefix.Length > 0 ? prefix + ": " : "") + message);
    }

    public IEnumerable<LpcObjectInstance> ObjectsNamed(string name)
    {
        foreach (var o in _all)
            if (o.ObjectName == name || o.ObjectName.StartsWith(name + "#", StringComparison.Ordinal)) yield return o;
    }

    public IEnumerable<LpcObjectInstance> ClonesOf(string name)
    {
        foreach (var o in _all) if (o.ObjectName == name || o.ObjectName.StartsWith(name + "#", StringComparison.Ordinal)) yield return o;
    }

    public void Bootstrap(LpcObjectInstance master, LpcObjectInstance simul)
    {
        MasterObject = master;
        SimulObject = simul;
        MasterObjectName = master?.ObjectName ?? "/adm/obj/master_demo";
    }

    /// <summary>Keep only objects still reachable or explicitly kept; returns number reclaimed.</summary>
    public int ReclaimObjects(Func<LpcObjectInstance, bool> isReferenced)
    {
        int count = 0;
        foreach (var obj in _all.ToArray())
        {
            if (obj.Destructed) { _all.Remove(obj); count++; continue; }
        }
        return count;
    }

    readonly List<LpcFunction> _exprFunctions = new();

    public LpcFunction MakeExprFunction(LpcObjectInstance owner, int index)
    {
        while (_exprFunctions.Count <= index) _exprFunctions.Add(null);
        _exprFunctions[index] ??= new LpcFunction(owner.Value, "__expr" + index);
        return _exprFunctions[index];
    }
}
