namespace NeolithSharp.Driver;

/// <summary>
/// 健康探針 + watchdog（借 xd runboot 監督者形狀，自行實作）：
/// 主迴圈每圈 Beat() 更新心跳時間戳，探針執行緒每
/// "health probe interval" 秒檢查迴圈年齡。
/// - 軟故障：年齡超過探針間隔 2 倍，記一次 stall 並 log（同段只記一次）。
/// - 硬故障：年齡超過 "watchdog stall seconds" 連續
///   "watchdog strikes" 次探針，觸發安全停機屏障：先要求主迴圈
///   乾淨停機（RunServer 退出路徑呼叫 master->shutdown 存檔），
///   若主迴圈在 "watchdog grace seconds" 內仍未回應（LPC 真卡死，
///   存檔屏障無法執行），log 後以 exit code 70 結束 process，
///   交外部監督者（systemd/Docker/啟動器）重啟。
/// 探針只讀時間戳與旗標，不碰 LPC 狀態（單執行緒語意不破）。
/// </summary>
public static class HealthMonitor
{
    public static long BootMillis = Environment.TickCount64;
    public static long LastLoopMillis = Environment.TickCount64;
    public static long ProbeCount;
    public static long SoftStalls;
    public static int Strikes;
    public static bool ShutdownBarrierTripped;
    public static string State = "booting";
    public static string CurrentPhase = "boot";
    public static string PhaseDetail = "";
    public static long PhaseStartMillis = Environment.TickCount64;
    public static Dictionary<string, string> SelfCheck = new();

    static bool _inSoftStall;
    static long _barrierMillis;

    public static void Reset()
    {
        BootMillis = Environment.TickCount64;
        LastLoopMillis = BootMillis;
        ProbeCount = 0; SoftStalls = 0; Strikes = 0;
        ShutdownBarrierTripped = false; _inSoftStall = false;
        State = "booting"; SelfCheck = new Dictionary<string, string>();
        CurrentPhase = "boot"; PhaseDetail = ""; PhaseStartMillis = BootMillis;
    }

    /// <summary>主迴圈心跳：每圈呼叫，成本一次時間戳寫入。</summary>
    public static void Beat() => LastLoopMillis = Environment.TickCount64;

    /// <summary>記錄主迴圈目前階段，供探針在軟故障時印出卡點。
    /// 跨執行緒無法安全抓主執行緒堆疊，階段+明細是可攜的等價證據。</summary>
    public static void SetPhase(string phase, string detail = "")
    {
        CurrentPhase = phase; PhaseDetail = detail ?? "";
        PhaseStartMillis = Environment.TickCount64;
    }

    public static long LoopAgeMillis => Math.Max(0, Environment.TickCount64 - LastLoopMillis);
    public static long UptimeSeconds => Math.Max(0, (Environment.TickCount64 - BootMillis) / 1000);

    /// <summary>啟動探針執行緒（僅 server 模式；interval &lt;= 0 停用）。</summary>
    public static void StartProbe(Config config, Action<string> log, Action requestShutdown)
    {
        int interval = config.HealthProbeInterval;
        if (interval <= 0) { State = "running(no-probe)"; return; }
        State = "running";
        Beat();
        var th = new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(interval * 1000);
                ProbeCount++;
                long ageSec = LoopAgeMillis / 1000;
                if (ShutdownBarrierTripped)
                {
                    if (ageSec < config.WatchdogStallSeconds) continue; // 迴圈活了，停機路徑接手
                    if (Environment.TickCount64 - _barrierMillis >= config.WatchdogGraceSeconds * 1000L)
                    {
                        log("[watchdog] 主迴圈在寬限期內未回應，存檔屏障無法執行，"
                            + "以 exit code 70 結束，交外部監督者重啟");
                        Environment.Exit(70);
                    }
                    continue;
                }
                if (config.WatchdogStallSeconds > 0 && ageSec >= config.WatchdogStallSeconds)
                {
                    Strikes++;
                    log("[watchdog] 主迴圈已 " + ageSec + " 秒無心跳（第 " + Strikes
                        + "/" + config.WatchdogStrikes + " 擊）");
                    if (Strikes >= Math.Max(1, config.WatchdogStrikes))
                    {
                        ShutdownBarrierTripped = true;
                        State = "watchdog-shutdown";
                        _barrierMillis = Environment.TickCount64;
                        log("[watchdog] 觸發安全停機屏障：要求主迴圈乾淨停機存檔，寬限 "
                            + config.WatchdogGraceSeconds + " 秒");
                        requestShutdown();
                    }
                    continue;
                }
                Strikes = 0;
                if (ageSec >= interval * 2)
                {
                    if (!_inSoftStall)
                    {
                        _inSoftStall = true; SoftStalls++;
                        long phaseAge = Math.Max(0,
                            (Environment.TickCount64 - PhaseStartMillis) / 1000);
                        log("[health] 軟故障：主迴圈 " + ageSec + " 秒無心跳（探針間隔 "
                            + interval + " 秒）phase=" + CurrentPhase
                            + " phase_age=" + phaseAge + "s"
                            + (PhaseDetail.Length > 0 ? " detail=" + PhaseDetail : ""));
                    }
                }
                else _inSoftStall = false;
            }
        }) { IsBackground = true, Name = "neolith-health-probe" };
        th.Start();
    }
}
