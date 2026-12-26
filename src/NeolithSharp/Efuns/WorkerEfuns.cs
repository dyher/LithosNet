using System.IO.Compression;
using System.Security.Cryptography;
using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>
/// Generic worker pool (see MMORPG.md "效能架構"): pure-computation jobs
/// run on background threads, results are delivered back on the event
/// loop, so LPC state is only ever touched by the main thread
/// (Skynet-style message passing, without giving up the single-threaded
/// deterministic world). Job types are generic kernels; which jobs a
/// game submits, with what parameters, is LPC configuration:
///
///   mmorpg_job_submit(type, params[, handler, function]) -> job id
///   mmorpg_job_submit(type, params, function_pointer)    -> job id
///   callback(job_id, ([ "ok":, "type":, "result":/"error":,
///                       "elapsed_ms": ]))
///   mmorpg_job_poll()          deliver finished jobs now (loop does it)
///   mmorpg_job_info(id)        queued|running|done|cancelled, type, ms
///   mmorpg_job_cancel(id)      queued jobs only; running jobs finish
///   mmorpg_job_config([opts])  workers / max_queue, returns settings
///
/// Job types (params mapping):
///   "path"       map, x0, y0, x1, y1, diag -> array of ({x,y}) or 0
///                (map is snapshotted under the lock, search is off-lock)
///   "compress"   data, format zlib|gzip (default zlib) -> buffer
///   "decompress" data, format zlib|gzip -> buffer
///   "hash"       data, algo sha256|sha1|md5 (default sha256) -> hex string
///   "parse_yaml" data[, max_depth] -> parsed value
///   "parse_table" data[, table options...] -> parsed rows
/// Params must be plain data (the driver copies what it needs before
/// handing work to a thread); results are fresh values built off-thread
/// and only published to LPC by the delivery callback.
/// </summary>
public static class WorkerEfuns
{
    sealed class Job
    {
        public int Id;
        public string Type;
        public LpcObjectInstance Handler;
        public string Function;
        public LpcFunction FunctionValue;
        public string State = "queued"; // queued|running|done|cancelled
        public long SubmittedMs, ElapsedMs;
        public LpcMapping Result;
        public bool Delivered;
        public int Generation;
    }

    static readonly object Lock = new();
    static readonly Dictionary<int, Job> Jobs = new();
    static readonly Queue<Job> Done = new();
    static int _nextId = 1;
    static int _generation;
    static int _workers = Math.Clamp(Environment.ProcessorCount - 1, 1, 4);
    static int _maxQueue = 1024;
    static SemaphoreSlim _slots;
    static int _slotsFor = -1;
    static bool _polling;

    static long NowMs() => Environment.TickCount64;

    public static void ClearAll()
    {
        lock (Lock)
        {
            _generation++; // in-flight jobs finish into the void
            Jobs.Clear();
            Done.Clear();
        }
    }

    static SemaphoreSlim Slots()
    {
        lock (Lock)
        {
            if (_slots == null || _slotsFor != _workers)
            {
                // Old semaphore keeps governing already-running jobs; new
                // submissions use the new width.
                _slots = new SemaphoreSlim(_workers, _workers);
                _slotsFor = _workers;
            }
            return _slots;
        }
    }

    public static void Register(EfunTable t)
    {
        t.Add("mmorpg_job_submit", (i, a) => Submit(i, a));
        t.Add("mmorpg_job_poll", (i, a) => new LpcInt(Poll(i)));
        t.Add("mmorpg_job_cancel", (i, a) =>
        {
            int id = (int)Values.ToLong(a[0]);
            lock (Lock)
            {
                if (!Jobs.TryGetValue(id, out var job) || job.State != "queued")
                    return LpcValue.Zero;
                job.State = "cancelled";
                return new LpcInt(1);
            }
        });
        t.Add("mmorpg_job_info", (i, a) =>
        {
            int id = (int)Values.ToLong(a[0]);
            lock (Lock)
            {
                if (!Jobs.TryGetValue(id, out var job)) return LpcValue.Zero;
                var info = new LpcMapping();
                info[new LpcString("id")] = new LpcInt(job.Id);
                info[new LpcString("type")] = new LpcString(job.Type);
                info[new LpcString("state")] = new LpcString(job.State);
                info[new LpcString("elapsed_ms")] = new LpcInt(job.ElapsedMs);
                info[new LpcString("queued_ms")] =
                    new LpcInt(Math.Max(0, NowMs() - job.SubmittedMs));
                return info;
            }
        });
        t.Add("mmorpg_job_config", (i, a) =>
        {
            var opts = MmorpgEfuns.OptMap(a, 0, "mmorpg_job_config");
            MmorpgEfuns.CheckKeys(opts, "mmorpg_job_config", "workers", "max_queue");
            lock (Lock)
            {
                if (MmorpgEfuns.Has(opts, "workers"))
                {
                    long w = MmorpgEfuns.GetInt(opts, "workers", 0, "mmorpg_job_config");
                    if (w < 1 || w > 64)
                        throw new LpcRuntimeException("mmorpg_job_config: workers must be 1..64");
                    _workers = (int)w;
                }
                if (MmorpgEfuns.Has(opts, "max_queue"))
                {
                    long q = MmorpgEfuns.GetInt(opts, "max_queue", 0, "mmorpg_job_config");
                    if (q < 1)
                        throw new LpcRuntimeException("mmorpg_job_config: max_queue must be >= 1");
                    _maxQueue = (int)q;
                }
                var info = new LpcMapping();
                info[new LpcString("workers")] = new LpcInt(_workers);
                info[new LpcString("max_queue")] = new LpcInt(_maxQueue);
                info[new LpcString("pending")] = new LpcInt(
                    Jobs.Values.Count(j => j.State is "queued" or "running"));
                return info;
            }
        });
    }

    static LpcValue Submit(Interpreter i, LpcValue[] a)
    {
        string type = Values.ToText(a[0]);
        var parms = a.Length > 1 ? a[1] as LpcMapping : null;
        if (a.Length > 1 && parms == null &&
            !(a[1] is LpcInt z && z.Value == 0) && a[1] is not LpcUndefined)
            throw new LpcRuntimeException("mmorpg_job_submit: params must be a mapping");
        // Validate + snapshot inputs on the main thread; the worker only
        // sees plain .NET data / fresh LPC values it builds itself.
        Func<LpcValue> work = Prepare(type, parms);
        var job = new Job { Type = type, SubmittedMs = NowMs() };
        if (a.Length > 2 && a[2] is LpcFunction fn)
        {
            job.FunctionValue = fn;
            job.Handler = i.Objects.ObjectFromValue(fn.Target)
                ?? throw new LpcRuntimeException("mmorpg_job_submit: function target is gone");
        }
        else if (a.Length > 2)
        {
            job.Handler = i.Objects.ObjectFromValue(a[2])
                ?? throw new LpcRuntimeException("mmorpg_job_submit: handler must be an object");
            if (a.Length > 3 && a[3] is LpcFunction fn2)
            {
                job.FunctionValue = fn2;
                var target = i.Objects.ObjectFromValue(fn2.Target);
                if (target != null) job.Handler = target;
            }
            else if (a.Length > 3 && a[3] is LpcString)
                job.Function = Values.ToText(a[3]);
            else
                throw new LpcRuntimeException("mmorpg_job_submit: function must be a string or function pointer");
        }
        var slots = Slots();
        lock (Lock)
        {
            int pending = Jobs.Values.Count(j => j.State is "queued" or "running");
            if (pending >= _maxQueue)
                throw new LpcRuntimeException("mmorpg_job_submit: queue full (" + _maxQueue + ")");
            job.Id = _nextId++;
            job.Generation = _generation;
            Jobs[job.Id] = job;
        }
        Task.Run(async () =>
        {
            await slots.WaitAsync().ConfigureAwait(false);
            try
            {
                lock (Lock)
                {
                    if (job.State == "cancelled" || job.Generation != _generation)
                        return;
                    job.State = "running";
                }
                long t0 = NowMs();
                var result = new LpcMapping();
                result[new LpcString("type")] = new LpcString(job.Type);
                try
                {
                    result[new LpcString("result")] = work();
                    result[new LpcString("ok")] = new LpcInt(1);
                }
                catch (Exception e)
                {
                    result[new LpcString("ok")] = LpcValue.Zero;
                    result[new LpcString("error")] = new LpcString(e.Message);
                }
                lock (Lock)
                {
                    job.ElapsedMs = NowMs() - t0;
                    result[new LpcString("elapsed_ms")] = new LpcInt(job.ElapsedMs);
                    job.Result = result;
                    job.State = "done";
                    if (job.Generation == _generation) Done.Enqueue(job);
                }
            }
            finally { slots.Release(); }
        });
        return new LpcInt(job.Id);
    }

    /// <summary>Deliver finished jobs to their LPC callbacks. Called by
    /// the event loop every iteration; also mmorpg_job_poll().</summary>
    public static int Poll(Interpreter i)
    {
        if (_polling) return 0;
        Job[] ready;
        lock (Lock)
        {
            ready = Done.ToArray();
            Done.Clear();
        }
        int delivered = 0;
        _polling = true;
        try
        {
            foreach (var job in ready)
            {
                lock (Lock)
                {
                    if (job.Delivered) continue;
                    job.Delivered = true;
                    Jobs.Remove(job.Id);
                }
                if (job.Handler == null) continue;
                if (job.Handler.Destructed) continue;
                i.EvalCost = 0;
                if (job.FunctionValue != null)
                {
                    try
                    {
                        i.CallFunctionValue(job.FunctionValue,
                            new LpcValue[] { new LpcInt(job.Id), job.Result });
                    }
                    catch (Exception e) when (e is LpcRuntimeException or LpcCompileException)
                    {
                        i.Objects.ReportRuntimeError(e.Message, job.Handler, "job:" + job.Type);
                    }
                }
                else if (i.HasFunction(job.Handler, job.Function))
                    i.CallFunctionSafe(job.Handler, job.Function,
                        new LpcInt(job.Id), job.Result);
                delivered++;
            }
        }
        finally { _polling = false; }
        return delivered;
    }

    static string ReqStr(LpcMapping p, string key, string type)
    {
        if (!MmorpgEfuns.Has(p, key))
            throw new LpcRuntimeException("mmorpg_job_submit " + type + ": missing \"" + key + "\"");
        return Values.ToText(MmorpgEfuns.Get(p, key));
    }
    static long ReqInt(LpcMapping p, string key, string type)
    {
        if (!MmorpgEfuns.Has(p, key))
            throw new LpcRuntimeException("mmorpg_job_submit " + type + ": missing \"" + key + "\"");
        return Values.ToLong(MmorpgEfuns.Get(p, key));
    }
    static byte[] ReqBytes(LpcMapping p, string type)
    {
        if (!MmorpgEfuns.Has(p, "data"))
            throw new LpcRuntimeException("mmorpg_job_submit " + type + ": missing \"data\"");
        return MmorpgEfuns.BytesOf(MmorpgEfuns.Get(p, "data")).ToArray();
    }

    static Func<LpcValue> Prepare(string type, LpcMapping p)
    {
        switch (type)
        {
            case "path":
            {
                string map = ReqStr(p, "map", type);
                int x0 = (int)ReqInt(p, "x0", type), y0 = (int)ReqInt(p, "y0", type);
                int x1 = (int)ReqInt(p, "x1", type), y1 = (int)ReqInt(p, "y1", type);
                bool diag = MmorpgEfuns.GetInt(p, "diag", 0, "mmorpg_job_submit") != 0;
                return () =>
                {
                    var steps = MmorpgEfuns.PathSnapshot(map, x0, y0, x1, y1, diag);
                    if (steps == null) return LpcValue.Zero;
                    return new LpcArray(steps.Select(s => (LpcValue)new LpcArray(
                        new LpcValue[] { new LpcInt(s.X), new LpcInt(s.Y) })).ToArray());
                };
            }
            case "compress":
            case "decompress":
            {
                var data = ReqBytes(p, type);
                string format = MmorpgEfuns.GetStr(p, "format", "zlib", "mmorpg_job_submit");
                if (format != "zlib" && format != "gzip")
                    throw new LpcRuntimeException("mmorpg_job_submit " + type + ": format must be zlib|gzip");
                bool compress = type == "compress";
                return () =>
                {
                    using var ms = new MemoryStream();
                    if (compress)
                    {
                        using (Stream zs = format == "zlib"
                            ? new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)
                            : new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                            zs.Write(data, 0, data.Length);
                    }
                    else
                    {
                        using var input = new MemoryStream(data);
                        using Stream zs = format == "zlib"
                            ? new ZLibStream(input, CompressionMode.Decompress)
                            : new GZipStream(input, CompressionMode.Decompress);
                        zs.CopyTo(ms);
                    }
                    return new LpcBuffer(ms.ToArray());
                };
            }
            case "hash":
            {
                var data = ReqBytes(p, type);
                string algo = MmorpgEfuns.GetStr(p, "algo", "sha256", "mmorpg_job_submit");
                if (algo != "sha256" && algo != "sha1" && algo != "md5")
                    throw new LpcRuntimeException("mmorpg_job_submit hash: algo must be sha256|sha1|md5");
                return () =>
                {
                    byte[] digest = algo switch
                    {
                        "sha1" => SHA1.HashData(data),
                        "md5" => MD5.HashData(data),
                        _ => SHA256.HashData(data),
                    };
                    return new LpcString(Convert.ToHexString(digest).ToLowerInvariant());
                };
            }
            case "parse_yaml":
            {
                var data = ReqBytes(p, type);
                var opts = new LpcMapping();
                if (MmorpgEfuns.Has(p, "max_depth"))
                    opts[new LpcString("max_depth")] = MmorpgEfuns.Get(p, "max_depth");
                return () => ResourceEfuns.ParseYaml(
                    new LpcValue[] { new LpcBuffer(data), opts });
            }
            case "parse_table":
            {
                var data = ReqBytes(p, type);
                // Forward every param except "data" as table options; the
                // option values are plain data read on the worker thread.
                var opts = new LpcMapping();
                if (p != null)
                    foreach (var e in p.Entries())
                        if (!(e.Key is LpcString ks && ks.ToString() == "data"))
                            opts[e.Key] = e.Value;
                return () => ResourceEfuns.ParseTable(
                    new LpcValue[] { new LpcBuffer(data), opts });
            }
            default:
                throw new LpcRuntimeException("mmorpg_job_submit: unknown job type \"" + type +
                    "\" (path|compress|decompress|hash|parse_yaml|parse_table)");
        }
    }
}
