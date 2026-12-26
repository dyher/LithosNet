using System.Diagnostics;

namespace NeolithSharp.Driver;

/// <summary>
/// 事件迴圈 profiler（ModernUO EventLoopProfiler 形狀借鑒，只學形狀）：
/// driver 原生量測 event loop 各階段與封包處理耗時，LPC 以
/// mmorpg_profile() 讀取。設計原則：輕量、低開銷——每階段只取兩次
/// Stopwatch timestamp（約數十 ns），統計只累加 count/total/max 與
/// 固定 6 格 histogram，不保存逐筆樣本、不配置記憶體。可用
/// mmorpg_profile_set_enabled(0) 完全關閉（量測點只剩一個 bool 檢查）。
///
/// 類別（category）：
///   tick      整個 RunOnce 一輪
///   poll      網路/transport/mmorpg tick/worker 輪詢階段
///   callout   到期 call_out 執行階段
///   heartbeat heart_beat 階段
///   flush     coalesce 輸出 flush 階段
///   packet    單一封包 handler 處理（poll 的子集，transport 計入）
/// 未知類別自動建立（上限保護，避免 LPC 亂傳字串灌爆）。
/// </summary>
public static class LoopProfiler
{
    public sealed class Stat
    {
        public long Count;
        public long TotalUs;
        public long MaxUs;
        // histogram 界線（us）：<100, <1000, <5000, <20000, <50000, >=50000
        public readonly long[] Buckets = new long[6];
    }

    static readonly Dictionary<string, Stat> Stats = new(StringComparer.Ordinal);
    static readonly object Lock = new();
    const int MaxCategories = 32;

    public static bool Enabled = true;

    /// <summary>量測起點；關閉時回 0，Record 直接跳過。</summary>
    public static long Start() => Enabled ? Stopwatch.GetTimestamp() : 0;

    /// <summary>記錄一段耗時（start 為 Start() 回傳值）。</summary>
    public static void Record(string category, long start)
    {
        if (start == 0 || !Enabled) return;
        long us = (Stopwatch.GetTimestamp() - start) * 1_000_000L
                  / Stopwatch.Frequency;
        if (us < 0) us = 0;
        lock (Lock)
        {
            if (!Stats.TryGetValue(category, out var s))
            {
                if (Stats.Count >= MaxCategories) return;
                s = new Stat();
                Stats[category] = s;
            }
            s.Count++;
            s.TotalUs += us;
            if (us > s.MaxUs) s.MaxUs = us;
            int b = us < 100 ? 0 : us < 1000 ? 1 : us < 5000 ? 2
                  : us < 20000 ? 3 : us < 50000 ? 4 : 5;
            s.Buckets[b]++;
        }
    }

    public static void Reset()
    {
        lock (Lock) Stats.Clear();
    }

    /// <summary>快照（複製，避免 LPC 讀取時與量測互踩）。</summary>
    public static Dictionary<string, Stat> Snapshot()
    {
        lock (Lock)
        {
            var copy = new Dictionary<string, Stat>(StringComparer.Ordinal);
            foreach (var (k, s) in Stats)
            {
                var c = new Stat { Count = s.Count, TotalUs = s.TotalUs, MaxUs = s.MaxUs };
                Array.Copy(s.Buckets, c.Buckets, 6);
                copy[k] = c;
            }
            return copy;
        }
    }
}
