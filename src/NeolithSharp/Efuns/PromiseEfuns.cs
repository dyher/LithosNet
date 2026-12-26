using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>Async/promise package efuns.</summary>
public static class PromiseEfuns
{
    static LpcPromise P(LpcValue v, string fn) =>
        v as LpcPromise ?? throw new LpcRuntimeException(fn + ": argument is not a promise");

    static LpcFunction F(LpcValue v, string fn) =>
        v == null || v is LpcUndefined || (v is LpcInt i && i.Value == 0) ? null
        : v as LpcFunction ?? throw new LpcRuntimeException(fn + ": argument is not a function");

    public static void Register(EfunTable t)
    {
        t.Add("promise_create", (i, a) => i.TrackPromise(new LpcPromise(), "create"));
        t.Add("promisep", (i, a) => a[0] is LpcPromise ? new LpcInt(1) : LpcValue.Zero);
        t.Add("promise_resolve", (i, a) =>
        {
            if (a[0] is LpcPromise p)
            {
                if (p.BodyOwned) throw new LpcRuntimeException(p.State != 0
                    ? "promise_resolve: promise already settled"
                    : "promise_resolve: promise belongs to an async function body");
                if (p.State != 0) throw new LpcRuntimeException("promise_resolve: promise already settled");
                if (a.Length > 1 && ReferenceEquals(a[1], p)) throw new LpcRuntimeException("promise_resolve: promise cannot resolve to itself");
                i.SettlePromise(p, 1, a.Length > 1 ? a[1] : LpcValue.Zero); return p;
            }
            var np = new LpcPromise();
            i.SettlePromise(np, 1, a[0]);
            return np;
        });
        t.Add("promise_reject", (i, a) =>
        {
            if (a[0] is LpcPromise p)
            {
                if (p.BodyOwned) throw new LpcRuntimeException(p.State != 0
                    ? "promise_reject: promise already settled"
                    : "promise_reject: promise belongs to an async function body");
                if (p.State != 0) throw new LpcRuntimeException("promise_reject: promise already settled");
                if (a.Length > 1 && ReferenceEquals(a[1], p)) throw new LpcRuntimeException("promise_reject: promise cannot reject with itself");
                i.SettlePromise(p, 2, a.Length > 1 ? a[1] : new LpcString("*promise rejected")); return p;
            }
            var np = new LpcPromise();
            i.SettlePromise(np, 2, a.Length > 0 ? a[0] : new LpcString("*promise rejected"));
            return np;
        });
        t.Add("promise_then", (i, a) => i.ThenPromise(P(a[0], "promise_then"),
            a.Length > 1 ? F(a[1], "promise_then") : null,
            a.Length > 2 ? F(a[2], "promise_then") : null));
        t.Add("promise_catch", (i, a) => i.ThenPromise(P(a[0], "promise_catch"), null, F(a[1], "promise_catch")));
        t.Add("promise_status", (i, a) => { var p = P(a[0], "promise_status"); i.CheckAdoptedCollected(p); return new LpcInt(p.State); });
        t.Add("promise_result", (i, a) =>
        {
            var p = P(a[0], "promise_result");
            if (p.State == 0) throw new LpcRuntimeException("promise_result: promise is still pending");
            return p.Result ?? LpcValue.Zero;
        });
        t.Add("promise_cancel", (i, a) =>
        {
            var p = P(a[0], "promise_cancel");
            if (!p.BodyOwned) throw new LpcRuntimeException("promise_cancel: promise does not belong to an async function");
            if (p.State != 0) return LpcValue.Zero;
            p.Cancelled = true;
            i.CancelParked(p);
            return new LpcInt(1);
        });
        t.Add("has_cycle", (i, a) => new LpcInt(HasCycle(a[0], new HashSet<object>()) ? 1 : 0));
        t.Add("break_cycles", (i, a) => new LpcInt(BreakCycles(a[0])));
        t.Add("promise_all", (i, a) => Combinator(i, a, "all"));
        t.Add("promise_race", (i, a) => Combinator(i, a, "race"));
        t.Add("promise_any", (i, a) => Combinator(i, a, "any"));
        t.Add("promise_all_settled", (i, a) => Combinator(i, a, "all_settled"));
        t.Add("promise_info", (i, a) =>
        {
            GC.Collect();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var rows = new List<LpcPromise>();
            lock (LpcPromise.Registry)
            {
                LpcPromise.Registry.RemoveAll(w => !w.TryGetTarget(out _));
                foreach (var w in LpcPromise.Registry)
                    if (w.TryGetTarget(out var p) && p.State == 0 && p.Kind != null &&
                        (p.OwnerAlive == null || p.OwnerAlive()))
                        rows.Add(p);
            }
            return new LpcArray(rows.OrderBy(p => p.Seq).Select(p =>
            {
                var m = new LpcMapping();
                m[new LpcString("age")] = new LpcInt(Math.Max(0, now - p.CreatedUnix));
                m[new LpcString("kind")] = new LpcString(p.Kind);
                m[new LpcString("object")] = p.Owner ?? LpcValue.Zero;
                return (LpcValue)m;
            }).ToArray());
        });
        t.Add("async_yield", (i, a) =>
        {
            if (i.PendingYields.Count >= 100000)
                throw new LpcRuntimeException("*too many yields pending (max pending promise deliveries)\n");
            var p = i.TrackPromise(new LpcPromise(), "yield");
            i.PendingYields.Add(p);
            return p;
        });
        t.Add("async_info", (i, a) =>
        {
            i.PruneParked();
            if (a.Length > 0 && a[0].IsTrue)
            {
                var m = new LpcMapping();
                m[new LpcString("suspended")] = new LpcInt(i.ParkedFrames.Count);
                m[new LpcString("microtasks")] = new LpcInt(i.MicrotaskCount);
                m[new LpcString("drain_budget")] = new LpcInt(i.DrainEvalBudgetUs);
                m[new LpcString("drain_eval_budget")] = new LpcInt(i.DrainEvalBudgetUs);
                m[new LpcString("drain_yields")] = new LpcInt(i.DrainYields);
                m[new LpcString("drain_arms_loop")] = new LpcInt(i.DrainArmsLoop);
                m[new LpcString("pending_deliveries")] = new LpcInt(i.MicrotaskCount);
                return m;
            }
            return new LpcArray(i.ParkedFrames.Select(f =>
            {
                var m = new LpcMapping();
                m[new LpcString("object")] = f.Object?.Value ?? LpcValue.Zero;
                m[new LpcString("function")] = new LpcString(f.Function?.Name ?? "");
                m[new LpcString("program")] = new LpcString(f.CodeOwner?.FileName ?? "");
                m[new LpcString("promise")] = f.AsyncPromise ?? (LpcValue)LpcValue.Zero;
                m[new LpcString("awaiting")] = f.Awaiting ?? (LpcValue)LpcValue.Zero;
                m[new LpcString("ready")] = new LpcInt(f.Awaiting != null && f.Awaiting.State != 0 ? 1 : 0);
                m[new LpcString("acatch_depth")] = new LpcInt(0);
                m[new LpcString("id")] = new LpcInt(f.Id);
                string fn2 = f.CodeOwner?.FileName ?? "";
                m[new LpcString("file")] = new LpcString(fn2.EndsWith(".lpc") || fn2.EndsWith(".c") ? fn2 : fn2 + ".lpc");
                m[new LpcString("line")] = new LpcInt(1);
                return (LpcValue)m;
            }).ToArray());
        });
        t.Add("defer", (i, a) =>
        {
            if (a[0] is not LpcFunction fn) throw new LpcRuntimeException("defer: function expected");
            var frame = i.Frames.Count > 0 ? i.Frames[^1] : null;
            if (frame == null) throw new LpcRuntimeException("defer: no current function");
            frame.Defers.Add(fn);
            return LpcValue.Zero;
        });
        t.Add("async_read", (i, a) => AsyncIo(i, a, "read"));
        t.Add("async_write", (i, a) => AsyncIo(i, a, "write"));
        t.Add("async_getdir", (i, a) => AsyncIo(i, a, "getdir"));
        t.Add("call_out_promise", (i, a) =>
        {
            var p = i.TrackPromise(new LpcPromise(), "call_out");
            long delayMs = a.Length > 0 ? (long)(Values.ToDouble(a[0]) * 1000) : 0;
            var owner = i.CurrentObject;
            i.Objects.CallOut(owner, "__promise_timer", delayMs, Array.Empty<LpcValue>());
            // Resolve via microtask check loop on the event loop: use a timer call_out on master is
            // overkill; schedule through Loop post with due check in DrainMicrotasks is not timed,
            // so use a background timer posting a microtask.
            i.HoldPromise(p);
            var timer = new System.Threading.Timer(_ =>
                i.PostMicrotask(() => { i.ReleasePromise(p); i.SettlePromise(p, 1, a.Length > 1 ? a[1] : LpcValue.Zero); }),
                null, Math.Max(0, delayMs), System.Threading.Timeout.Infinite);
            return p;
        });
    }

    static LpcValue Combinator(Interpreter i, LpcValue[] a, string kind)
    {
        if (a[0] is not LpcArray arr) throw new LpcRuntimeException("promise_" + kind + ": array expected");
        var result = i.TrackPromise(new LpcPromise(), "combinator");
        var items = arr.Items.Select(v => v is LpcPromise p ? p : i.ThenPromise(Wrap(i, v), null, null, track: false)).ToArray();
        if (items.Length == 0)
        {
            if (kind == "race") throw new LpcRuntimeException("promise_race: empty race would never settle");
            if (kind == "any") i.SettlePromise(result, 2, new LpcString("promise_any: no promises"));
            else i.SettlePromise(result, 1, LpcArray.Empty);
            return result;
        }
        var values = new LpcValue[items.Length];
        var states = new int[items.Length];
        int remaining = items.Length, rejected = 0;
        void OnInput(int captured, int state, LpcValue res)
        {
            if (states[captured] != 0) return;
            states[captured] = state;
            values[captured] = res;
            if (kind == "race") { i.SettlePromise(result, state, res); return; }
            if (kind == "any" && state == 1) { i.SettlePromise(result, 1, res); return; }
            // promise_all rejects on the first rejected input, without
            // waiting for the rest.
            if (kind == "all" && (state == 2 || state == 3))
            {
                i.SettlePromise(result, state, res);
                remaining--;
                return;
            }
            if (state == 2 || state == 3) rejected++;
            if (--remaining == 0)
            {
                if (kind == "all" && rejected > 0)
                {
                    int first = Array.FindIndex(states, st => st == 2 || st == 3);
                    i.SettlePromise(result, states[first], values[first]);
                }
                else if (kind == "any" && rejected == items.Length)
                    i.SettlePromise(result, 2, new LpcArray(values));
                else if (kind == "all_settled")
                {
                    var rows = items.Select((x, xi) =>
                    {
                        var m = new LpcMapping();
                        m[new LpcString("status")] = new LpcInt(states[xi]);
                        m[new LpcString(states[xi] == 1 ? "value" : "reason")] = values[xi] ?? LpcValue.Zero;
                        return (LpcValue)m;
                    }).ToArray();
                    i.SettlePromise(result, 1, new LpcArray(rows));
                }
                else i.SettlePromise(result, 1, new LpcArray(values));
            }
        }
        for (int idx = 0; idx < items.Length; idx++)
        {
            int captured = idx;
            i.AttachInternal(items[idx], p => OnInput(captured, p.State, p.Result));
            if (arr.Items[idx] is LpcPromise)
                i.WatchCollected(items[idx],
                    () => OnInput(captured, 2, new LpcString("*promise input was collected\n")));
        }
        return result;
    }

    static LpcValue AsyncIo(Interpreter i, LpcValue[] a, string kind)
    {
        string mudPath = Values.ToText(a[0]);
        string full = Path.Combine(i.Config.MudlibDirectory, mudPath.TrimStart('/'));
        LpcFunction cb = a.Length > 1 && a[^1] is LpcFunction f ? f : null;
        var p = i.TrackPromise(new LpcPromise(), "io");
        if (cb == null) i.HoldPromise(p);
        System.Threading.Tasks.Task.Run(() =>
        {
            LpcValue result; bool ok = true;
            try
            {
                result = kind switch
                {
                    "read" => new LpcString(File.ReadAllBytes(full)),
                    "write" => WriteAsync(full, a),
                    _ => new LpcArray(Directory.GetFileSystemEntries(full)
                        .Select(x => (LpcValue)new LpcString(Path.GetFileName(x))).ToArray()),
                };
            }
            catch { ok = false; result = kind == "getdir" ? LpcArray.Empty : new LpcInt(-1); }
            i.PostMicrotask(() =>
            {
                if (cb != null) { try { i.CallFunctionValue(cb, new[] { result }); } catch { } }
                else { i.ReleasePromise(p); i.SettlePromise(p, ok ? 1 : 2, result); }
            });
        });
        return cb != null ? LpcValue.Zero : p;
    }

    static LpcValue WriteAsync(string full, LpcValue[] a)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(full));
        bool overwrite = a.Length > 2 && a[2].IsTrue;
        if (overwrite || !File.Exists(full)) File.WriteAllBytes(full, ((LpcString)a[1]).Bytes);
        else { using var fs = new FileStream(full, FileMode.Append); var b = ((LpcString)a[1]).Bytes; fs.Write(b, 0, b.Length); }
        return LpcValue.Zero;
    }

    static bool IsCompound(LpcValue v) => v is LpcArray or LpcMapping or LpcClass or LpcFunction or LpcPromise;

    static bool HasCycle(LpcValue v, HashSet<object> path)
    {
        if (!IsCompound(v)) return false;
        if (!path.Add(v)) return true;
        bool r = v switch
        {
            LpcArray arr => arr.Items.Any(x => HasCycle(x, path)),
            LpcMapping m => m.Entries().Any(e => HasCycle(e.Key, path) || HasCycle(e.Value, path)),
            LpcClass c => c.Fields.Any(x => HasCycle(x, path)),
            LpcFunction f => f.BoundArgs.Any(x => HasCycle(x, path)),
            LpcPromise p => (p.Result != null && HasCycle(p.Result, path)) || p.Handlers.Any(h => HandlerHasCycle(h, path)),
            _ => false,
        };
        path.Remove(v);
        return r;
    }

    static bool HandlerHasCycle(object h, HashSet<object> path)
    {
        if (h is not Interpreter.PromiseHandler ph) return false;
        if (ph.OnFulfilled != null && HasCycle(ph.OnFulfilled, path)) return true;
        if (ph.OnRejected != null && HasCycle(ph.OnRejected, path)) return true;
        if (ph.Chained != null && HasCycle(ph.Chained, path)) return true;
        if (ph.Parked != null && FrameHasCycle(ph.Parked, path)) return true;
        return false;
    }

    static bool FrameHasCycle(Interpreter.Frame f, HashSet<object> path)
    {
        if (!path.Add(f)) return true;
        bool r = (f.Locals != null && f.Locals.Any(x => HasCycle(x, path)))
            || (f.SavedStack != null && f.SavedStack.Any(x => HasCycle(x, path)))
            || f.Defers.Any(d => HasCycle(d, path))
            || (f.AsyncPromise != null && HasCycle(f.AsyncPromise, path))
            || (f.Awaiting != null && HasCycle(f.Awaiting, path));
        path.Remove(f);
        return r;
    }

    static int BreakCycles(LpcValue v)
    {
        int broken = 0;
        var path = new HashSet<object>();
        var done = new HashSet<object>();
        void Visit(LpcValue x)
        {
            if (!IsCompound(x) || done.Contains(x)) return;
            path.Add(x);
            switch (x)
            {
                case LpcArray arr:
                    for (int i = 0; i < arr.Items.Length; i++)
                    {
                        if (IsCompound(arr.Items[i]) && path.Contains(arr.Items[i])) { arr.Items[i] = LpcValue.Zero; broken++; }
                        else Visit(arr.Items[i]);
                    }
                    break;
                case LpcMapping m:
                    foreach (var e in m.Entries())
                    {
                        if (IsCompound(e.Key) && path.Contains(e.Key)) { m.RemoveIdentity(e.Key); broken++; continue; }
                        Visit(e.Key);
                        if (IsCompound(e.Value) && path.Contains(e.Value)) { m[e.Key] = LpcValue.Zero; broken++; }
                        else Visit(e.Value);
                    }
                    break;
                case LpcClass c:
                    for (int i = 0; i < c.Fields.Length; i++)
                    {
                        if (IsCompound(c.Fields[i]) && path.Contains(c.Fields[i])) { c.Fields[i] = LpcValue.Zero; broken++; }
                        else Visit(c.Fields[i]);
                    }
                    break;
                case LpcFunction f:
                    if (path.Contains(f.BoundArgs))
                    {
                        f.BoundArgs = f.BoundArgs.Select(_ => LpcValue.Zero).ToArray();
                        broken++;
                    }
                    else
                    {
                        path.Add(f.BoundArgs);
                        for (int i = 0; i < f.BoundArgs.Length; i++)
                        {
                            if (IsCompound(f.BoundArgs[i]) && path.Contains(f.BoundArgs[i])) { f.BoundArgs[i] = LpcValue.Zero; broken++; }
                            else Visit(f.BoundArgs[i]);
                        }
                        path.Remove(f.BoundArgs);
                    }
                    break;
                case LpcPromise p:
                    if (p.Result != null && IsCompound(p.Result) && path.Contains(p.Result)) { p.Result = LpcValue.Zero; broken++; }
                    else if (p.Result != null) Visit(p.Result);
                    foreach (var h in p.Handlers.ToList())
                    {
                        if (h is not Interpreter.PromiseHandler ph) continue;
                        if (ph.OnFulfilled != null) Visit(ph.OnFulfilled);
                        if (ph.OnRejected != null) Visit(ph.OnRejected);
                        if (ph.Chained != null)
                        {
                            if (path.Contains(ph.Chained)) { ph.Chained = null; broken++; }
                            else Visit(ph.Chained);
                        }
                        if (ph.Parked != null) VisitFrame(ph.Parked);
                    }
                    break;
            }
            path.Remove(x);
            done.Add(x);
        }
        void VisitFrame(Interpreter.Frame f)
        {
            if (done.Contains(f)) return;
            path.Add(f);
            // Value slots are breakable; the defer functions and the
            // coroutine's own result promise are not cut.
            if (f.Locals != null)
                for (int i2 = 0; i2 < f.Locals.Length; i2++)
                {
                    if (IsCompound(f.Locals[i2]) && path.Contains(f.Locals[i2])) { f.Locals[i2] = LpcValue.Zero; broken++; }
                    else Visit(f.Locals[i2]);
                }
            if (f.SavedStack != null)
                for (int i2 = 0; i2 < f.SavedStack.Count; i2++)
                {
                    if (IsCompound(f.SavedStack[i2]) && path.Contains(f.SavedStack[i2])) { f.SavedStack[i2] = LpcValue.Zero; broken++; }
                    else Visit(f.SavedStack[i2]);
                }
            foreach (var d in f.Defers) Visit(d);
            if (f.Awaiting != null && !path.Contains(f.Awaiting)) Visit(f.Awaiting);
            path.Remove(f);
            done.Add(f);
        }
        Visit(v);
        return broken;
    }

    static LpcPromise Wrap(Interpreter i, LpcValue v)
    {
        var p = new LpcPromise();
        i.SettlePromise(p, 1, v);
        return p;
    }

    static void Attach(Interpreter i, LpcPromise p, Action<LpcPromise> cb)
    {
        if (p.State != 0) i.PostMicrotask(() => cb(p));
        else
        {
            // Piggyback: poll via chained promise handler with a marker function is complex;
            // store callback in a handler whose Chained we settle-check through ThenPromise.
            var chained = i.ThenPromise(p, null, null, track: false);
            void Check()
            {
                if (chained.State != 0) cb(p);
                else i.PostMicrotask(Check);
            }
            i.PostMicrotask(Check);
        }
    }
}
