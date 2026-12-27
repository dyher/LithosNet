using NeolithSharp.Core;

namespace NeolithSharp.Lpc;

/// <summary>
/// The LPC virtual machine: executes one function call on a value stack with
/// one call frame per invocation. Runtime errors unwind as exceptions; catch()
/// inside LPC turns them into error values.
/// </summary>
public sealed class Interpreter
{
    public sealed class Frame
    {
        public LpcObjectInstance Object;
        public FunctionDef Function;
        public Program CodeOwner;   // program whose constant/string pool the code uses
        public LpcValue[] Locals = Array.Empty<LpcValue>();
        public string Origin = "call_other";
        public LpcObjectInstance CallerObject;
        // async/promise parking state
        public LpcPromise AsyncPromise;
        public int Pc;
        public int StackBase;
        public List<LpcValue> SavedStack;
        public List<(Frame, int, int)> SavedCatch;
        public LpcValue PendingThrow;
        public readonly List<LpcFunction> Defers = new();
        public LpcPromise Awaiting;
        public long Id;
    }

    public sealed class PromiseHandler
    {
        public LpcFunction OnFulfilled, OnRejected;
        public LpcPromise Chained;
        public Frame Parked;
        public Action<LpcPromise> Internal;
    }

    sealed class SuspendException : Exception { }

    readonly System.Collections.Concurrent.ConcurrentQueue<Action> _microtasks = new();
    readonly Stack<long> _timeStack = new();
    int _mainThreadId;
    public long DrainArmsLoop;
    public long DrainEvalBudgetUs = 1000;
    public readonly List<LpcPromise> PendingYields = new();
    readonly HashSet<LpcPromise> _adoptedPending = new();
    readonly HashSet<LpcPromise> _driverHeld = new();
    public void HoldPromise(LpcPromise p) { lock (_driverHeld) _driverHeld.Add(p); }
    public void ReleasePromise(LpcPromise p) { lock (_driverHeld) _driverHeld.Remove(p); }
    public int MicrotaskCount => _microtasks.Count;
    public void PostMicrotask(Action a)
    {
        // A settle arriving from outside the driver thread (worker-thread I/O
        // completion) arms the drain through the event loop.
        if (Environment.CurrentManagedThreadId != _mainThreadId)
            System.Threading.Interlocked.Increment(ref DrainArmsLoop);
        _microtasks.Enqueue(a);
    }
    public void DrainMicrotasks(int budget = 100000)
    {
        int n = 0;
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        long budgetTicks = DrainEvalBudgetUs * System.Diagnostics.Stopwatch.Frequency / 1000000L;
        while (n++ < budget && _microtasks.TryDequeue(out var a))
        {
            EvalCost = 0;
            try { a(); } catch (Exception e) { Objects.ReportRuntimeError("microtask: " + e.Message); }
            // Yield to the event loop once this turn's eval budget is spent;
            // the remainder is delivered on the next loop pass.
            if (!_microtasks.IsEmpty && System.Diagnostics.Stopwatch.GetTimestamp() - start > budgetTicks)
            {
                DrainYields++;
                break;
            }
        }
    }

    /// <summary>Settle async_yield() promises: the event loop got a turn.</summary>
    public void SettlePendingYields()
    {
        if (PendingYields.Count == 0) return;
        var yields = PendingYields.ToArray();
        PendingYields.Clear();
        DrainArmsLoop++;
        foreach (var p in yields) SettlePromise(p, 1, LpcValue.Zero);
    }

    public void SettlePromise(LpcPromise p, int state, LpcValue value, bool fromAdoption = false)
    {
        if (p.State != 0) return;
        if (!fromAdoption && p.AdoptedSource != null && value is not LpcPromise) return;
        if (state == 1 && value is LpcPromise other)
        {
            if (other == p) { SettlePromise(p, 2, new LpcString("*promise resolved with itself")); return; }
            p.AdoptedSource = new WeakReference<LpcPromise>(other);
            _adoptedPending.Add(p);
            other.Handlers.Add(new PromiseHandler { Chained = p });
            if (other.State != 0) ScheduleHandlers(other);
            return;
        }
        p.AdoptedSource = null;
        _adoptedPending.Remove(p);
        p.State = state;
        p.Result = value;
        ScheduleHandlers(p);
    }

    public void CheckAdoptedCollected(LpcPromise p)
    {
        if (p.State != 0 || p.AdoptedSource == null) return;
        if (!p.AdoptedSource.TryGetTarget(out var src))
            SettlePromise(p, 2, new LpcString("*adopted promise was collected\n"), fromAdoption: true);
        else if (src.State != 0)
            // Source settled; its delivery may still be queued. Adopt the
            // outcome directly rather than mistaking it for collected.
            SettlePromise(p, src.State, src.Result, fromAdoption: true);
        else if (!IsReachable(src))
            SettlePromise(p, 2, new LpcString("*adopted promise was collected\n"), fromAdoption: true);
    }

    public void CheckAdoptedPending()
    {
        foreach (var p in _adoptedPending.ToArray()) CheckAdoptedCollected(p);
        foreach (var (p, onCollected) in _collectedWatch.ToArray())
        {
            if (p.State != 0) { _collectedWatch.Remove((p, onCollected)); continue; }
            if (!IsReachable(p))
            {
                _collectedWatch.Remove((p, onCollected));
                onCollected();
            }
        }
    }

    readonly List<(LpcPromise, Action)> _collectedWatch = new();
    public void WatchCollected(LpcPromise p, Action onCollected) => _collectedWatch.Add((p, onCollected));

    public void AttachInternal(LpcPromise p, Action<LpcPromise> cb)
    {
        p.Handlers.Add(new PromiseHandler { Internal = cb });
        if (p.State != 0) ScheduleHandlers(p);
    }

    /// <summary>Apply pending replace_program swaps (backend sweep).</summary>
    public void ApplyPendingReplacements()
    {
        foreach (var obj in Objects.AllObjects.ToArray())
        {
            var target = obj.PendingProgram;
            if (target == null) continue;
            obj.PendingProgram = null;
            var old = new Dictionary<string, LpcValue>();
            for (int vi = 0; vi < obj.Program.Variables.Length && vi < obj.Variables.Length; vi++)
                old[obj.Program.Variables[vi].Name] = obj.Variables[vi];
            obj.Program = target;
            obj.Variables = target.Variables
                .Select(v => old.TryGetValue(v.Name, out var val) ? val : LpcUndefined.Instance)
                .ToArray();
            foreach (var frame in ParkedFrames.Where(f => f.Object == obj).ToArray())
            {
                ParkedFrames.Remove(frame);
                frame.Awaiting = null;
                if (frame.AsyncPromise != null)
                {
                    frame.AsyncPromise.ParkedFrame = null;
                    SettlePromise(frame.AsyncPromise, 2, new LpcString("*program replaced\n"));
                }
            }
        }
    }

    // trace_start/trace_end state
    public string TraceFile;
    public long TraceEvents;
    public bool TraceEnabled;

    // Is this value reachable from a live root (frames, stack, globals,
    // parked coroutines, call_outs, pending yields)? The adoption link
    // itself is weak and deliberately not traversed.
    bool IsReachable(LpcValue needle)
    {
        var seen = new HashSet<object>();
        bool Walk(LpcValue v)
        {
            if (v == null) return false;
            if (ReferenceEquals(v, needle)) return true;
            if (!seen.Add(v)) return false;
            switch (v)
            {
                case LpcArray arr: return arr.Items.Any(Walk);
                case LpcMapping m: return m.Keys().Any(Walk) || m.Values().Any(Walk);
                case LpcClass cls: return cls.Fields.Any(Walk);
                case LpcFunction fn: return fn.BoundArgs.Any(Walk);
                case LpcRef r: try { return Walk(r.Get()); } catch { return false; }
                case LpcPromise pr:
                    if (Walk(pr.Result)) return true;
                    foreach (var h in pr.Handlers.Cast<PromiseHandler>())
                    {
                        if (Walk(h.OnFulfilled) || Walk(h.OnRejected) || Walk(h.Chained)) return true;
                        if (h.Parked != null && (h.Parked.Locals.Any(Walk) ||
                            (h.Parked.SavedStack?.Any(Walk) ?? false) || Walk(h.Parked.Awaiting))) return true;
                    }
                    return false;
                default: return false;
            }
        }
        if (_stack.Any(Walk)) return true;
        foreach (var f in _frames)
            if (f.Locals.Any(Walk) || Walk(f.AsyncPromise) || Walk(f.Awaiting)) return true;
        foreach (var f in ParkedFrames)
            if (f.Locals.Any(Walk) || (f.SavedStack?.Any(Walk) ?? false) ||
                Walk(f.AsyncPromise) || Walk(f.Awaiting)) return true;
        foreach (var o in Objects.AllObjects)
            if (o.Variables.Any(Walk)) return true;
        foreach (var co in Loop.PendingCallOuts())
            if (co.Args.Any(Walk) || Walk(co.FnValue) || Walk(co.Promise)) return true;
        if (PendingYields.Any(Walk)) return true;
        lock (_driverHeld) { if (_driverHeld.Any(Walk)) return true; }
        return false;
    }

    void ScheduleHandlers(LpcPromise p)
    {
        var handlers = p.Handlers.Cast<PromiseHandler>().ToArray();
        p.Handlers.Clear();
        foreach (var h in handlers)
            PostMicrotask(() => RunHandler(p, h));
    }

    void RunHandler(LpcPromise p, PromiseHandler h)
    {
        if (h.Internal != null) { h.Internal(p); return; }
        if (h.Parked != null)
        {
            ResumeFrame(h.Parked, p.State == 1 ? p.Result : null, p.State != 1 ? p.Result : null);
            return;
        }
        bool Claimed() => h.Chained?.AdoptedSource != null &&
            !(h.Chained.AdoptedSource.TryGetTarget(out var src) && src == p);
        var fn = p.State == 1 ? h.OnFulfilled : h.OnRejected;
        if (fn == null)
        {
            if (h.Chained != null && !Claimed()) SettlePromise(h.Chained, p.State, p.Result, fromAdoption: h.Chained.AdoptedSource != null);
            return;
        }
        try
        {
            var r = CallFunctionValue(fn, new[] { p.Result ?? LpcValue.Zero });
            if (h.Chained != null && !Claimed()) SettlePromise(h.Chained, 1, r);
        }
        catch (Exception e)
        {
            if (h.Chained != null && !Claimed()) SettlePromise(h.Chained, 2, new LpcString(e.Message));
        }
    }

    public LpcPromise TrackPromise(LpcPromise p, string kind, LpcObjectInstance owner = null)
    {
        var o = owner ?? CurrentObject;
        p.Kind = kind;
        p.Owner = o?.Value ?? LpcValue.Zero;
        p.OwnerAlive = () => o != null && !o.Destructed;
        return p;
    }

    public LpcPromise ThenPromise(LpcPromise p, LpcFunction onF, LpcFunction onR, bool track = true)
    {
        var chained = new LpcPromise();
        if (track) TrackPromise(chained, "then");
        var h = new PromiseHandler { OnFulfilled = onF, OnRejected = onR, Chained = chained };
        p.Handlers.Add(h);
        if (p.State != 0) ScheduleHandlers(p);
        return chained;
    }

    public readonly List<Frame> ParkedFrames = new();
    long _frameIdSeq;
    public long DrainYields;

    public void PruneParked()
    {
        foreach (var frame in ParkedFrames.Where(f => f.Object == null || f.Object.Destructed).ToArray())
        {
            ParkedFrames.Remove(frame);
            frame.Awaiting = null;
            if (frame.AsyncPromise != null)
            {
                frame.AsyncPromise.ParkedFrame = null;
                SettlePromise(frame.AsyncPromise, 2, new LpcString("object destructed"));
            }
        }
    }

    public void AbandonParked(LpcObjectInstance obj)
    {
        foreach (var frame in ParkedFrames.Where(f => f.Object == obj).ToArray())
        {
            ParkedFrames.Remove(frame);
            frame.Awaiting = null;
            if (frame.AsyncPromise != null)
            {
                frame.AsyncPromise.ParkedFrame = null;
                SettlePromise(frame.AsyncPromise, 2, new LpcString("object destructed"));
            }
        }
    }

    public bool CancelParked(LpcPromise p)
    {
        if (p.ParkedFrame is not Frame frame) return false;
        p.Cancelled = false;
        p.ParkedFrame = null;
        ParkedFrames.Remove(frame);
        PostMicrotask(() => ResumeFrame(frame, null, new LpcString("*async function cancelled")));
        return true;
    }

    void ResumeFrame(Frame frame, LpcValue value, LpcValue error)
    {
        ParkedFrames.Remove(frame);
        if (frame.Object != null && frame.Object.Destructed)
        {
            frame.Awaiting = null;
            if (frame.AsyncPromise != null)
            {
                frame.AsyncPromise.ParkedFrame = null;
                SettlePromise(frame.AsyncPromise, 2, new LpcString("*object destructed\n"));
            }
            return;
        }
        frame.Awaiting = null;
        if (frame.AsyncPromise != null) frame.AsyncPromise.ParkedFrame = null;
        int stackBase = _stack.Count;
        frame.StackBase = stackBase;
        foreach (var v in frame.SavedStack) Push(v);
        if (error == null) Push(value ?? LpcValue.Zero);
        else frame.PendingThrow = error;
        int catchBase = _catchTargets.Count;
        foreach (var c in frame.SavedCatch) _catchTargets.Push(c);
        _callDepth++;
        _frames.Add(frame);
        _varargsStack.Add(LpcArray.Empty);
        try
        {
            var result = RunFunction(frame);
            RunDefers(frame);
            SettlePromise(frame.AsyncPromise, 1, result);
        }
        catch (SuspendException) { }
        catch (Exception e)
        {
            RunDefers(frame);
            SettlePromise(frame.AsyncPromise, e.Message == "*async function cancelled" ? 3 : 2, new LpcString(e.Message));
        }
        finally
        {
            _callDepth--;
            _frames.RemoveAt(_frames.Count - 1);
            _varargsStack.RemoveAt(_varargsStack.Count - 1);
            while (_stack.Count > stackBase) PopDiscard();
            while (_catchTargets.Count > catchBase) _catchTargets.Pop();
        }
    }

    void RunDefers(Frame frame)
    {
        for (int i = frame.Defers.Count - 1; i >= 0; i--)
        {
            try { CallFunctionValue(frame.Defers[i], Array.Empty<LpcValue>()); } catch { }
        }
        frame.Defers.Clear();
    }

    public readonly Driver.ObjectManager Objects;
    public readonly EfunTable Efuns;
    public readonly Driver.SimulEfunRegistry Simul;
    public readonly Driver.Config Config;
    public readonly Driver.EventLoop Loop;
    readonly List<LpcValue> _stack = new(256);
    readonly List<Frame> _frames = new();
    readonly List<LpcArray> _varargsStack = new();
    // Number of extra args added by call-site spread expansions in the current
    // call (FluffOS's num_varargs); consumed by the next call instruction.
    int _extraArgs;
    readonly Stack<(Frame Frame, int Target, int StackDepth)> _catchTargets = new();
    public LpcObjectInstance ThisPlayer;
    public LpcObjectInstance PreviousObject;
    public long EvalCost;
    public long MaxEvalCost;
    public int HookDepth;
    int _callDepth;

    public Interpreter(Driver.ObjectManager objects, EfunTable efuns, Driver.SimulEfunRegistry simul,
                       Driver.Config config, Driver.EventLoop loop)
    {
        Objects = objects; Efuns = efuns; Simul = simul; Config = config; Loop = loop;
        _mainThreadId = Environment.CurrentManagedThreadId;
        MaxEvalCost = config.MaxEvalCost;
    }

    public LpcObjectInstance CurrentObjectOverride;
    // Forced override (function-pointer efun dispatch) wins over the top
    // frame; the driver's command-dispatch override only supplies a current
    // object while no LPC frame is running, so this_object()/save_object()
    // inside call_other still see the callee, not the commanding player.
    public bool CurrentObjectOverrideForced;
    public bool MasterExecuting;
    public bool IsExecuting(LpcObjectInstance o) => _frames.Any(f => f.Object == o) || (MasterExecuting && o == Objects.MasterObject);
    public LpcObjectInstance CurrentObject =>
        CurrentObjectOverrideForced && CurrentObjectOverride != null ? CurrentObjectOverride
        : _frames.Count > 0 ? _frames[^1].Object
        : CurrentObjectOverride;
    public string CurrentVerb;
    public string NextOrigin;
    public string OriginOverride;
    public string CurrentOrigin => OriginOverride ?? (_frames.Count > 0 ? _frames[^1].Origin : "driver");
    public IReadOnlyList<Frame> Frames => _frames;
    public readonly HookRegistry Hooks = new();
    public string NotifyFail;

    /// <summary>Send text to the current player, or to the driver console when none. </summary>
    public void Write(string text)
    {
        var session = ThisPlayer?.Session ?? CurrentObject?.Session;
        if (session != null) session.Send(text);
        else Console.Write(text);
    }

    public LpcValue SetNotifyFail(string message)
    {
        if (ThisPlayer?.Session != null) NotifyFail = message;
        return LpcValue.Zero;
    }

    public Action<int> ShutdownCallback;
    Op _lastFailingOp;
    int _lastFailingPc;

    public void Shutdown(int code)
    {
        if (ShutdownCallback != null) { ShutdownCallback(code); return; }
        Loop.ShutdownRequested = true;
        Loop.ShutdownCode = code;
    }
    public LpcArray VarArgs => _varargsStack.Count > 0 ? _varargsStack[^1] : LpcArray.Empty;
    public int CallDepth => _callDepth;

    readonly Dictionary<LpcMapping, int> _eachStates = new();

    /// <summary>Per-mapping iteration cursor used by each(); restarts when exhausted.</summary>
    /// <summary>Field index for a class member name; global class registry by name.</summary>
    public int ClassFieldIndex(string className, string fieldName)
    {
        if (Objects.ClassFields.TryGetValue(className, out var fields))
        {
            int i = Array.IndexOf(fields, fieldName);
            if (i >= 0) return i;
        }
        throw new LpcRuntimeException("Class " + className + " has no member " + fieldName);
    }

    public int NextEachIndex(LpcMapping m)
    {
        _eachStates.TryGetValue(m, out int index);
        _eachStates[m] = index + 1;
        return index;
    }
    public int MaxCallDepth => Config.MaxCallDepth;
    public sealed class ProceedFrame { public Func<LpcValue[], LpcValue> Fn; public bool Proceeded; public LpcValue Result; public LpcObjectInstance Obj; public Program ProgramAtStart; }
    public readonly Stack<ProceedFrame> ProceedStack = new();

    // ---- public API ----

    public LpcValue CallFunction(LpcObjectInstance obj, string name, params LpcValue[] args)
    {
        if (obj == null || obj.Destructed) throw new LpcRuntimeException("Object is destructed.");
        var fn = Objects.FindFunction(obj, name);
        if (fn == null)
        {
            if (name == "create" || name == "reset" || name == "init" || name == "heart_beat" || name == "clean_up" || name == "on_destruct") return LpcValue.Zero;
            throw new LpcRuntimeException("Call of undefined function " + name + "() in " + obj.ObjectName);
        }
        return Execute(obj, fn, args);
    }

    public LpcValue CallFunctionSafe(LpcObjectInstance obj, string name, params LpcValue[] args)
    {
        try { return CallFunction(obj, name, args); }
        catch (LpcRuntimeException e) { Objects.ReportRuntimeError(e.Message, obj, name); return LpcValue.Zero; }
        catch (LpcCompileException e) { Objects.ReportRuntimeError(e.Message, obj, name); return LpcValue.Zero; }
    }

    public bool HasFunction(LpcObjectInstance obj, string name) => Objects.FindFunction(obj, name) != null;

    /// <summary>Call a function value (function pointer, possibly with bound args).</summary>
    public LpcValue CallFunctionValue(LpcFunction fn, LpcValue[] args)
    {
        var target = Objects.ObjectFromValue(fn.Target);
        if (target == null) throw new LpcRuntimeException("Function target object is gone");
        var allArgs = fn.BoundArgs.Length == 0 ? args : fn.BoundArgs.Concat(args).ToArray();
        if (fn.CodeProgram is Program codeProg)
        {
            if (!ReferenceEquals(codeProg, target.Program) && codeProg.FileName == target.Program?.FileName)
            {
                var ndef = target.Program.FindFunction(fn.Name);
                if (ndef != null && !fn.Name.StartsWith("__")) { NextOrigin = "function pointer"; return Execute(target, ndef, allArgs); }
                throw new LpcRuntimeException("Stale function pointer: program was recompiled");
            }
            var cdef = codeProg.FindFunction(fn.Name);
            if (cdef != null) { NextOrigin = "functional"; return ExecuteWithCodeOwner(target, cdef, codeProg, allArgs); }
        }
        var def = Objects.FindFunction(target, fn.Name);
        if (def != null) { NextOrigin = fn.Name.StartsWith("__expr") || fn.Name.StartsWith("__lambda") ? "functional" : "function pointer"; return Execute(target, def, allArgs); }
        var efun = Efuns.Get(fn.Name);
        if (efun != null)
        {
            var prev = OriginOverride;
            var prevObj = CurrentObjectOverride;
            bool prevForced = CurrentObjectOverrideForced;
            OriginOverride = "function pointer";
            CurrentObjectOverride = target;
            CurrentObjectOverrideForced = true;
            try { return efun(this, allArgs); }
            finally { OriginOverride = prev; CurrentObjectOverride = prevObj; CurrentObjectOverrideForced = prevForced; }
        }
        var simul = Simul.Resolve(fn.Name);
        if (simul != null) return CallFunction(simul, fn.Name, allArgs);
        throw new LpcRuntimeException("Undefined function " + fn.Name + " in " + target.ObjectName);
    }

    // ---- execution ----

    /// <summary>Run a global-variable initializer whose code lives in a separate mini program.</summary>
    public LpcValue ExecuteInitializer(LpcObjectInstance obj, FunctionDef fn, Program owner, LpcValue[] args)
    {
        var objProgram = obj.Program;
        return ExecuteWithCodeOwner(obj, fn, owner, args);
    }

    static LpcRef MakeTempRef() { LpcValue cell = LpcUndefined.Instance; return new LpcRef(() => cell, v => cell = v); }
    LpcValue ExecuteWithCodeOwner(LpcObjectInstance obj, FunctionDef fn, Program codeOwner, LpcValue[] args)
    {
        if (_callDepth >= Config.MaxCallDepth)
            throw new LpcRuntimeException("*Too deep recursion.\n" + string.Join(" <- ", _frames.Select(f => f.Object.ObjectName + "::" + f.Function.Name)));
        var frame = new Frame { Object = obj, Function = fn, CodeOwner = codeOwner, Locals = new LpcValue[Math.Max(fn.LocalCount, fn.ArgCount)], Origin = NextOrigin ?? "call_other", CallerObject = _frames.Count > 0 ? _frames[^1].Object : null };
        NextOrigin = null;
        for (int i = 0; i < frame.Locals.Length; i++) frame.Locals[i] = LpcUndefined.Instance;
        for (int i = 0; i < fn.ArgCount && i < args.Length; i++)
            frame.Locals[i] = fn.RefParams != null && i < fn.RefParams.Length && fn.RefParams[i] && args[i] is not LpcRef
                ? args[i] is LpcUndefined ? MakeTempRef() : new LpcRef(() => throw new LpcRuntimeException("Reference to a temporary value"), v => throw new LpcRuntimeException("Reference to a temporary value"))
                : args[i];
        int stackBase = _stack.Count;
        _callDepth++;
        _frames.Add(frame);
        if (fn.IsAsync) frame.AsyncPromise = TrackPromise(new LpcPromise { BodyOwned = true }, "async", obj);
        try
        {
            var result = RunFunction(frame);
            RunDefers(frame);
            if (fn.IsAsync) { SettlePromise(frame.AsyncPromise, 1, result); return frame.AsyncPromise; }
            return result;
        }
        catch (SuspendException) { return frame.AsyncPromise; }
        catch (LpcRuntimeException e) when (fn.IsAsync)
        {
            RunDefers(frame);
            SettlePromise(frame.AsyncPromise, e.Message == "*async function cancelled" ? 3 : 2, new LpcString(e.Message));
            return frame.AsyncPromise;
        }
        finally
        {
            _callDepth--;
            _frames.RemoveAt(_frames.Count - 1);
            while (_stack.Count > stackBase) PopDiscard();
        }
    }

    public LpcValue Execute(LpcObjectInstance obj, FunctionDef fn, LpcValue[] args)
    {
        if (Hooks.HasPoint("function") && !fn.Name.StartsWith("__"))
        {
            var hooks = Hooks.Matching("function", obj, fn.Name, NextOrigin ?? "call_other");
            string callerProg = _frames.Count > 0 ? (_frames[^1].Object.Program.FileName ?? "").TrimStart('/') : "";
            if (!callerProg.EndsWith(".lpc")) callerProg += ".lpc";
            hooks = hooks.Where(h => !(h.Spec != null && h.Spec.Contains(new LpcString("exclude_caller_program")) &&
                h.Spec[new LpcString("exclude_caller_program")] is LpcString ep && ep.ToString().TrimStart('/') == callerProg)).ToList();
            if (hooks.Count > 0)
            {
                var caller = _frames.Count > 0 ? _frames[^1].Object : obj;
                var progBefore = obj.Program;
                foreach (var h in hooks.Where(h => h.Flags == 0))
                    Hooks.InvokeHook(this, h, caller, obj, fn.Name, args);
                if (!ReferenceEquals(progBefore, obj.Program))
                {
                    var nfn = obj.Program.FindFunction(fn.Name);
                    if (nfn != null) fn = nfn;
                }
                foreach (var h in hooks.Where(h => (h.Flags & 0x01) != 0))
                {
                    var r = Hooks.InvokeHook(this, h, caller, obj, fn.Name, args);
                    if (r is LpcArray arr && arr.Length > 0) return arr.Items[0];
                    if (r.IsTrue) throw new LpcRuntimeException("hook refused call to " + fn.Name);
                }
                var around = hooks.FirstOrDefault(h => (h.Flags & 0x04) != 0);
                LpcValue result;
                if (around != null)
                {
                    var pf = new ProceedFrame { Fn = newArgs => ExecuteInner(obj, fn, newArgs ?? args), Obj = obj, ProgramAtStart = obj.Program };
                    ProceedStack.Push(pf);
                    try { result = Hooks.InvokeHook(this, around, caller, obj, fn.Name, args); }
                    finally { ProceedStack.Pop(); }
                    if (Hooks.LastHandlerError)
                        result = pf.Proceeded ? pf.Result : ExecuteInner(obj, obj.Program.FindFunction(fn.Name) ?? fn, args);
                    else if (!Hooks.IsAttached(around.Id) && pf.Proceeded)
                        result = pf.Result;
                }
                else result = ExecuteInner(obj, fn, args);
                foreach (var h in hooks.Where(h => (h.Flags & 0x02) != 0 && Hooks.IsAttached(h.Id)))
                    Hooks.InvokeHook(this, h, caller, obj, fn.Name, args, result, true);
                return result;
            }
        }
        return ExecuteInner(obj, fn, args);
    }

    LpcValue ExecuteInner(LpcObjectInstance obj, FunctionDef fn, LpcValue[] args)
    {
        if (TraceEnabled)
        {
            TraceEvents += 2;
            if (TraceEvents > 1000000) TraceEnabled = false;   // buffer full; flush still resets
        }
        if (_callDepth >= Config.MaxCallDepth)
            throw new LpcRuntimeException("*Too deep recursion.\n" + string.Join(" <- ", _frames.Select(f => f.Object.ObjectName + "::" + f.Function.Name)));
        // Rest param (mixed *rest...): callers that pass raw args (call_other,
        // function pointers, apply) still get the trailing args packed into an array.
        if (fn.HasRestParam && (args.Length != fn.ArgCount || args.Length == 0 || args[^1] is not LpcArray))
        {
            int fixedCount = Math.Max(0, fn.ArgCount - 1);
            var packed = new LpcValue[fn.ArgCount];
            for (int i = 0; i < fixedCount; i++) packed[i] = i < args.Length ? args[i] : LpcUndefined.Instance;
            packed[fixedCount] = new LpcArray(args.Skip(fixedCount).ToArray());
            args = packed;
        }
        var frame = new Frame { Object = obj, Function = fn, CodeOwner = obj.Program, Locals = new LpcValue[Math.Max(fn.LocalCount, fn.ArgCount)], Origin = NextOrigin ?? "call_other", CallerObject = _frames.Count > 0 ? _frames[^1].Object : null };
        NextOrigin = null;
        for (int i = 0; i < frame.Locals.Length; i++) frame.Locals[i] = LpcUndefined.Instance;
        for (int i = 0; i < fn.ArgCount && i < args.Length; i++)
            frame.Locals[i] = fn.RefParams != null && i < fn.RefParams.Length && fn.RefParams[i] && args[i] is not LpcRef
                ? args[i] is LpcUndefined ? MakeTempRef() : new LpcRef(() => throw new LpcRuntimeException("Reference to a temporary value"), v => throw new LpcRuntimeException("Reference to a temporary value"))
                : args[i];
        _varargsStack.Add(fn.IsVarargs && args.Length > fn.ArgCount
            ? new LpcArray(args.Skip(fn.ArgCount).ToArray())
            : LpcArray.Empty);
        int stackBase = _stack.Count;
        frame.StackBase = stackBase;
        int catchBase = _catchTargets.Count;
        _callDepth++;
        _frames.Add(frame);
        var savedPrevious = PreviousObject;
        if (_frames.Count > 1) PreviousObject = _frames[^2].Object;
        else if (PreviousObject == null) PreviousObject = Objects.MasterObject;
        bool isAsync = fn.IsAsync;
        if (isAsync)
        {
            frame.AsyncPromise = TrackPromise(new LpcPromise { BodyOwned = true }, "async", obj);
            string rt = (fn.ReturnType ?? "").Trim();
            frame.AsyncPromise.TypeTag =
                rt.StartsWith("class ") || rt == "class" ? "class" :
                rt.EndsWith("*") ? "array" :
                rt is "int" or "float" or "string" or "mapping" or "object" or "buffer" or "function" ? rt :
                null;
        }
        try
        {
            var result = RunFunction(frame);
            RunDefers(frame);
            if (isAsync) { SettlePromise(frame.AsyncPromise, 1, result); return frame.AsyncPromise; }
            return result;
        }
        catch (SuspendException)
        {
            return frame.AsyncPromise;
        }
        catch (LpcRuntimeException e)
        {
            RunDefers(frame);
            if (isAsync) { SettlePromise(frame.AsyncPromise, e.Message == "*async function cancelled" ? 3 : 2, new LpcString(e.Message)); return frame.AsyncPromise; }
            throw;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (e is not LpcRuntimeException) { }
            throw new LpcRuntimeException(e.Message + " [" + e.GetType().Name + " in " + frame.Function.Name + "@" + frame.Object.ObjectName + " op " + _lastFailingOp + " pc " + _lastFailingPc + " at " + e.StackTrace?.Split('\n').FirstOrDefault()?.Trim() + "]");
        }
        finally
        {
            _callDepth--;
            _frames.RemoveAt(_frames.Count - 1);
            _varargsStack.RemoveAt(_varargsStack.Count - 1);
            while (_stack.Count > stackBase) PopDiscard();
            while (_catchTargets.Count > catchBase) _catchTargets.Pop();
            PreviousObject = savedPrevious;
        }
    }

    LpcValue RunFunction(Frame frame)
    {
        var code = frame.Function.Code;
        int pc = frame.Pc;
        if (frame.PendingThrow != null)
        {
            var err = frame.PendingThrow;
            frame.PendingThrow = null;
            if (_catchTargets.Count > 0 && ReferenceEquals(_catchTargets.Peek().Frame, frame))
            {
                var entry = _catchTargets.Pop();
                while (_stack.Count > entry.StackDepth) PopDiscard();
                Push(err);
                pc = entry.Target;
            }
            else throw new LpcRuntimeException(Values.ToText(err)) { ThrownValue = err };
        }
        while (true)
        {
            if (pc < 0 || pc >= code.Count) throw new LpcRuntimeException("PC out of range in " + frame.Function.Name);
            var ins = code[pc++];
            frame.Pc = pc;
            EvalCost++;
            if (EvalCost > MaxEvalCost)
                throw new LpcRuntimeException("*Too long evaluation. Execution aborted.\n");
            try
            {
                switch (ins.Op)
                {
                    case Op.Push: { var cv = frame.CodeOwner.Constants[ins.A]; Push(cv is LpcString cs ? new LpcString((byte[])cs.Bytes.Clone()) : cv); break; }
                    case Op.PushString: Push(new LpcString(frame.CodeOwner.Strings[ins.A])); break;
                    case Op.PushZero: Push(LpcValue.Zero); break;
                    case Op.PushUndefined: Push(LpcUndefined.Instance); break;
                    case Op.PushOne: Push(new LpcInt(1)); break;
                    case Op.PushLocal: { var v = frame.Locals[ins.A]; Push(ins.B == 0 && v is LpcString ls ? new LpcString((byte[])ls.Bytes.Clone()) : v); break; }
                    case Op.PushGlobal: { var v = ins.A >= 0 ? frame.Object.GetVar(ins.A) : frame.Object.GetVar(frame.CodeOwner.GlobalNameMap[frame.CodeOwner.Strings[-1 - ins.A]]); Push(ins.B == 0 && v is LpcString gs ? new LpcString((byte[])gs.Bytes.Clone()) : v); break; }
                    case Op.Pop: PopDiscard(); break;
                    case Op.Dup: Push(Peek()); break;
                    case Op.Dup2: { var b = PopTake(); var a = PopTake(); Push(a); Push(b); Push(a); Push(b); break; }
                    case Op.Dup3: { var c = PopTake(); var b = PopTake(); var a = PopTake(); Push(a); Push(b); Push(c); Push(a); Push(b); Push(c); break; }
                    case Op.Swap: { var b = PopTake(); var a = PopTake(); Push(b); Push(a); break; }
                    case Op.Add: BinaryAdd(); break;
                    case Op.CompoundAdd: { var b = PopTake(); var a = PopTake(); if (a is LpcUndefined && b is LpcString) throw new LpcRuntimeException("*Bad types for +=: undefined and string\n"); Push(AddValues(a, b)); break; }
                    case Op.Sub: BinarySub(); break;
                    case Op.Mul: BinaryArith((a, b) => a * b, (a, b) => a * b); break;
                    case Op.Div: BinaryDivide(); break;
                    case Op.Mod: BinaryMod(); break;
                    case Op.And: BinaryArraySetOp((a, b) => ArrayIntersect((LpcArray)a, (LpcArray)b), (a, b) => a & b); break;
                    case Op.Or: BinaryArraySetOp((a, b) => ArrayUnion((LpcArray)a, (LpcArray)b), (a, b) => a | b); break;
                    case Op.Xor: BinaryArraySetOp((a, b) => ArrayXor((LpcArray)a, (LpcArray)b), (a, b) => a ^ b); break;
                    case Op.Not: Push(PopTake().LogicalNot()); break;
                    case Op.BitNot: Push(new LpcInt(~Values.ToLong(PopTake()))); break;
                    case Op.Neg: Push(Negate(PopTake())); break;
                    case Op.LShift: BinaryBit((a, b) => a << (int)(b & 63)); break;
                    case Op.RShift: BinaryBit((a, b) => a >> (int)(b & 63)); break;
                    case Op.Eq: { var b = PopTake(); var a = PopTake(); Push(Values.EqualOperator(a, b) ? new LpcInt(1) : LpcValue.Zero); break; }
                    case Op.Ne: { var b = PopTake(); var a = PopTake(); Push(Values.EqualOperator(a, b) ? LpcValue.Zero : new LpcInt(1)); break; }
                    case Op.Lt: { var b = PopTake(); var a = PopTake(); Push(Values.CompareStrict(a, b) < 0 ? new LpcInt(1) : LpcValue.Zero); break; }
                    case Op.Gt: { var b = PopTake(); var a = PopTake(); Push(Values.CompareStrict(a, b) > 0 ? new LpcInt(1) : LpcValue.Zero); break; }
                    case Op.Le: { var b = PopTake(); var a = PopTake(); Push(Values.CompareStrict(a, b) <= 0 ? new LpcInt(1) : LpcValue.Zero); break; }
                    case Op.Ge: { var b = PopTake(); var a = PopTake(); Push(Values.CompareStrict(a, b) >= 0 ? new LpcInt(1) : LpcValue.Zero); break; }
                    case Op.Inc: Push(IncDec(PopTake(), 1)); break;
                    case Op.Dec: Push(IncDec(PopTake(), -1)); break;
                    case Op.AssignLocal: frame.Locals[ins.A] = PopTake(); break;
                    case Op.Deref:
                        {
                            var v = PopTake();
                            var d = v is LpcRef r ? r.Deref() : v;
                            Push(ins.A == 0 && d is LpcString ds ? new LpcString((byte[])ds.Bytes.Clone()) : d);
                            break;
                        }
                    case Op.DerefStore:
                        {
                            var value = PopTake();
                            var cell = PopTake();
                            if (cell is LpcRef r) r.DerefSet(value);
                            Push(value);
                            break;
                        }
                    case Op.MakeCellRef:
                        {
                            LpcValue cell = PopTake();
                            Push(new LpcRef(() => cell, v => cell = v));
                            break;
                        }
                    case Op.MakeDeadRef:
                        PopDiscard();
                        Push(new LpcRef(() => throw new LpcRuntimeException("Reference to a temporary value"), v => throw new LpcRuntimeException("Reference to a temporary value")));
                        break;
                    case Op.MakeRefLocal:
                        {
                            int slot = ins.A;
                            Push(new LpcRef(() => frame.Locals[slot], v => frame.Locals[slot] = v));
                            break;
                        }
                    case Op.MakeRefGlobal:
                        {
                            int g = ins.A >= 0 ? ins.A : frame.CodeOwner.GlobalNameMap[frame.CodeOwner.Strings[-1 - ins.A]];
                            var obj = frame.Object;
                            Push(new LpcRef(() => obj.GetVar(g), v => obj.SetVar(g, v)));
                            break;
                        }
                    case Op.ToInt:
                        {
                            var v = PopTake();
                            Push(v is LpcFloat fl ? new LpcInt((long)fl.Value) : v);
                            break;
                        }
                    case Op.ToFloat:
                        {
                            var v = PopTake();
                            Push(v is LpcInt n ? new LpcFloat(n.Value) : v);
                            break;
                        }
                    case Op.ThrowMsg:
                        throw new LpcRuntimeException(frame.CodeOwner.Strings[ins.A]);
                    case Op.ToBuffer:
                        {
                            var v = PopTake();
                            Push(ToBufferValue(v));
                            break;
                        }
                    case Op.MakeRefIndex:
                        {
                            // stack: [container, index] -> an LpcRef to that element
                            var idx = PopTake();
                            var container = PopTake();
                            if (ins.A != 0 && container is not LpcMapping)
                                idx = new LpcInt(ResolveIndex(container, idx, true));
                            Push(MakeIndexRef(container, idx));
                            break;
                        }
                    case Op.MakeRefIndexOwner:
                        {
                            // stack: [ownerRef, index] -> ref that re-resolves
                            // the owner cell on every access.
                            var idx = PopTake();
                            var owner = PopTake() as LpcRef
                                ?? throw new LpcRuntimeException("Reference to a temporary value");
                            Push(MakeOwnerIndexRef(owner, idx, ins.A != 0));
                            break;
                        }
                    case Op.AssignGlobal: frame.Object.SetVar(ins.A, PopTake()); break;
                    case Op.AssignGlobalName: frame.Object.SetVar(frame.CodeOwner.GlobalNameMap[frame.CodeOwner.Strings[ins.A]], PopTake()); break;
                    case Op.StoreGlobalName: frame.Object.SetVar(frame.CodeOwner.GlobalNameMap[frame.CodeOwner.Strings[ins.A]], Peek()); break;
                    case Op.StoreLocal: frame.Locals[ins.A] = Peek(); break;
                    case Op.StoreGlobal: frame.Object.SetVar(ins.A, Peek()); break;
                    case Op.Index: DoIndex(); break;
                    case Op.MemberIndex:
                        {
                            var nameV = PopTake();
                            var target = PopTake();
                            if (target is LpcClass cls) Push(cls.Fields[ClassFieldIndex(cls.Name, Values.ToText(nameV))]);
                            else if (target is LpcMapping m) Push(m[nameV]);
                            else if (ins.A != 0) Push(LpcUndefined.Instance);
                            else throw new LpcRuntimeException("*Tried to take a member of something that isn't a mapping.\n");
                            break;
                        }
                    case Op.MakeClass:
                        {
                            var fields = new LpcValue[ins.B];
                            for (int i = ins.B - 1; i >= 0; i--) fields[i] = PopTake();
                            Push(new LpcClass(frame.CodeOwner.ClassNames[ins.A], fields));
                            break;
                        }
                    case Op.IndexReverse: DoIndexReverse(); break;
                    case Op.IndexRange: DoIndexRange(ins.A); break;
                    case Op.IndexLvalue:
                        {
                            var value = PopTake();
                            var idx = PopTake();
                            var target = PopTake();
                            if (target is LpcClass cls) { cls.Fields[ClassFieldIndex(cls.Name, Values.ToText(idx))] = value; Push(value); }
                            else if (target is LpcMapping mp) { mp[idx] = value; Push(value); }
                            else if (idx is not LpcInt and not LpcUndefined) throw new LpcRuntimeException("*Illegal type of index\n");
                            else Push(IndexAssign(target, ResolveIndex(target, idx, ins.A != 0), value));
                            break;
                        }
                    case Op.IndexRangeLvalue: DoIndexRangeLvalue(ins.A); break;
                    case Op.IndexRangeLvalueChecked:
                        {
                            var cur = PopTake();
                            var val = PopTake(); var en = PopTake(); var st = PopTake(); var tgt = PopTake();
                            if (!ReferenceEquals(cur, tgt))
                                throw new LpcRuntimeException("*The value indexed by a range lvalue changed before the assignment.\n");
                            Push(tgt); Push(st); Push(en); Push(val);
                            DoIndexRangeLvalue(ins.A);
                            break;
                        }
                    case Op.PushArray: DoPushArray(ins.A); break;
                    case Op.PushMapping: DoPushMapping(ins.A); break;
                    case Op.ArrayConcat: { var b = PopTake() as LpcArray; var a = PopTake() as LpcArray; Push(new LpcArray(a.Items.Concat(b.Items).ToArray())); break; }
                    case Op.PushFunction:
                        if (frame.Object.PendingProgram != null) throw new LpcRuntimeException("Cannot bind function while replace_program is pending");
                        Push(new LpcFunction(frame.Object.Value, frame.CodeOwner.Strings[ins.A]) { CodeProgram = frame.CodeOwner }); break;
                    case Op.PushBoundFunction: DoPushBoundFunction(ins.A); break;
                    case Op.PushExprFunction: Push(new LpcFunction(frame.Object.Value, frame.CodeOwner.Functions[ins.A].Name) { CodeProgram = frame.CodeOwner }); break;
                    case Op.Call: DoCall(frame, ins); break;
                    case Op.ExpandVarargs: DoExpandVarargs(); break;
                    case Op.CallEfun: DoCallEfun(frame, ins); break;
                    case Op.CallOther: DoCallOther(frame, ins); break;
                    case Op.CallExpr: DoCallExpr(frame, ins); break;
                    case Op.CallExprMember: DoCallExprMember(ins); break;
                    case Op.IndexIncDec:
                        {
                            var idxV = PopTake(); var tgt = PopTake();
                            long ix = tgt is LpcMapping ? 0 : Values.ToLong(idxV);
                            if ((ins.B & 2) != 0)
                            {
                                long len = tgt switch { LpcString st => StringCodepointCount(st), LpcArray ar => ar.Length, LpcBuffer bf => bf.Length, _ => 0 };
                                ix = len - ix;
                            }
                            var oldV = tgt is LpcMapping mp2 ? mp2[idxV] : IndexValue(tgt, ix);
                            var newV = IncDec(oldV, ins.A);
                            if (tgt is LpcMapping mp3) mp3[idxV] = newV; else IndexAssign(tgt, ix, newV);
                            Push((ins.B & 1) != 0 ? newV : oldV);
                            break;
                        }
                    case Op.MemberIncDec:
                        {
                            var nameV = PopTake();
                            var target = PopTake();
                            if (target is LpcClass cls)
                            {
                                int fi = ClassFieldIndex(cls.Name, Values.ToText(nameV));
                                var oldV = cls.Fields[fi];
                                var newV = IncDec(oldV, ins.A);
                                cls.Fields[fi] = newV;
                                Push(ins.B != 0 ? newV : oldV);
                            }
                            else if (target is LpcMapping mp)
                            {
                                var oldV = mp[nameV];
                                var newV = IncDec(oldV, ins.A);
                                mp[nameV] = newV;
                                Push(ins.B != 0 ? newV : oldV);
                            }
                            else throw new LpcRuntimeException("++/-- on illegal type " + Values.TypeName(target));
                            break;
                        }
                    case Op.New: DoNew(frame, ins); break;
                    case Op.Return: return PopOrZero();
                    case Op.Jump: pc = ins.A; break;
                    case Op.JumpIfZero: if (!PopTake().IsTrue) pc = ins.A; break;
                    case Op.JumpIfNonZero: if (PopTake().IsTrue) pc = ins.A; break;
                    case Op.AndJump: if (!Peek().IsTrue) pc = ins.A; else PopDiscard(); break;
                    case Op.OrJump: if (Peek().IsTrue) pc = ins.A; else PopDiscard(); break;
                    case Op.NullishJump: if (!Peek().IsUndefined) pc = ins.A; else PopDiscard(); break;
                    case Op.JumpIfUndefined:
                        {
                            var v = PopTake();
                            if (v.IsUndefined || (v is LpcInt zi && zi.Value == 0))
                            { PopDiscard(); Push(LpcUndefined.Instance); pc = ins.A; }
                            break;
                        }
                    case Op.DefaultArg: Push(frame.Locals[ins.A] is LpcUndefined ? LpcValue.Zero : new LpcInt(1)); break;
                    case Op.Catch: case Op.Acatch: _catchTargets.Push((frame, ins.A, _stack.Count)); break;
                    // catch(expr) yields 0 when expr succeeded; on error the
                    // handler target receives the error string instead.
                    case Op.EndCatch: case Op.EndAcatch: _catchTargets.Pop(); PopDiscard(); Push(LpcValue.Zero); break;
                    case Op.Await:
                    {
                        var awaited = PopTake();
                        if (frame.AsyncPromise != null && frame.AsyncPromise.Cancelled)
                        {
                            frame.AsyncPromise.Cancelled = false;
                            throw new LpcRuntimeException("*async function cancelled");
                        }
                        if (frame.Object != null && frame.Object.Destructed && awaited is LpcPromise)
                            throw new LpcRuntimeException("*await in destructed object\n");
                        if (awaited is LpcPromise promise && frame.AsyncPromise != null)
                        {
                            frame.Pc = pc;
                            frame.SavedStack = _stack.Skip(frame.StackBase).ToList();
                            frame.SavedCatch = _catchTargets.Reverse().Where(c => c.Frame == frame).ToList();
                            frame.AsyncPromise.ParkedFrame = frame;
                            frame.Awaiting = promise;
                            frame.Id = ++_frameIdSeq;
                            ParkedFrames.Add(frame);
                            promise.Handlers.Add(new PromiseHandler { Parked = frame });
                            if (promise.State != 0) ScheduleHandlers(promise);
                            throw new SuspendException();
                        }
                        Push(awaited);
                        break;
                    }
                    case Op.Sscanf: DoSscanf(code, frame, ref pc, ins.A); break;
                    case Op.ForeachNext: if (!DoForeachNext(frame, ins)) pc = ins.A; break;
                    case Op.ForeachWriteback: DoForeachWriteback(frame, ins); break;
                    case Op.ThisObject: Push(frame.Object.Value); break;
                    case Op.ThisPlayer: Push(ThisPlayer?.Value  ?? LpcValue.Zero); break;
                    case Op.PreviousObject: Push(PreviousObject?.Value  ?? LpcValue.Zero); break;
                    case Op.Nop: break;
                    case Op.TimeStart: _timeStack.Push(System.Diagnostics.Stopwatch.GetTimestamp()); break;
                    case Op.TimeEnd:
                        {
                            long t0 = _timeStack.Count > 0 ? _timeStack.Pop() : System.Diagnostics.Stopwatch.GetTimestamp();
                            long us = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000000L / System.Diagnostics.Stopwatch.Frequency;
                            Push(new LpcInt(Math.Max(0, us)));
                            break;
                        }
                    default: throw new LpcRuntimeException("Unimplemented opcode " + ins.Op);
                }
            }
            catch (Exception ex) when (ex is LpcRuntimeException || ex is LpcCompileException)
            {
                var e = ex is LpcRuntimeException re ? re : new LpcRuntimeException(ex.Message);
                if (e.Trace == null) e.Trace = string.Join(" <- ", _frames.Select(f => f.Object.ObjectName + "::" + f.Function.Name + "@pc" + f.Pc));
                NotifyErrorHandler(e);
                _lastFailingOp = ins.Op;
                _lastFailingPc = pc - 1;
                // Only a catch() registered by THIS frame can be resumed here; a
                // catch in an outer frame is handled when the exception unwinds there.
                if (_catchTargets.Count > 0 && ReferenceEquals(_catchTargets.Peek().Frame, frame))
                {
                    var entry = _catchTargets.Pop();
                    while (_stack.Count > entry.StackDepth) PopDiscard();
                    Push(e.ThrownValue ?? new LpcString(e.Message));
                    pc = entry.Target;
                    continue;
                }
                throw;
            }
        }
    }

    // ---- stack helpers ----

    public int StackSize => _stack.Count;
    void Push(LpcValue v) => _stack.Add(v  ?? LpcValue.Zero);
    LpcValue PopTake() { var v = _stack[^1]; _stack.RemoveAt(_stack.Count - 1); return v; }
    void PopDiscard() { if (_stack.Count > 0) _stack.RemoveAt(_stack.Count - 1); }
    LpcValue Peek() => _stack.Count > 0 ? _stack[^1] : LpcValue.Zero;
    LpcValue PopOrZero() => _stack.Count > 0 ? _stack[^1] : LpcValue.Zero;
    public LpcValue Pop() => _stack.Count > 0 ? PopTake() : LpcValue.Zero;
    public void PushValue(LpcValue v) => Push(v);

    LpcValue Negate(LpcValue v) => v switch
    {
        LpcInt i => new LpcInt(-i.Value),
        LpcFloat f => new LpcFloat(-f.Value),
        _ => throw new LpcRuntimeException("Bad argument to unary minus: " + Values.TypeName(v)),
    };

    LpcValue IncDec(LpcValue v, int delta) => v switch
    {
        LpcInt i => new LpcInt(i.Value + delta),
        LpcFloat f => new LpcFloat(f.Value + delta),
        LpcUndefined => new LpcInt(delta),
        _ => throw new LpcRuntimeException(delta > 0 ? "*++ of non-numeric argument\n" : "*-- of non-numeric argument\n"),
    };

    void BinaryAdd() { var b = PopTake(); var a = PopTake(); Push(AddValues(a, b)); }

    public static LpcValue ToBufferValue(LpcValue v) => v switch
    {
        LpcBuffer => v,
        LpcString str => new LpcBuffer(str.Bytes.ToArray()),
        LpcArray arr => new LpcBuffer(arr.Items.Select(e =>
            e is LpcInt n && n.Value >= 0 && n.Value <= 255 ? (byte)n.Value
            : throw new LpcRuntimeException("*Illegal array item in buffer conversion: must be ints 0..255.\n")).ToArray()),
        _ => v,
    };

    public LpcValue AddValues(LpcValue a, LpcValue b)
    {
        if ((a is LpcInt || a is LpcUndefined) && (b is LpcInt || b is LpcUndefined)) return new LpcInt(Values.ToLong(a) + Values.ToLong(b));
        if (Values.IsNumber(a) && Values.IsNumber(b)) return new LpcFloat(Values.ToDouble(a) + Values.ToDouble(b));
        if (a is LpcString s1 && b is LpcString s2)
        {
            int limit = Config.MaxStringLength > 0 ? Config.MaxStringLength : 1000000;
            if (s1.Bytes.Length + s2.Bytes.Length > limit) throw new LpcRuntimeException("*String too long\n");
            return s1.Concat(s2);
        }
        if (a is LpcArray ar1 && b is LpcArray ar2) return new LpcArray(ar1.Items.Concat(ar2.Items).ToArray());
        if (a is LpcMapping m1 && b is LpcMapping m2) return LpcMapping.Union(m1, m2);
        if (a is LpcBuffer bx && b is LpcBuffer by) return new LpcBuffer(bx.Bytes.Concat(by.Bytes).ToArray());
        if (a is LpcBuffer ba && (b is LpcArray || b is LpcString)) return new LpcBuffer(ba.Bytes.Concat(((LpcBuffer)ToBufferValue(b)).Bytes).ToArray());
        if (b is LpcBuffer bb && (a is LpcArray || a is LpcString)) return new LpcBuffer(((LpcBuffer)ToBufferValue(a)).Bytes.Concat(bb.Bytes).ToArray());
        if (a is LpcString sx && b is LpcInt or LpcFloat or LpcObject or LpcUndefined) return sx.Concat(LpcString.FromString(Values.ToText(b)));
        if (b is LpcString sy && a is LpcInt or LpcFloat or LpcObject or LpcUndefined) return LpcString.FromString(Values.ToText(a)).Concat(sy);
        throw new LpcRuntimeException("Bad types for +: " + Values.TypeName(a) + " and " + Values.TypeName(b));
    }

    void BinaryArith(Func<long, long, long> intOp, Func<double, double, double> floatOp)
    {
        var b = PopTake(); var a = PopTake();
        if ((a is LpcInt or LpcUndefined) && (b is LpcInt or LpcUndefined)) { Push(new LpcInt(intOp(Values.ToLong(a), Values.ToLong(b)))); return; }
        if (Values.IsNumber(a) && Values.IsNumber(b)) { Push(new LpcFloat(floatOp(Values.ToDouble(a), Values.ToDouble(b)))); return; }
        throw new LpcRuntimeException("Bad argument types for arithmetic: " + Values.TypeName(a) + ", " + Values.TypeName(b));
    }

    /// <summary>"a - b" for arrays is set difference (FluffOS); otherwise arithmetic.</summary>
    void BinarySub()
    {
        var b = PopTake(); var a = PopTake();
        if (a is LpcArray ar1 && b is LpcArray ar2) { Push(ArraySubtract(ar1, ar2)); return; }
        if ((a is LpcInt or LpcUndefined) && (b is LpcInt or LpcUndefined)) { Push(new LpcInt(Values.ToLong(a) - Values.ToLong(b))); return; }
        if (Values.IsNumber(a) && Values.IsNumber(b)) { Push(new LpcFloat(Values.ToDouble(a) - Values.ToDouble(b))); return; }
        throw new LpcRuntimeException("Bad argument types for arithmetic: " + Values.TypeName(a) + ", " + Values.TypeName(b));
    }

    /// <summary>&amp; | ^ on arrays are set operations; on numbers they are bitwise.</summary>
    void BinaryArraySetOp(Func<LpcValue, LpcValue, LpcValue> arrayOp, Func<long, long, long> bitOp)
    {
        var b = PopTake(); var a = PopTake();
        if (a is LpcArray && b is LpcArray) { Push(arrayOp(a, b)); return; }
        if (a is LpcInt ai && b is LpcInt bi) { Push(new LpcInt(bitOp(ai.Value, bi.Value))); return; }
        if ((a is LpcInt or LpcUndefined) && (b is LpcInt or LpcUndefined)) { Push(new LpcInt(bitOp(Values.ToLong(a), Values.ToLong(b)))); return; }
        throw new LpcRuntimeException("Bad argument types for bit op: " + Values.TypeName(a) + ", " + Values.TypeName(b));
    }

    static bool ArrayContains(LpcArray arr, LpcValue v)
    {
        // Set operations are type-tag sensitive: int 0 != float 0.0.
        foreach (var it in arr.Items) if (Values.StrictEqual(it, v)) return true;
        return false;
    }

    static LpcArray ArraySubtract(LpcArray a, LpcArray b)
    {
        var r = new List<LpcValue>();
        foreach (var it in a.Items) if (!ArrayContains(b, it)) r.Add(it);
        return new LpcArray(r.ToArray());
    }

    static LpcArray ArrayIntersect(LpcArray a, LpcArray b)
    {
        var r = new List<LpcValue>();
        foreach (var it in a.Items) if (ArrayContains(b, it)) r.Add(it);
        return new LpcArray(r.ToArray());
    }

    static LpcArray ArrayUnion(LpcArray a, LpcArray b)
    {
        var r = new List<LpcValue>(a.Items);
        foreach (var it in b.Items) if (!ArrayContains(a, it)) r.Add(it);
        return new LpcArray(r.ToArray());
    }

    static LpcArray ArrayXor(LpcArray a, LpcArray b)
    {
        var r = new List<LpcValue>();
        foreach (var it in a.Items) if (!ArrayContains(b, it)) r.Add(it);
        foreach (var it in b.Items) if (!ArrayContains(a, it)) r.Add(it);
        return new LpcArray(r.ToArray());
    }

    void BinaryDivide()
    {
        var b = PopTake(); var a = PopTake();
        if ((a is LpcInt or LpcUndefined) && (b is LpcInt or LpcUndefined))
        {
            if (Values.ToLong(b) == 0) throw new LpcRuntimeException("Division by zero.");
            Push(new LpcInt(Values.ToLong(a) / Values.ToLong(b)));
            return;
        }
        if (Values.IsNumber(a) && Values.IsNumber(b))
        {
            double d = Values.ToDouble(b);
            if (d == 0) throw new LpcRuntimeException("Division by zero.");
            Push(new LpcFloat(Values.ToDouble(a) / d));
            return;
        }
        throw new LpcRuntimeException("Bad argument types for /: " + Values.TypeName(a) + ", " + Values.TypeName(b));
    }

    void BinaryMod()
    {
        var b = PopTake(); var a = PopTake();
        if ((a is LpcInt || a is LpcUndefined) && (b is LpcInt || b is LpcUndefined))
        {
            long bv = Values.ToLong(b);
            if (bv == 0) throw new LpcRuntimeException("Modulus by zero.");
            Push(new LpcInt(Values.ToLong(a) % bv));
            return;
        }
        if (a is LpcFloat af && b is LpcFloat bf)
        {
            if (bf.Value == 0) throw new LpcRuntimeException("Modulus by zero.");
            Push(new LpcFloat(af.Value % bf.Value));
            return;
        }
        throw new LpcRuntimeException("Bad argument types for %: " + Values.TypeName(a) + ", " + Values.TypeName(b));
    }

    void BinaryBit(Func<long, long, long> op)
    {
        var b = PopTake(); var a = PopTake();
        if (a is LpcInt ai && b is LpcInt bi) { Push(new LpcInt(op(ai.Value, bi.Value))); return; }
        if ((a is LpcInt or LpcUndefined) && (b is LpcInt or LpcUndefined)) { Push(new LpcInt(op(Values.ToLong(a), Values.ToLong(b)))); return; }
        throw new LpcRuntimeException("Bad argument types for bit op: " + Values.TypeName(a) + ", " + Values.TypeName(b));
    }

    // ---- aggregates ----

    void DoPushArray(int count)
    {
        if (count > Config.MaxArraySize) throw new LpcRuntimeException("Illegal array size " + count + " (max " + Config.MaxArraySize + ")");
        var items = new LpcValue[count];
        for (int i = count - 1; i >= 0; i--) items[i] = PopTake();
        Push(new LpcArray(items));
    }

    void DoPushMapping(int count)
    {
        if (count > Config.MaxMappingSize) throw new LpcRuntimeException("Mapping too large");
        var pairs = new (LpcValue, LpcValue)[count];
        for (int i = count - 1; i >= 0; i--)
        {
            var v = PopTake();
            var k = PopTake();
            pairs[i] = (k, v);
        }
        var m = new LpcMapping();
        foreach (var (k, v) in pairs) m[k] = v;
        Push(m);
    }

    void DoIndex()
    {
        var idx = PopTake();
        var target = PopTake();
        if (target is LpcMapping map) { Push(map[idx]); return; }
        if (target is LpcClass cls) { Push(cls.Fields[ClassFieldIndex(cls.Name, Values.ToText(idx))]); return; }
        if (target is LpcInt zi && zi.Value == 0 || target is LpcUndefined)
            throw new LpcRuntimeException("*Value being indexed is zero.\n");
        Push(IndexValue(target, Values.ToLong(idx)));
    }

    void DoIndexReverse()
    {
        var idx = PopTake();
        var target = PopTake();
        // FluffOS: x[<n] == x[sizeof(x) - n]. n == 0 therefore lands one past
        // the end and errors like any other out-of-bounds index.
        long n = Values.ToLong(idx);
        if (target is LpcString str)
        {
            // x[<n]: reverse indices are strict -- unlike forward indexing,
            // <0 (one past the end) and anything beyond is an error.
            int len = StringCodepointCount(str);
            long ri = len - n;
            // Like forward indexing: <0 is the virtual NUL (one past the end),
            // anything further out is an error. (Lvalue stores are stricter.)
            if (ri == len) { Push(LpcValue.Zero); return; }
            if (ri < 0 || ri > len) throw new LpcRuntimeException("*String rindex out of bounds.\n");
            Push(new LpcInt(StringCodepointAt(str, (int)ri)));
            return;
        }
        long resolved = target switch
        {
            LpcArray a => a.Length - n,
            LpcBuffer b => b.Length - n,
            LpcClass c => c.Fields.Length - n,
            _ => -n - 1,
        };
        Push(IndexValue(target, resolved));
    }

    /// <summary>Number of grapheme clusters in a string (FluffOS's strlen unit).</summary>
    internal static int StringCodepointCount(LpcString s) => Graphemes.Split(s.Bytes).Count;

    /// <summary>First code point of the i-th grapheme cluster of a string.</summary>
    internal static int StringCodepointAt(LpcString s, int i)
    {
        var clusters = Graphemes.Split(s.Bytes);
        return i >= 0 && i < clusters.Count ? clusters[i].FirstCodepoint : 0;
    }

    public LpcValue IndexValue(LpcValue target, long index)
    {
        switch (target)
        {
            case LpcArray arr:
                {
                    if (index < 0 || index >= arr.Length) throw new LpcRuntimeException("*Array index out of bounds\n");
                    return arr.Items[(int)index];
                }
            case LpcMapping map:
                return map[new LpcInt(index)];
            case LpcString s:
                {
                    // FluffOS indexes strings by extended grapheme cluster
                    // (approximated here by code point). s[strlen(s)] is the
                    // virtual NUL; anything further is out of bounds.
                    int cpCount = StringCodepointCount(s);
                    if (index == cpCount) return LpcValue.Zero;
                    if (index < 0 || index > cpCount) throw new LpcRuntimeException("*String index out of bounds.\n");
                    var cluster = Graphemes.Split(s.Bytes)[(int)index];
                    var cps = Graphemes.Codepoints(s.Bytes.AsSpan(cluster.ByteOffset, cluster.ByteLength).ToArray());
                    // CRLF is one cluster but indexes as its first code point;
                    // a cluster built from extend/modifier code points cannot
                    // be represented as a single int and errors.
                    if (cluster.ByteLength > 4 && !(cps.Count > 1 && cps[0] == 0x0D && cps[1] == 0x0A))
                        throw new LpcRuntimeException("*Indexed character is multi-codepoint.\n");
                    return new LpcInt(cluster.FirstCodepoint);
                }
            case LpcBuffer buf:
                {
                    if (index < 0 || index >= buf.Length) throw new LpcRuntimeException("Buffer index out of bounds: " + index + " size " + buf.Length);
                    return new LpcInt(buf.Bytes[(int)index]);
                }
            case LpcClass cls:
                {
                    if (index < 0 || index >= cls.Fields.Length) throw new LpcRuntimeException("Class index out of bounds");
                    return cls.Fields[(int)index];
                }
            case LpcInt zi when zi.Value == 0:
            case LpcUndefined _:
                throw new LpcRuntimeException("*Value being indexed is zero.\n");
            default:
                throw new LpcRuntimeException("Index on illegal type: " + Values.TypeName(target));
        }
    }

    void DoIndexRange(int flags)
    {
        var end = PopTake();
        var start = PopTake();
        var target = PopTake();
        Push(RangeValue(target, start, end, (flags & 1) != 0, (flags & 2) != 0));
    }

    /// <summary>
    /// FluffOS range semantics: out-of-range bounds clamp rather than error.
    /// The end bound is inclusive.
    /// </summary>
    public LpcValue RangeValue(LpcValue target, LpcValue startV, LpcValue endV, bool startReverse = false, bool endReverse = false)
    {
        int len = target switch { LpcArray a => a.Length, LpcString s => StringCodepointCount(s), LpcBuffer b => b.Length, _ => -1 };
        if (len < 0) throw new LpcRuntimeException("Cannot index type '" + Values.TypeName(target) + "' using [ .. ] operator.");
        int start = ClampBound(Values.ToLong(startV), len, Config.OldRangeBehavior);
        int end = ClampBound(Values.ToLong(endV), len, Config.OldRangeBehavior);
        if (startReverse) { start = start <= 0 ? len : len - start; if (Config.OldRangeBehavior && start < 0) start += len; }
        if (endReverse) { end = end <= 0 ? len : len - end; if (Config.OldRangeBehavior && end < 0) end += len; }
        if (start < 0) start = 0;
        if (end < 0) end = -1;
        // Clamp the end before measuring so a huge bound (the open range
        // "a[<4..]" sends INT_MAX) cannot overflow the count.
        if (end > len - 1) end = len - 1;
        int count = end - start + 1;
        if (count < 0) count = 0;
        switch (target)
        {
            case LpcArray a:
                {
                    if (start >= a.Length) return LpcArray.Empty;
                    if (count > a.Length - start) count = a.Length - start;
                    var items = new LpcValue[count];
                    Array.Copy(a.Items, start, items, 0, count);
                    return new LpcArray(items);
                }
            case LpcString s:
                {
                    var clusters = Graphemes.Split(s.Bytes);
                    if (start >= clusters.Count || count <= 0) return LpcString.Empty;
                    if (count > clusters.Count - start) count = clusters.Count - start;
                    int byteStart = clusters[start].ByteOffset;
                    var last = clusters[start + count - 1];
                    int byteEnd = last.ByteOffset + last.ByteLength;
                    return new LpcString(s.Bytes.AsSpan(byteStart, byteEnd - byteStart).ToArray());
                }
            case LpcBuffer b:
                {
                    if (start >= b.Length) return new LpcBuffer(0);
                    if (count > b.Length - start) count = b.Length - start;
                    return new LpcBuffer(b.Bytes.AsSpan(start, count).ToArray());
                }
        }
        return LpcValue.Zero;
    }

    static int ClampBound(long bound, int len, bool oldRange = false)
    {
        int cap = oldRange ? 2 * len + 1 : len + 1;
        if (bound < -cap) return -cap;
        if (bound > cap) return cap;
        return (int)bound;
    }

    /// <summary>
    /// Reference to an element whose owner is itself an lvalue: every access
    /// re-reads the owner cell, so reassigning the owner (e.g. truncating a
    /// string) is seen, and bounds are checked against the current container.
    /// </summary>
    LpcRef MakeOwnerIndexRef(LpcRef owner, LpcValue idx, bool reverse)
    {
        // A char ref follows the slot holding the string (reassigning it to
        // a shorter string bounds-errors); an element ref keeps the captured
        // container alive (reassigning the variable orphans, not frees, it).
        var captured = owner.Deref();
        bool liveString = captured is LpcString;
        LpcValue Container() => liveString ? owner.Deref() : captured;
        long ResolvedIndex(LpcValue container) =>
            container is LpcMapping or LpcClass && idx is LpcString ? 0 : ResolveIndex(container, idx, reverse);
        LpcValue Get()
        {
            var container = Container();
            if (container is LpcMapping map) return map[idx];
            if (container is LpcClass cls && idx is LpcString)
                return cls.Fields[ClassFieldIndex(cls.Name, Values.ToText(idx))];
            long li = ResolvedIndex(container);
            if (container is LpcString str && (li < 0 || li >= StringCodepointCount(str)))
                throw new LpcRuntimeException("*Index out of bounds in string index lvalue.\n");
            return IndexValue(container, li);
        }
        void Set(LpcValue v)
        {
            var container = Container();
            if (container is LpcMapping map) { map[idx] = v; return; }
            if (container is LpcClass cls && idx is LpcString)
            { cls.Fields[ClassFieldIndex(cls.Name, Values.ToText(idx))] = v; return; }
            if (idx is not LpcInt and not LpcUndefined)
                throw new LpcRuntimeException("*Illegal type of index\n");
            IndexAssign(container, ResolvedIndex(container), v);
        }
        // Validate against the current container at creation, like MakeIndexRef.
        var c0 = captured;
        if (c0 is not LpcMapping && !(c0 is LpcClass && idx is LpcString))
        {
            long li = ResolvedIndex(c0);
            bool ok = c0 switch
            {
                LpcArray arr => li >= 0 && li < arr.Length,
                LpcString str => li >= 0 && li < StringCodepointCount(str),
                LpcBuffer buf => li >= 0 && li < buf.Length,
                LpcClass cls => li >= 0 && li < cls.Fields.Length,
                _ => true,
            };
            if (!ok)
                throw new LpcRuntimeException(c0 is LpcString
                    ? "*Index out of bounds in string index lvalue.\n"
                    : "*Index out of bounds in lvalue.\n");
        }
        return new LpcRef(Get, Set);
    }

    /// <summary>
    /// refs(): count persistent slots (frame locals, object globals, and
    /// container elements reachable from them) that reference the target.
    /// The VM stack and efun arguments are not counted.
    /// </summary>
    public int CountRefs(LpcValue target)
    {
        int count = 0;
        var visited = new HashSet<object>();
        void Walk(LpcValue v)
        {
            if (v == null) return;
            if (ReferenceEquals(v, target)) count++;
            switch (v)
            {
                case LpcArray arr:
                    if (!visited.Add(arr)) return;
                    foreach (var e in arr.Items) Walk(e);
                    break;
                case LpcMapping map:
                    if (!visited.Add(map)) return;
                    foreach (var e in map.Entries()) { Walk(e.Key); Walk(e.Value); }
                    break;
                case LpcClass cls:
                    if (!visited.Add(cls)) return;
                    foreach (var f in cls.Fields) Walk(f);
                    break;
                case LpcFunction fn:
                    if (!visited.Add(fn)) return;
                    foreach (var b in fn.BoundArgs) Walk(b);
                    break;
                case LpcRef r:
                    if (!visited.Add(r)) return;
                    try { Walk(r.Deref()); } catch { }
                    break;
            }
        }
        foreach (var frame in _frames)
            if (frame.Locals != null)
                foreach (var local in frame.Locals) Walk(local);
        foreach (var obj in Objects.AllObjects)
            if (!obj.Destructed)
                foreach (var v in obj.Variables) Walk(v);
        return Math.Max(count, 1);
    }

    bool _inErrorHandler;
    public int SuppressMissHooks;

    /// <summary>
    /// Notify master::error_handler(map, flag) for a runtime error, once per
    /// exception, before it unwinds past the innermost frame. flag is 1 when
    /// a catch() will handle it, 0 when uncaught.
    /// </summary>
    public void NotifyErrorHandler(LpcRuntimeException e)
    {
        if (e.HandlerNotified || _inErrorHandler) return;
        e.HandlerNotified = true;
        if (!Config.MudlibErrorHandler) return;
        var master = Objects.MasterObject;
        if (master == null || master.Destructed || Objects.FindFunction(master, "error_handler") == null) return;
        int flag = _catchTargets.Count > 0 ? 1 : 0;
        var map = new LpcMapping();
        map[new LpcString("error")] = new LpcString(e.Message);
        var top = _frames.Count > 0 ? _frames[^1] : null;
        map[new LpcString("object")] = top?.Object?.Value ?? LpcValue.Zero;
        map[new LpcString("program")] = new LpcString(top?.CodeOwner?.FileName ?? "");
        map[new LpcString("file")] = new LpcString(top?.CodeOwner?.FileName ?? "");
        map[new LpcString("line")] = new LpcInt(top != null ? FrameLine(top) : 0);
        var trace = new List<LpcValue>();
        for (int fi = _frames.Count - 1; fi >= 0; fi--)
        {
            var f = _frames[fi];
            var row = new LpcMapping();
            row[new LpcString("line")] = new LpcInt(FrameLine(f));
            row[new LpcString("file")] = new LpcString(f.CodeOwner?.FileName ?? "");
            row[new LpcString("object")] = f.Object?.Value ?? LpcValue.Zero;
            row[new LpcString("program")] = new LpcString(f.CodeOwner?.FileName ?? "");
            row[new LpcString("function")] = new LpcString(f.Function?.Name ?? "");
            trace.Add(row);
        }
        map[new LpcString("trace")] = new LpcArray(trace.ToArray());
        _inErrorHandler = true;
        try { CallFunction(master, "error_handler", map, new LpcInt(flag)); }
        catch { /* the handler's own errors never replace the original */ }
        finally { _inErrorHandler = false; }
    }

    static int FrameLine(Frame f)
    {
        var code = f.Function?.Code;
        if (code == null || code.Count == 0) return 0;
        int pc = Math.Clamp(f.Pc - 1, 0, code.Count - 1);
        return code[pc].Line;
    }

    /// <summary>Build a reference to a container element for ref arguments.</summary>
    LpcRef MakeIndexRef(LpcValue container, LpcValue idx)
    {
        switch (container)
        {
            case LpcArray arr:
                {
                    long li = Values.ToLong(idx);
                    if (li < 0 || li >= arr.Length) throw new LpcRuntimeException("Array index out of bounds in ref: " + li);
                    int i = (int)li;
                    return new LpcRef(() => arr.Items[i], v => arr.Items[i] = v);
                }
            case LpcMapping map:
                return new LpcRef(() => map[idx], v => map[idx] = v);
            case LpcBuffer buf:
                {
                    long li = Values.ToLong(idx);
                    if (li < 0 || li >= buf.Length) throw new LpcRuntimeException("Buffer index out of bounds in ref: " + li);
                    int i = (int)li;
                    return new LpcRef(() => new LpcInt(buf.Bytes[i]), v =>
                    {
                        long nv = Values.ToLong(v);
                        if (nv < 0 || nv > 255) throw new LpcRuntimeException("*Buffer byte value out of range: must be 0..255.\n");
                        buf.Bytes[i] = (byte)nv;
                    });
                }
            case LpcClass cls:
                {
                    if (idx is LpcString)
                    {
                        int fi = ClassFieldIndex(cls.Name, Values.ToText(idx));
                        return new LpcRef(() => cls.Fields[fi], v => cls.Fields[fi] = v);
                    }
                    long li = Values.ToLong(idx);
                    if (li < 0 || li >= cls.Fields.Length) throw new LpcRuntimeException("Class index out of bounds in ref");
                    int i = (int)li;
                    return new LpcRef(() => cls.Fields[i], v => cls.Fields[i] = v);
                }
            case LpcString str:
                {
                    long li = Values.ToLong(idx);
                    if (li < 0 || li >= StringCodepointCount(str)) throw new LpcRuntimeException("*Index out of bounds in string index lvalue.\n");
                    int i = (int)li;
                    return new LpcRef(() => IndexValue(str, i), v => IndexAssign(str, i, v));
                }
            default:
                throw new LpcRuntimeException("Cannot take a reference to an element of type " + Values.TypeName(container));
        }
    }

    /// <summary>x[&lt;n] resolves to sizeof(x) - n for the sized types.</summary>
    long ResolveIndex(LpcValue target, LpcValue idx, bool reverse)
    {
        long n = Values.ToLong(idx);
        if (!reverse) return n;
        return target switch
        {
            LpcArray a => a.Length - n,
            LpcString s => StringCodepointCount(s) - n,
            LpcBuffer b => b.Length - n,
            LpcClass c => c.Fields.Length - n,
            _ => n,
        };
    }

    void DoIndexLvalue()
    {
        var value = PopTake();
        var idx = PopTake();
        var target = PopTake();
        if (target is LpcMapping map) { map[idx] = value; Push(value); return; }
        if (idx is not LpcInt and not LpcUndefined) throw new LpcRuntimeException("*Illegal type of index\n");
        Push(IndexAssign(target, Values.ToLong(idx), value));
    }

    LpcValue IndexAssign(LpcValue target, long index, LpcValue value)
    {
        switch (target)
        {
            case LpcArray arr:
                {
                    if (index < 0 || index >= arr.Length) throw new LpcRuntimeException("*Array index out of bounds\n");
                    arr.Items[(int)index] = value;
                    return value;
                }
            case LpcMapping map:
                map[new LpcInt(index)] = value;
                return value;
            case LpcString s:
                {
                    if (index < 0 || index >= StringCodepointCount(s)) throw new LpcRuntimeException("*Index out of bounds in string index lvalue.\n");
                    int i = (int)index;
                    // Validate the FULL codepoint before truncating to a byte:
                    // s[i] = 0x100000041 must be rejected, not silently stored as 'A'.
                    long cp = Values.ToLong(value);
                    if (cp < 0 || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF))
                        throw new LpcRuntimeException("Invalid codepoint for string index: " + cp);
                    var clusters = Graphemes.Split(s.Bytes);
                    var cl = clusters[i];
                    if (cl.ByteLength > 4)
                        throw new LpcRuntimeException("*Indexed character is multi-codepoint.\n");
                    var enc = System.Text.Encoding.UTF8.GetBytes(char.ConvertFromUtf32((int)cp));
                    var nb = new List<byte>();
                    nb.AddRange(s.Bytes.AsSpan(0, cl.ByteOffset).ToArray());
                    nb.AddRange(enc);
                    nb.AddRange(s.Bytes.AsSpan(cl.ByteOffset + cl.ByteLength).ToArray());
                    s.Bytes = nb.ToArray();
                    return value;
                }
            case LpcBuffer buf:
                {
                    if (index < 0 || index >= buf.Length) throw new LpcRuntimeException("*Buffer index out of bounds.\n");
                    int i = (int)index;
                    long bv = Values.ConvertToInt(value);
                    if (bv < 0 || bv > 255) throw new LpcRuntimeException("*Buffer byte value out of range: must be 0..255.\n");
                    buf.Bytes[i] = (byte)bv;
                    return value;
                }
            case LpcClass cls:
                {
                    if (index < 0 || index >= cls.Fields.Length) throw new LpcRuntimeException("Class index out of bounds in lvalue");
                    cls.Fields[(int)index] = value;
                    return value;
                }
            case LpcInt zi when zi.Value == 0:
            case LpcUndefined _:
                throw new LpcRuntimeException("*Value being indexed is zero.\n");
            default:
                throw new LpcRuntimeException("*Cannot index value of type '" + Values.TypeName(target) + "'.\n");
        }
    }

    void DoIndexRangeLvalue(int flags = 0)
    {
        var value = PopTake();
        var end = PopTake();
        var start = PopTake();
        var target = PopTake();
        int len = target switch { LpcArray a => a.Length, LpcString s => Graphemes.Split(s.Bytes).Count, LpcBuffer b => b.Length, _ => -1 };
        if (len < 0) throw new LpcRuntimeException("Range assignment on illegal type: " + Values.TypeName(target));
        long ls = Values.ToLong(start), le = Values.ToLong(end);
        if ((flags & 1) != 0) ls = len - ls;
        if ((flags & 2) != 0) le = len - le;
        // Range lvalues are strict: both bounds must land inside the container
        // (an empty range s == e+1 is allowed for insertion).
        if (ls < 0 || ls > len - 1 || le < ls - 1 || le > len - 1)
            throw new LpcRuntimeException("*Range lvalue out of bounds.\n");
        int s0 = (int)ls;
        int e0 = (int)le;
        int count = e0 - s0 + 1;
        switch (target)
        {
            case LpcArray arr:
                {
                    var rhs = value as LpcArray ?? throw new LpcRuntimeException("*Illegal rhs to array range lvalue\n");
                    var items = new List<LpcValue>();
                    for (int i = 0; i < s0 && i < arr.Length; i++) items.Add(arr.Items[i]);
                    items.AddRange(rhs.Items);
                    for (int i = s0 + count; i < arr.Length; i++) items.Add(arr.Items[i]);
                    arr.Items = items.ToArray();
                    Push(value);
                    break;
                }
            case LpcString str:
                {
                    var rhs = value as LpcString ?? throw new LpcRuntimeException("*Illegal rhs to string range lvalue\n");
                    var clusters = Graphemes.Split(str.Bytes);
                    int byteStart = s0 < clusters.Count ? clusters[s0].ByteOffset : str.Length;
                    int byteTail = e0 + 1 < clusters.Count ? clusters[e0 + 1].ByteOffset : str.Length;
                    var bytes = new List<byte>();
                    bytes.AddRange(str.Bytes.AsSpan(0, byteStart).ToArray());
                    bytes.AddRange(rhs.Bytes);
                    if (byteTail < str.Length) bytes.AddRange(str.Bytes.AsSpan(byteTail).ToArray());
                    str.Bytes = bytes.ToArray();
                    Push(value);
                    break;
                }
            case LpcBuffer buf:
                {
                    // The rvalue is the rhs promoted to a buffer.
                    var rhs = value as LpcBuffer
                        ?? (value is LpcString || value is LpcArray ? (LpcBuffer)ToBufferValue(value)
                        : throw new LpcRuntimeException("*Illegal rhs to buffer range lvalue\n"));
                    var bytes = new List<byte>();
                    bytes.AddRange(buf.Bytes.AsSpan(0, Math.Min(s0, buf.Length)).ToArray());
                    bytes.AddRange(rhs.Bytes);
                    int tail = s0 + count;
                    if (tail < buf.Length) bytes.AddRange(buf.Bytes.AsSpan(tail).ToArray());
                    buf.Bytes = bytes.ToArray();
                    Push(rhs);
                    break;
                }
        }
    }

    // ---- calls ----

    void DoPushBoundFunction(int count)
    {
        var args = new LpcValue[count];
        for (int i = count - 1; i >= 0; i--) args[i] = PopTake();
        var fn = PopTake() as LpcFunction ?? throw new LpcRuntimeException("Bad bound function");
        Push(new LpcFunction(fn.Owner, fn.Name, fn.Target, args) { CodeProgram = fn.CodeProgram });
    }

    LpcValue[] PopArgs(int count)
    {
        // Missing trailing arguments read as 0 (LPC default-argument behaviour).
        var args = new LpcValue[count];
        for (int i = count - 1; i >= 0; i--) args[i] = _stack.Count > 0 ? PopTake() : LpcValue.Zero;
        return args;
    }

    void DoCall(Frame frame, Instruction ins)
    {
        var target = frame.Object;
        int index = ins.A;
        if (index == -2)
        {
            string cname = target.Program.Strings[ins.B];
            index = target.Program.FunctionIndex(cname);
            if (index < 0)
            {
                // Deferred call that is not a program function: resolve at runtime
                // against the simul_efun object (FluffOS behaviour).
                var simul = Simul.Resolve(cname);
                if (simul != null)
                {
                    var sfn = Objects.FindFunction(simul, cname);
                    if (sfn != null)
                    {
                        int stotal = ins.D + _extraArgs;
                        _extraArgs = 0;
                        var sargs = BuildCallArgs(sfn, stotal);
                        Push(Execute(simul, sfn, sargs));
                        return;
                    }
                }
                var efun = Efuns.Get(cname);
                if (efun != null)
                {
                    throw new LpcRuntimeException("Undefined function " + cname + " (efun call needs compile-time resolution)");
                }
                throw new LpcRuntimeException("Call of undefined function " + cname);
            }
        }
        else if (index == -3)
        {
            // base::f() / ::f() -- look up the aliased inherited
            // implementation, searching every direct inherit in order.
            string name = target.Program.Strings[ins.B];
            index = -1;
            var inherits = target.Program.Inherits;
            if (ins.C >= 0 && ins.C < inherits.Length)
                index = target.Program.FunctionIndex(name + "@" + inherits[ins.C]);
            if (index < 0)
                foreach (var inh in inherits)
                {
                    index = target.Program.FunctionIndex(name + "@" + inh);
                    if (index >= 0) break;
                }
            if (index < 0)
            {
                // Nested inherit aliases carry the defining program path.
                for (int fi = 0; fi < target.Program.Functions.Length; fi++)
                    if (target.Program.Functions[fi].Name.StartsWith(name + "@")) { index = fi; break; }
            }
            if (index < 0) index = target.Program.FunctionIndex(name);
        }
        if (index < 0) throw new LpcRuntimeException("Call of undefined function" + (ins.B > 0 ? " " + target.Program.Strings[ins.B] : ""));
        var fn = target.Program.Functions[index];
        int total = ins.D + _extraArgs;
        _extraArgs = 0;
        var args = BuildCallArgs(fn, total);
        NextOrigin = "local";
        Push(Execute(target, fn, args));
    }

    /// <summary>Pop the pushed arguments for a call and shape them for the callee.</summary>
    LpcValue[] BuildCallArgs(FunctionDef fn, int total)
    {
        var raw = PopArgs(total);
        if (fn.HasRestParam)
        {
            int fixedCount = Math.Max(0, fn.ArgCount - 1);
            var packed = new LpcValue[fn.ArgCount];
            for (int i = 0; i < fixedCount; i++) packed[i] = i < raw.Length ? raw[i] : LpcUndefined.Instance;
            packed[fixedCount] = new LpcArray(raw.Skip(fixedCount).ToArray());
            return packed;
        }
        if (raw.Length < fn.ArgCount)
        {
            var padded = new LpcValue[fn.ArgCount];
            Array.Copy(raw, padded, raw.Length);
            for (int i = raw.Length; i < padded.Length; i++) padded[i] = LpcUndefined.Instance;
            return padded;
        }
        if (!fn.IsVarargs && raw.Length > fn.ArgCount)
            return raw.Take(fn.ArgCount).ToArray();
        return raw;
    }

    /// <summary>f(arr...): replace the top array with its elements and record the count delta.</summary>
    void DoExpandVarargs()
    {
        var v = PopTake();
        if (v is not LpcArray arr)
            throw new LpcRuntimeException("Item being expanded with ... is not an array");
        foreach (var item in arr.Items) Push(item);
        _extraArgs += arr.Length - 1;
    }

    void DoCallEfun(Frame frame, Instruction ins)
    {
        string name = frame.CodeOwner.Strings[ins.A];
        int total = ins.B + _extraArgs;
        _extraArgs = 0;
        var args = PopArgs(total);
        Push(InvokeEfun(name, args));
    }

    /// <summary>Invoke an efun or simulated efun by name.</summary>
    public LpcValue InvokeEfun(string name, LpcValue[] args)
    {
        var efun = Efuns.Get(name);
        if (efun != null)
        {
            if (Hooks.HasEfunHooks)
            {
                var hooks = Hooks.MatchingEfun(name, CurrentObject, args.Length > 0 ? Objects.ObjectFromValue(args[0]) : null);
                if (hooks.Count > 0)
                {
                    foreach (var h in hooks.Where(h => h.Flags == 0 && Hooks.IsAttached(h.Id)))
                        Hooks.InvokeHook(this, h, CurrentObject, CurrentObject, HookRegistry.EfunDispatchName(name), args);
                    foreach (var h in hooks.Where(h => (h.Flags & 0x01) != 0 && Hooks.IsAttached(h.Id)))
                    {
                        var r = Hooks.InvokeHook(this, h, CurrentObject, CurrentObject, HookRegistry.EfunDispatchName(name), args);
                        if (r is LpcArray arr && arr.Length > 0) return arr.Items[0];
                        if (r.IsTrue) return LpcValue.Zero; // DECIDE refuse -> 0
                    }
                    var result = efun(this, args);
                    foreach (var h in hooks.Where(h => (h.Flags & 0x02) != 0 && Hooks.IsAttached(h.Id)))
                        Hooks.InvokeHook(this, h, CurrentObject, CurrentObject, HookRegistry.EfunDispatchName(name), args, result, true);
                    return result;
                }
            }
            return efun(this, args);
        }
        var simulFn = Simul.Resolve(name);
        if (simulFn != null) return CallFunction(simulFn, name, args);
        throw new LpcRuntimeException("Undefined efun " + name + "()");
    }

    void DoCallOther(Frame frame, Instruction ins)
    {
        string name = frame.CodeOwner.Strings[ins.A];
        int total = ins.B + _extraArgs;
        _extraArgs = 0;
        var args = PopArgs(total);
        var targetValue = PopTake();
        if (CurrentObject != null && CurrentObject.Destructed) { Push(LpcUndefined.Instance); return; }
        if (targetValue is LpcArray targets)
        {
            var results = targets.Items.Select(t =>
            {
                var o = Objects.ObjectFromValue(t);
                if (o == null && t is LpcString ts) o = Objects.LoadObject(ts.ToString(), CurrentObject);
                return o == null ? LpcUndefined.Instance : CallOther(o, name, args);
            }).ToArray();
            Push(new LpcArray(results));
            return;
        }
        var targetObj = Objects.ObjectFromValue(targetValue);
        if (targetObj == null)
        {
            if (targetValue is LpcString s)
            {
                if (Efuns.Get(s.ToString()) != null) { Push(InvokeEfun(s.ToString(), args)); return; }
                // A string target names an object to load (MudOS behaviour).
                targetObj = Objects.LoadObject(s.ToString(), CurrentObject);
            }
            else throw new LpcRuntimeException("call_other on non-object: " + Values.TypeName(targetValue) + " " + Values.ToText(targetValue) + " -> " + name);
        }
        Push(CallOther(targetObj, name, args));
    }

    public LpcValue CallOther(LpcObjectInstance target, string name, LpcValue[] args)
    {
        // Shadow: call_other to a shadowed object redirects to its shadow,
        // unless the caller is the shadow itself.
        var shadow = target.Shadowing;
        if (shadow != null && !shadow.Destructed && CurrentObject != shadow)
        {
            var sfn = Objects.FindFunction(shadow, name);
            if (sfn != null) return Execute(shadow, sfn, args);
        }
        var fn = Objects.FindFunction(target, name);
        if (fn != null && (fn.IsPrivate || fn.IsProtected) && CurrentObject != null && CurrentObject != target)
        {
            var (h2, v2) = Hooks.FireMiss(this, CurrentObject, target, name, args,
                fn.IsPrivate ? "private" : "protected");
            if (h2) return v2;
            return LpcUndefined.Instance;
        }
        if (fn != null) return Execute(target, fn, args);
        int varIndex = Array.FindIndex(target.Program.Variables, v => v.Name == name);
        if (varIndex >= 0) return target.GetVar(varIndex);
        var efun = Efuns.Get(name);
        if (efun != null) return efun(this, args);
        var (handled, value) = Hooks.FireMiss(this, CurrentObject, target, name, args, "undefined");
        if (handled) return value;
        // This FluffOS fork: call_other miss returns undefined, not an error.
        return LpcUndefined.Instance;
    }

    void DoCallExpr(Frame frame, Instruction ins)
    {
        // Stack: callable, args...  A<0: default-arg literal, caller context.
        int total = Math.Max(0, ins.A) + _extraArgs;
        _extraArgs = 0;
        var args = PopArgs(total);
        var callable = PopTake();
        if (callable is LpcFunction fn)
        {
            if (ins.A < 0 && frame.CallerObject != null)
            {
                var def = frame.CodeOwner.FindFunction(fn.Name);
                if (def != null) { Push(ExecuteWithCodeOwner(frame.CallerObject, def, frame.CodeOwner, args)); return; }
            }
            Push(CallFunctionValue(fn, args)); return;
        }
        var targetObj = Objects.ObjectFromValue(callable);
        if (targetObj != null) { Push(CallOther(targetObj, "create", args)); return; }
        if (callable is LpcString s) { Push(InvokeEfun(s.ToString(), args)); return; }
        throw new LpcRuntimeException("Bad callable in call expression: " + Values.TypeName(callable));
    }

    void DoCallExprMember(Instruction ins)
    {
        // Stack: target, args..., member name
        var nameV = PopTake();
        int total = ins.A + _extraArgs;
        _extraArgs = 0;
        var args = PopArgs(total);
        var target = PopTake();
        if (target is LpcFunction f) { Push(CallFunctionValue(new LpcFunction(f.Owner, Values.ToText(nameV), f.Target, args), Array.Empty<LpcValue>())); return; }
        var targetObj = Objects.ObjectFromValue(target);
        if (targetObj != null) { Push(CallOther(targetObj, Values.ToText(nameV), args)); return; }
        if (target is LpcMapping m) { Push(m[nameV]); return; }
        throw new LpcRuntimeException("Bad member call target: " + Values.TypeName(target));
    }

    void DoNew(Frame frame, Instruction ins)
    {
        int total = ins.A + _extraArgs;
        _extraArgs = 0;
        var args = PopArgs(total);
        if (args.Length == 0) throw new LpcRuntimeException("new() needs at least one argument");
        if (Hooks.HasEfunHooks)
        {
            var hooks = Hooks.MatchingEfun("new", frame.Object);
            foreach (var h in hooks.Where(h => h.Flags == 0 && Hooks.IsAttached(h.Id)))
                Hooks.InvokeHook(this, h, frame.Object, frame.Object, "_new", args);
            foreach (var h in hooks.Where(h => (h.Flags & 0x01) != 0 && Hooks.IsAttached(h.Id)))
            {
                var r = Hooks.InvokeHook(this, h, frame.Object, frame.Object, "_new", args);
                if (r is LpcArray arr && arr.Length > 0) { Push(arr.Items[0]); return; }
                if (r.IsTrue) { Push(LpcValue.Zero); return; }
            }
        }
        string file = Values.ToText(args[0]);
        var obj = Objects.CloneObject(file, frame.Object, args.Skip(1).ToArray());
        Push(obj.Value);
    }

    // ---- foreach ----

    readonly Dictionary<(Frame, int), List<KeyValuePair<LpcValue, LpcValue>>> _foreachSnapshots = new();
    bool DoForeachNext(Frame frame, Instruction ins)
    {
        // A=end target, B=counter local, C=index local (-1 none), D=value local, E=iterator local.
        var container = frame.Locals[ins.E];
        int counter = (int)Values.ToLong(frame.Locals[ins.B]);
        if (counter == 0 && ins.F == 1 && container is LpcString origStr)
        {
            container = new LpcString((byte[])origStr.Bytes.Clone());
            frame.Locals[ins.E] = container;
        }
        LpcValue value;
        bool more;
        if (ins.C >= 0 && container is not LpcMapping && counter == 0)
            throw new LpcRuntimeException("*Bad argument 2 to foreach: mapping expected");
        switch (container)
        {
            case LpcArray arr:
                more = counter < arr.Length;
                value = more ? arr.Items[counter] : LpcValue.Zero;
                break;
            case LpcMapping map:
                {
                    if (counter == 0) _foreachSnapshots[(frame, ins.E)] = map.Entries();
                    var entries = _foreachSnapshots.TryGetValue((frame, ins.E), out var snap) ? snap : map.Entries();
                    more = counter < entries.Count;
                    value = more ? entries[counter].Value : LpcValue.Zero;
                    if (more && ins.C >= 0) frame.Locals[ins.C] = entries[counter].Key;
                    break;
                }
            case LpcString str:
                {
                    var clusters = Graphemes.Split(str.Bytes);
                    more = counter < clusters.Count;
                    value = more ? new LpcInt(clusters[counter].ByteLength > 4 ? -1 : clusters[counter].FirstCodepoint) : LpcValue.Zero;
                    break;
                }
            case LpcBuffer buf:
                more = counter < buf.Length;
                value = more ? new LpcInt(buf.Bytes[counter]) : LpcValue.Zero;
                break;
            case LpcInt n when n.Value == 0:
                more = false; value = LpcValue.Zero; break;
            default:
                throw new LpcRuntimeException("foreach on illegal type: " + Values.TypeName(container));
        }
        frame.Locals[ins.B] = new LpcInt(counter + 1);
        if (!more) return false;
        if (ins.F == 1)
        {
            int idx = counter;
            frame.Locals[ins.D] = container switch
            {
                LpcArray arr => new LpcRef(() => arr.Items[idx], v => arr.Items[idx] = v),
                LpcBuffer buf => new LpcRef(() => new LpcInt(buf.Bytes[idx]), v => {
                    long nv = Values.ToLong(v);
                    if (nv < 0 || nv > 255) throw new LpcRuntimeException("*Buffer byte value out of range: must be 0..255.\n");
                    buf.Bytes[idx] = (byte)nv;
                }),
                LpcString str => MakeStringRef(str, idx),
                LpcMapping map when ins.C >= 0 => new LpcRef(() => map[frame.Locals[ins.C]], v => { if (map.Contains(frame.Locals[ins.C])) map[frame.Locals[ins.C]] = v; }),
                _ => value,
            };
        }
        else frame.Locals[ins.D] = value;
        return true;
    }

    LpcRef MakeStringRef(LpcString str, int idx)
    {
        var clusters = Graphemes.Split(str.Bytes);
        if (clusters[idx].ByteLength > 4) throw new LpcRuntimeException("*Indexed character is multi-codepoint.\n");
        return new LpcRef(
            () => new LpcInt(Graphemes.Split(str.Bytes)[idx].FirstCodepoint),
            v => {
                long cp = Values.ToLong(v);
                if (cp == 0) throw new LpcRuntimeException("*Strings cannot contain 0 byte.\n");
                if (cp < 0 || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF))
                    throw new LpcRuntimeException("*Strings cannot contain invalid utf8 codepoint.\n");
                IndexAssign(str, idx, v);
            });
    }

    void DoForeachWriteback(Frame frame, Instruction ins)
    {
        if (frame.Locals[ins.D] is LpcRef) return;
        var container = frame.Locals[ins.E];
        int counter = (int)Values.ToLong(frame.Locals[ins.B]) - 1;
        if (counter < 0) return;
        switch (container)
        {
            case LpcArray arr when counter < arr.Length:
                arr.Items[counter] = frame.Locals[ins.D]; break;
            case LpcMapping map when ins.C >= 0:
                map[frame.Locals[ins.C]] = frame.Locals[ins.D]; break;
            case LpcBuffer buf when counter < buf.Length:
                {
                    long nv = Values.ToLong(frame.Locals[ins.D]);
                    if (nv < 0 || nv > 255) throw new LpcRuntimeException("*Buffer byte value out of range: must be 0..255.\n");
                    buf.Bytes[counter] = (byte)nv;
                    break;
                }
        }
    }

    // ---- sscanf ----

    void DoSscanf(List<Instruction> code, Frame frame, ref int pc, int targetCount)
    {
        if (targetCount < 0)
        {
            int count = -targetCount - 1;
            var refs = new LpcRef[count];
            for (int i = count - 1; i >= 0; i--) refs[i] = PopTake() as LpcRef ?? throw new LpcRuntimeException("sscanf target must be an lvalue");
            var pat = PopTake();
            var src = PopTake();
            int m = Driver.Efuns.StringEfuns.Sscanf(src, pat, Enumerable.Repeat(1, count).ToList(), this, frame, refs.ToList());
            Push(new LpcInt(m));
            return;
        }
        var slots = new List<int>();
        for (int i = 0; i < targetCount; i++) { slots.Add(code[pc].A); pc++; }
        var pattern = PopTake();
        var source = PopTake();
        int matched = Driver.Efuns.StringEfuns.Sscanf(source, pattern, slots, this, frame);
        Push(new LpcInt(matched));
    }
}
