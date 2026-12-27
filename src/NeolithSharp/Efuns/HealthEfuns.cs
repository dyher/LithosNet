using NeolithSharp.Core;
using NeolithSharp.Lpc;

namespace NeolithSharp.Driver.Efuns;

/// <summary>
/// 健康探針的 LPC 讀取面（量測本體見 Driver/HealthMonitor）：
///   mmorpg_health() -> ([
///       "state": "booting"/"running"/"watchdog-shutdown",
///       "uptime_sec":, "loop_age_ms":, "probe_count":,
///       "soft_stalls":, "strikes":, "barrier": 0/1,
///       "self_check": ([ 項目: 結果, ... ]) ])
/// 用途：@指令/GM 面板/外部監控讀取；告警與重啟策略是 LPC/監督者的事。
/// </summary>
public static class HealthEfuns
{
    public static void Register(EfunTable t)
    {
        t.Add("mmorpg_health", (i, a) =>
        {
            var m = new LpcMapping();
            m[new LpcString("state")] = new LpcString(HealthMonitor.State);
            m[new LpcString("uptime_sec")] = new LpcInt(HealthMonitor.UptimeSeconds);
            m[new LpcString("loop_age_ms")] = new LpcInt(HealthMonitor.LoopAgeMillis);
            m[new LpcString("probe_count")] = new LpcInt(HealthMonitor.ProbeCount);
            m[new LpcString("soft_stalls")] = new LpcInt(HealthMonitor.SoftStalls);
            m[new LpcString("strikes")] = new LpcInt(HealthMonitor.Strikes);
            m[new LpcString("barrier")] = new LpcInt(HealthMonitor.ShutdownBarrierTripped ? 1 : 0);
            var sc = new LpcMapping();
            foreach (var (k, v) in HealthMonitor.SelfCheck)
                sc[new LpcString(k)] = new LpcString(v);
            m[new LpcString("self_check")] = sc;
            return m;
        });
    }
}
