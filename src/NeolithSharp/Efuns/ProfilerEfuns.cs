using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>
/// 事件迴圈 profiler 的 LPC 讀取面（量測本體見 Driver/LoopProfiler）。
///
///   mmorpg_profile() -> ([
///       "enabled": 0/1,
///       "tick":   ([ "count":, "total_us":, "avg_us":, "max_us":,
///                    "buckets": ({ &lt;100us, &lt;1ms, &lt;5ms, &lt;20ms,
///                                   &lt;50ms, &gt;=50ms }) ]),
///       "poll": ..., "callout": ..., "heartbeat": ...,
///       "flush": ..., "packet": ... ])
///   mmorpg_profile_reset() -> 1（清零全部統計）
///   mmorpg_profile_set_enabled(0|1) -> 目前狀態（預設開啟、低開銷；
///       關閉後量測點只剩 bool 檢查，統計保留不自動清零）
///
/// 用途：@指令/GM 面板顯示 tick 分佈、找封包 handler 熱點；
/// driver 只給數字，呈現與告警閾值是 LPC 的事。
/// </summary>
public static class ProfilerEfuns
{
    static readonly string[] Known =
        { "tick", "poll", "callout", "heartbeat", "flush", "packet" };

    public static void Register(EfunTable t)
    {
        t.Add("mmorpg_profile", (i, a) =>
        {
            var snap = LoopProfiler.Snapshot();
            var m = new LpcMapping();
            m[new LpcString("enabled")] = new LpcInt(LoopProfiler.Enabled ? 1 : 0);
            // 已知類別永遠出現（尚無樣本時 count=0），LPC 不必先判存在。
            foreach (var name in Known)
                m[new LpcString(name)] = StatMap(
                    snap.TryGetValue(name, out var s) ? s : null);
            foreach (var (name, s) in snap)
                if (!Known.Contains(name))
                    m[new LpcString(name)] = StatMap(s);
            return m;
        });
        t.Add("mmorpg_profile_reset", (i, a) =>
        {
            LoopProfiler.Reset();
            return new LpcInt(1);
        });
        t.Add("mmorpg_profile_set_enabled", (i, a) =>
        {
            if (a.Length > 0) LoopProfiler.Enabled = Values.ToLong(a[0]) != 0;
            return new LpcInt(LoopProfiler.Enabled ? 1 : 0);
        });
    }

    static LpcMapping StatMap(LoopProfiler.Stat s)
    {
        var m = new LpcMapping();
        long count = s?.Count ?? 0;
        long total = s?.TotalUs ?? 0;
        m[new LpcString("count")] = new LpcInt(count);
        m[new LpcString("total_us")] = new LpcInt(total);
        m[new LpcString("avg_us")] = new LpcInt(count > 0 ? total / count : 0);
        m[new LpcString("max_us")] = new LpcInt(s?.MaxUs ?? 0);
        var buckets = new LpcValue[6];
        for (int k = 0; k < 6; k++)
            buckets[k] = new LpcInt(s?.Buckets[k] ?? 0);
        m[new LpcString("buckets")] = new LpcArray(buckets);
        return m;
    }
}
