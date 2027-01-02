using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver;

/// <summary>One scheduled call_out: object, function, due time, optional repeat interval.</summary>
public sealed class CallOut
{
    public LpcObjectInstance Object;
    public string Function = "";
    public LpcValue[] Args = Array.Empty<LpcValue>();
    public long DueMillis;
    public long IntervalMillis;
    public int Handle;
    public bool Removed;
    public LpcPromise Promise;
    public LpcFunction FnValue;
}

/// <summary>
/// The driver event loop: call_out queue, heart_beat, timer applies and
/// network/user events. Single threaded, like MudOS.
/// </summary>
public sealed partial class EventLoop
{
    public readonly Config Config;
    public Interpreter Interp;
    public ObjectManager Objects;
    readonly List<CallOut> _callOuts = new();
    readonly List<Action> _immediate = new();
    int _nextHandle = 1;
    public bool Running = true;
    public bool ShutdownRequested;
    public int ShutdownCode;
    public readonly Action<string> Log;
    long _lastHeartBeat;
    public long StartMillis = Environment.TickCount64;

    public EventLoop(Config config, Action<string> log)
    {
        Config = config;
        Log = log;
    }

    public static long NowMillis => Environment.TickCount64;

    public int AddCallOut(LpcObjectInstance obj, string function, long delayMillis, LpcValue[] args, long interval = 0)
    {
        if (delayMillis < 0) delayMillis = 0;
        var co = new CallOut
        {
            Object = obj, Function = function, Args = args ?? Array.Empty<LpcValue>(),
            DueMillis = NowMillis + delayMillis, IntervalMillis = interval, Handle = _nextHandle++,
        };
        _callOuts.Add(co);
        return co.Handle;
    }

    public long RemoveCallOut(int handle = 0, LpcObjectInstance obj = null, string function = null)
    {
        CallOut best = null;
        foreach (var co in _callOuts)
        {
            if (handle != 0 && co.Handle != handle) continue;
            if (obj != null && !ReferenceEquals(co.Object, obj)) continue;
            if (function != null && (co.Function != function || co.Promise != null)) continue;
            if (best == null || co.DueMillis < best.DueMillis) best = co;
        }
        if (best == null) return -1;
        _callOuts.Remove(best);
        if (best.Promise != null) Interp?.PostMicrotask(() => Interp.SettlePromise(best.Promise, 2, new LpcString("*call_out removed\n")));
        return Math.Max(0, best.DueMillis - NowMillis);
    }

    public void RemoveAllCallOuts(LpcObjectInstance obj)
    {
        foreach (var co in _callOuts.Where(co => ReferenceEquals(co.Object, obj) && co.Promise != null).ToArray())
        {
            var p = co.Promise;
            Interp?.PostMicrotask(() => Interp.SettlePromise(p, 2, new LpcString("*call_out removed\n")));
        }
        _callOuts.RemoveAll(co => ReferenceEquals(co.Object, obj));
    }

    public List<CallOut> PendingCallOuts() => new(_callOuts.Where(c => !c.Removed));

    public long FindCallOut(int handle = 0, LpcObjectInstance obj = null, string function = null)
    {
        long best = -1;
        foreach (var co in _callOuts)
        {
            if (handle != 0 && co.Handle != handle) continue;
            if (obj != null && !ReferenceEquals(co.Object, obj)) continue;
            if (function != null && (co.Function != function || co.Promise != null)) continue;
            long remaining = Math.Max(0, co.DueMillis - NowMillis);
            if (best < 0 || remaining < best) best = remaining;
        }
        return best;
    }

    public void Post(Action action) => _immediate.Add(action);

    /// <summary>Run one iteration: immediate events, due call_outs, heart_beat, resets.</summary>
    public int RunOnce()
    {
        int pollEvents = 0;
        // Profiler 量測點（LoopProfiler）：每階段兩次 timestamp，
        // 可由 LPC mmorpg_profile_set_enabled(0) 關閉。
        long tickStart = LoopProfiler.Start();
        long tickWallStart = NowMillis;
        long pollStart = LoopProfiler.Start();
        HealthMonitor.SetPhase("poll");
        if (Interp != null)
        {
            Interp.CheckAdoptedPending();
            Interp.SettlePendingYields();
            Efuns.SocketEfuns.Poll(Interp);
            pollEvents = Efuns.TransportEfuns.Poll(Interp);
            // MMORPG ticks + worker-job completions are event-loop
            // citizens (ManaServ-style: one loop, timers and I/O in the
            // same turn, no extra threads touching LPC state).
            Efuns.MmorpgEfuns.TickPoll(Interp);
            Efuns.WorkerEfuns.Poll(Interp);
            Interp.DrainMicrotasks();
        }
        var pending = _immediate.ToArray();
        _immediate.Clear();
        foreach (var action in pending) { if (Interp != null) Interp.EvalCost = 0; action(); }
        LoopProfiler.Record("poll", pollStart);

        long pollMs = NowMillis - tickWallStart;
        HealthMonitor.SetPhase("callout", "due=" + _callOuts.Count(co => !co.Removed && co.DueMillis <= NowMillis));
        long calloutStart = LoopProfiler.Start();
        long now = NowMillis;
        CallOut[] due = _callOuts.Where(co => !co.Removed && co.DueMillis <= now).ToArray();
        foreach (var co in due)
        {
            if (co.IntervalMillis > 0) co.DueMillis = now + co.IntervalMillis;
            else _callOuts.Remove(co);
            if (co.Promise != null) { var p = co.Promise; Interp.PostMicrotask(() => Interp.SettlePromise(p, 1, LpcValue.Zero)); continue; }
            if (co.Object == null || co.Object.Destructed) continue;
            try
            {
                Interp.EvalCost = 0;
                Interp.NextOrigin = "internal";
                if (co.FnValue != null) Interp.CallFunctionValue(co.FnValue, co.Args);
                else Interp.CallFunctionSafe(co.Object, co.Function, co.Args);
            }
            catch (Exception e) { Log("Error in call_out " + co.Function + ": " + e.Message); }
        }

        LoopProfiler.Record("callout", calloutStart);

        if (now - _lastHeartBeat >= Config.HeartBeatInterval * 1000L)
        {
            _lastHeartBeat = now;
            HealthMonitor.SetPhase("heartbeat");
            long hbStart = LoopProfiler.Start();
            RunHeartBeat();
            LoopProfiler.Record("heartbeat", hbStart);
        }
        // Flush coalesced transport output once per turn: everything
        // handlers/call_outs queued this iteration leaves as one write
        // per connection.
        if (Interp != null)
        {
            HealthMonitor.SetPhase("flush");
            long flushStart = LoopProfiler.Start();
            Efuns.TransportEfuns.FlushAll(Interp);
            LoopProfiler.Record("flush", flushStart);
        }
        LoopProfiler.Record("tick", tickStart);
        long tickMs = NowMillis - tickWallStart;
        if (tickMs >= 1000)
            Log("[health] slow tick " + tickMs + "ms poll=" + pollMs
                + "ms phase=" + HealthMonitor.CurrentPhase
                + (HealthMonitor.PhaseDetail.Length > 0
                    ? " detail=" + HealthMonitor.PhaseDetail : ""));
        HealthMonitor.SetPhase("idle");
        HealthMonitor.Beat();
        if (ShutdownRequested) Running = false;
        return pollEvents;
    }

    void RunHeartBeat()
    {
        foreach (var obj in Objects.AllObjects.ToArray())
        {
            if (obj.Destructed || obj.HeartBeat <= 0) continue;
            try { Interp.EvalCost = 0; Interp.CallFunctionSafe(obj, "heart_beat"); }
            catch (Exception e) { Log("heart_beat error in " + obj.ObjectName + ": " + e.Message); }
        }
    }

    public void Run(int idleSleepMillis = 20)
    {
        while (Running)
        {
            // v21: 有事件只睡 1ms（Windows/PocketNT 睡眠粒度
            // 約 15ms，固定 20ms 會變成移動 ack 抖動/爆衝），
            // 完全閒置才睡 idleSleepMillis 省 CPU。
            int events = RunOnce();
            if (Running)
                Thread.Sleep(events > 0 ? 1 : idleSleepMillis);
        }
    }
}

/// <summary>Deterministic random source for efuns (random, shuffle, element_of).</summary>
public sealed partial class EventLoop
{
    readonly Random _random = new();
    public int Random(int max) => max <= 0 ? 0 : _random.Next(max);
    public void SeedRandom(int seed) { }
}
