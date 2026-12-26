# NeolithSharp 架構與路線圖

目標：復刻 Neolith、全面對齊 FluffOS 的跨平台 MUD driver，
之後演進為 MMORPG driver（第一個 server 仿 rAthena）。
全平台：Windows / Linux / macOS / Android / iOS / WebAssembly。

## 現況（2026-12-21 盤點後）
- 單一 .NET 8 exe 專案，8,598 行 C#：Core（值系統）/ Lpc（Lexer、
  Preprocessor、Parser、Compiler、Interpreter）/ Driver（物件管理、
  事件迴圈、session、config）/ Efuns（分類註冊）。
- 自帶 LPC 測試 114/114 通過。
- FluffOS testsuite 通過率（檔案數，fail/ 為預期失敗檔，僅供趨勢）：
  efuns 367/515（failed checks 降至 34）、operators 18/28、crasher 36/46、std 15/27、
  compiler 36/169（修復遞迴崩潰後可完整跑完）、applies 0/2。
- efun 註冊 262 個，對照 FluffOS 文件 463 個，名義覆蓋約 48%，
  其中約 95 處為回傳 0 的空殼。

## 架構優化（依優先序）
1. **拆專案邊界**（全平台與 MMORPG 的前提）：
   - `Neolith.Core`：值系統 + LPC 編譯/VM，零 I/O、零 socket，
     可被任何宿主引用（桌面、手機、WASM、Unity/Godot）。
   - `Neolith.Driver`：物件管理、排程、master/simul_efun apply。
   - `Neolith.Efuns.*`：依 FluffOS packages 切分（core/string/array/
     mapping/file/db/crypto/socket…），宿主可裁剪。
   - `Neolith.Transport.*`：telnet / WebSocket / 二進位封包（MMORPG）
     共用同一 session 抽象，換協定不換世界邏輯。
   - `Neolith.Host.*`：console / Android / iOS / WASM 各自的入口與
     檔案系統、log、生命週期適配。
2. **確定性與安全上限**：eval cost、call depth、遞迴深度、macro 深度
   全部有上限且回報乾淨錯誤（已開始：parser/compiler/preprocessor
   深度帽 + 大 stack 入口）。MMORPG 化後這是防外掛/防崩潰的底線。
3. **值系統對齊**：undefined 已獨立成型；下一步 buffer、class、
   function 的語意逐項用 testsuite 驗收，不要憑印象寫。
4. **排程模型**：heart_beat / call_out 統一進 tick 迴圈，
   MMORPG 的地圖 tick、AOI 同步共用同一排程器；先單執行緒
   確定性，效能瓶頸出現再分區（zone）多執行緒。
5. **持久化抽象**：save_object / db efun 背後抽介面
   （檔案 / SQLite / 宿主提供），手機與 WASM 才能落地。
6. **編碼**：內部 UTF-8 byte string 已是正確方向；GBK/Big5 mudlib
   在載入層轉換，不污染核心。

## 全平台策略
- .NET 8/9 多目標：桌面與伺服器用 self-contained single-file；
  Android/iOS 用 .NET for Android/iOS 引用 Core+Driver 函式庫；
  Web 用 Blazor WASM（mudlib 打包進虛擬檔案系統）。
- 避免平台專屬 API 進 Core；檔案、socket、時間、隨機數全部經介面注入。
- Native AOT 需先清掉反射與動態載入相依，列為後期選項。

## 路線圖（每步以 testsuite 通過率驗收）
- M1 穩定性：testsuite 全批跑完不崩潰、不 hang（進行中）。
- M2 compiler/operators 對齊：通過率過半，fail/ 預期失敗正確報錯。
- M3 efun 補完：空殼清單逐批實作，efuns 通過率 80%+。
- M4 真 mudlib 開機：選一個中文 mudlib 登入、走動、戰鬥。
- M5 MMORPG 層：二進位 Transport + Login/Char/Map 模組
  （承接 CSharpMudOS 的成果，不重寫）。
- M6 全平台打包：桌面 single-file、Android APK、WASM demo。

## MMORPG 化原則（2026-12-21 使用者定調）
順序不可跳：**先完整復刻 FluffOS → 測試沒問題 → 才優化到
MMORPG server 級架構 → 加 MMORPG efun**。目標是讓開發者用 LPC
仿其他 MMORPG server（如用 LPC 寫仿 rAthena 的 RO server）：
1. **效能下沉**：LPC 實現很吃效能的邏輯（AOI/視野、尋路、碰撞、
   大量實體 tick、空間索引、戰鬥公式批次計算）全下沉到 driver
   原生實現，LPC 只透過 efun 調用，世界邏輯仍寫 LPC。
2. **封包 efun**：多數封包加解密方法/公式（XOR key stream、
   自訂 cipher、checksum、壓縮、封包組裝/拆解）做成 efun 供 LPC
   調用，換遊戲協定只換 LPC 層的封包定義，不改 driver。
3. **efun 介面穩定**：MMORPG efun 是公開 API，命名與參數語意
   一旦發布不輕易改；driver 內部優化不影響 LPC 程式。

## 工作規矩（防重演燒額度）
小任務、停止條件、每步 git commit、里程碑 zip 雙備份、
先盤點再動手、reference 大 repo 只查需要的檔案不整包讀。

## 效能架構（2026-12-22）

借 Skynet actor / ManaServ event / DGD 持久化的機制、不借形狀，
詳見 MMORPG.md「效能架構」章節與 tools/bench/BENCH.md 基準：
單 event loop 統一 I/O+timer+tick、原生 entity 批次 tick、worker
pool 純計算卸載（結果回主迴圈）、封包 coalescing、journal +
增量 snapshot 持久化。分片路線：單 process → 多 process 分圖
（狀態有主、協定引擎傳訊息）→ 需要時才加服務註冊。
