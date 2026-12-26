# ModernUO 對照評估（繁中）

> 對象：https://github.com/modernuo/ModernUO（HEAD `441a8cd`，
> 2026-12-23 只讀 clone 評估）。授權 **GPL-3.0**：只學架構
> 形狀，不複製程式碼；若未來引用須走 GPL 義務。
> 背景：UO 是最早一批 MMORPG（1997），RunUO（C#）社群
> 模擬器延續至今，ModernUO 是其現代化後繼（.NET、跨平台、
> 高效能著稱），仍高頻更新。

## 架構盤點

- **分層**：`Projects/Server`（引擎：Network/Maps/Mobiles/
  Items/Timer/Serialization/Regions/Events）與
  `Projects/UOContent`（內容）嚴格分離——與我們 driver/mudlib
  分工同形，方向互證。內容是 C# 編譯進 server（無腳本層，
  熱改需重編），這點我們 LPC reload 較靈活。
- **世界存檔/序列化**：source generator 產生 Serialize/
  Deserialize（`[SerializationGenerator(version)]` +
  `[SerializableField(n)]` 欄位編號、版本遷移
  Migrations/、`[AfterDeserialization]` 重建 timer 等
  非序列化狀態）。全世界物件圖二進位快照、背景執行緒寫檔
  （SerializationThreadWorker）、chunk 分段。存檔凍結主迴圈
  最多約 10 秒（大 shard），以 5 分鐘 wall-clock grid 排程。
- **Timer/事件**：8ms timer wheel（分層環、pool、執行
  token 可取消）跑遊戲 tick；另有 EventScheduler
  wall-clock 日曆排程（PriorityQueue、時區/DST、錯過
  grace 1 分鐘、停機錯過由內容處理）——雙時鐘分工清楚。
- **網路層**：NetState 連線狀態機、封包 handler 表、
  加密、壓縮、IP rate limit、連線數上限設定（最新 commit
  正是登入前連線限制）、movement throttle。
- **效能設計**：物件 pool、Buffers 零拷貝、TileMatrix
  地圖格、Regions 區域系統、事件迴圈 profiler
  （EventLoopProfiler 量 wheel slice）、GC 專區。

## 與我們 driver 對照

| 面向 | ModernUO | NeolithSharp |
|---|---|---|
| 語言/內容 | C# 引擎 + C# 內容編譯 | C# driver + LPC lib 熱 reload |
| 存檔 | 全圖二進位快照+版本遷移 | journal+增量 snapshot（崩潰回復較強，遷移較弱） |
| Timer | 8ms wheel + 日曆排程雙軌 | event loop callout + npc timer；無日曆排程 |
| 網路 | 連線限制/rate limit/throttle | max_connections/idle timeout 已有；無 per-IP rate |
| 空間 | TileMatrix+Regions | uniform grid AOI（同量級） |
| 序列化版本 | 欄位編號+generator+migration | save 格式 FluffOS 相容；欄位版本靠 LPC 自理 |

## 值得借（依序）

1. **序列化欄位版本形狀**：save 資料加版本號與欄位編號
   遷移表，舊存檔升級不靠猜——我們 journal store 可加
   schema version + LPC migration 回呼（下一批候選）。
2. **日曆排程**：EventScheduler 形狀（每日重置/節慶/
   城戰時段）以 LPC daemon + PriorityQueue 形狀落地，
   錯過 grace 語意照抄形狀。
3. **per-IP rate limit + 登入前連線限制**：transport
   通用選項（LPC 設定），防連線洪水。
4. **事件迴圈 profiler**：tick slice 量測進 @指令/
   dump_defaults，效能問題可觀測。
5. **AfterDeserialization 形狀**：物件載入後重建
   timer/狀態的標準 apply，我們 preload/heart_beat
   已有雛形，文件化成慣例。

## 不借

- C# 內容編譯式開發（失去 LPC 熱改與新手門檻優勢）。
- 全圖快照凍結存檔（journal 增量已較好）。
- UO 專屬系統（gump/targeting/context menu 形狀可
  參考 UI，不搬語意）。
- GPL 程式碼直接引用。

## 本批落地

- 連線上限我們已有（`max_connections` LPC 選項）；
  本批只做評估文件，序列化版本/日曆排程/per-IP
  rate 列下一批候選（誠實標記未實作）。

## 借鑒落地批（2026-12-23 深夜）

四項全落地（只學形狀，未複製 GPL 程式碼）：

1. **序列化版本 + migration 鏈**（StoreEfuns）：open options
   `version` + `migrations`（int 來源版本 -> LPC function，
   簽名 mapping fn(mapping all, int from)）；snapshot 新表頭
   MSN2 / journal op=3 marker 存版本，舊格式 = 版本 0；
   磁碟 < 宣告自動依序遷移並落盤（只跑一次）、缺步或回傳
   非 mapping 明確 throw 且檔案不動、磁碟 > 宣告明確拒絕；
   `mmorpg_store_version` / `mmorpg_store_set_version`
   （只准升版）/ info 版本欄位。未宣告 version 行為不變。
2. **日曆排程** `mudlib/adm/daemons/scheduler_d.lpc`：
   register_daily/weekly/at、grace_sec 寬限、missed
   skip/run 補跑形狀、last_run 持久化還原介面、固定時區
   偏移（DST 誠實缺口，台灣無 DST）。
3. **per-IP rate limit**（TransportEfuns，預設全關、LPC
   設定）：listen options / `mmorpg_listener_set_rate`，
   ip_max_connections、連線/封包速率窗、drop|disconnect
   動作、listener_info 計數。
4. **事件迴圈 profiler**（LoopProfiler + ProfilerEfuns）：
   tick/封包處理耗時統計，`mmorpg_profile` /
   `mmorpg_profile_reset` / `mmorpg_profile_set_enabled`
   LPC 讀取面，輕量預設低開銷。
