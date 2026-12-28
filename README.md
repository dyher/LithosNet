# LithosNet

**用 C# 寫的跨平台 MUD / MMORPG driver：LPC 寫世界，原生引擎扛效能，手機也能開 server。**

LithosNet 以 Neolith 為地基、全面對齊 FluffOS 的 LPC 語意與 efun 面，用 C# 復刻並往上長出 MMORPG 需要的通用引擎層——空間索引、AOI、尋路、封包協定引擎、持久化——全部下沉 driver 原生實現，遊戲邏輯用 LPC 寫。換一個遊戲，換一份 mudlib，不換引擎。

> 初心很簡單：讓停服的老遊戲有機會活過來，也讓想做自己 MMORPG 的人，不必從引擎開始重寫。

## 圖標

主圖標是復古小電腦＋藍綠地球，致敬 MudOS／Fusion 那顆縮到狀態列的小地球：小電腦是 driver，地球是它承載的世界。各平台版在旁邊加上平台吉祥物，執行檔與打包隨平台帶對應圖標（`assets/icons/`，PNG 16–512 與 Windows `.ico` 多尺寸內嵌）。

| 主圖標 | Windows | Linux | Android | macOS |
|---|---|---|---|---|
| ![主圖標](assets/icons/main-128.png) | ![Windows](assets/icons/windows-128.png) | ![Linux](assets/icons/linux-128.png) | ![Android](assets/icons/android-128.png) | ![macOS](assets/icons/macos-128.png) |

> 平台吉祥物（企鵝、機器人、四色窗格、蘋果）為各平台商標，僅作平台標示用途，非官方認證或背書。

## 名稱與演進

LithosNet 最早是手機 Linux 容器 + 人肉貼上測試做的 Neolith 1:1 復刻（P43、119 green）。本 repo 是它的繼承者：同一條路線、同一位作者，driver 已全面超越舊版，舊 LithosNet 就此棄置封存，名稱由新 driver 繼承。開發期間的內部代號為 NeolithSharp，文件與程式識別字中仍可見此名。

## 為什麼是 driver + LPC

- **內容改得快**：玩法、NPC、任務、商店都在 LPC，改完重載，不必重新編譯整個 server。
- **效能不拖垮**：吃效能的邏輯（AOI/視野、A* 尋路、空間索引、大量實體 tick、封包加解密與組拆）是 driver 原生 efun，LPC 只做設定與呼叫。
- **協定不寫死**：driver 只提供通用協定引擎（schema、framing、crypto 管線、legacy 框架），遊戲專屬封包表在 LPC 定義。同一套引擎已吃下 RO 真 client 協定與 2000 年代老遊戲的自訂加密框架。
- **資源不用放棄**：rAthena / Hercules / auriga 的 db、npc 資源可直接匯入，欄位對映是 LPC 設定。既有積累是過渡橋，不是要你重學一套。

## 功能一覽

### Driver 核心
- LPC 編譯器 + VM：對齊 FluffOS 語意（undefined、closure、class、async/promise、hooks 等），官方 testsuite 驗收（見下方數字）。
- telnet（含 IAC 協商、密碼 no-echo、UTF-8 中文組裝）、WebSocket、HTTP 靜態服務、二進位封包 listener，共用同一 session 抽象。
- MMORPG efun：uniform grid 空間索引、AOI、A*、LOS、entity 批次 tick、worker pool 純計算卸載、封包 coalescing、廣播 encode-once。
- 持久化：save/restore（FluffOS 格式）、SQLite（db_* efun）、journal + snapshot 崩潰回復。
- 安全上限：eval cost、call depth、per-IP rate limit，LPC 程式跑不垮 driver。

### 跨平台（原生，不靠 Termux）
| 平台 | 形狀 |
|---|---|
| Android arm64 / x64 | APK，前景服務原生跑 driver，可指定 mudlib 資料夾與 config |
| Windows x64 / arm64 | self-contained single-file + 托盤 GUI（指定 mudlib/config、啟動/停止/重開） |
| Linux x64 / arm64 | self-contained single-file（需系統 libicu） |

### 內建 mudlib（RO 形狀，ES2 扁平佈局）
- Login / Char / Map 三伺服器同 driver，`NEOLITH_PROTOCOL=ro` 對齊真 RO client 協定（packetver 預設 20211103），demo 自有協定可切換。
- 112 職業、特性素質、技能/任務/組隊/公會/倉庫/交易/露天/郵件/拍賣/寵物/城戰，封包族逐族對齊 rAthena 形狀。
- www 頁遊：driver 內嵌 HTTP + WebSocket，開瀏覽器即玩；內建 roBrowser wsProxy（白名單形狀，非 open proxy）。
- 倍率與旋鈕走 conf/import 差分檔，升級不衝突；新手範例庫在 `mudlib/examples/`。

### Examples：換 lib 換遊戲
- `examples/ao-lib` — 2003 年台灣 MMORPG 的 LPC 重寫範例：登入/選角/進圖/戰鬥/商店/NPC 事件鏈/www 頁遊，SQLite 帳號。
- `examples/shenjian-lib` — 武俠 MMORPG 範例：天命、25 技能格、三陣營、戰鬥商店/www 頁遊。
- `examples/robrowser` — roBrowserLegacy 免設定範本。

兩個 example 證明同一件事：driver 地基打好之後，新遊戲是對映與內容工作，不是引擎重寫。

## 快速開始

### 用現成包（推薦）
到 Releases 下載對應平台的包，解壓後：

```bash
# Linux / Windows（在解壓目錄）
./neolith-sharp -f mudlib/config.mmorpg
# login 16900 / char 16121 / map 15121
# 瀏覽器開 http://127.0.0.1:18080/ 玩 www 版
```

Android：安裝 APK（arm64 適合絕大多數手機），開 App 按「啟動伺服器」。mudlib 首次啟動解壓到 `Documents/NeolithSharp/mudlib（App 內部目錄名沿用舊名）`，可直接改；也可指定自己的 mudlib 資料夾與 config。

示範帳號 `hero` / `secret`（GM 等級，**正式營運前務必移除或改密碼**）。

第一次開服的完整步驟（改倍率、加 NPC、匯入 rAthena 資源）見 `docs/第一次開服.md`。

### 從源碼編譯
需求：.NET SDK 8.0；Android 另需 android workload、JDK 17、Android SDK（platform 34 + build-tools 34）。

```bash
tools/build_all.sh                # 五平台打包到 dist/pkg/
tools/build_all.sh --skip-android # 只編桌面
```

詳見 `BUILD.md`。

### 跑測試
```bash
./neolith-sharp --test tests   # 自帶 LPC 測試（mudlib 目錄下）
```

Windows 真機驗證走 GitHub Actions（`.github/workflows/windows.yml`）：
windows-latest runner 上 build win-x64、跑自帶測試、smoke 起 driver
驗 telnet 登入與 WebSocket 8888 標記幀（`tools/windows_smoke.py`，
含 `connect(port)` 依 port 分派表現模式）。

## 驗收數字（誠實版）

- 自帶測試：**43 檔、6,950 項檢查全過**（helpers 跳過 3 檔，分母已扣除）。
- FluffOS 官方 testsuite：efuns 508/508 檔（12,055 檢查，唯一失敗檢查為雲端環境禁 UDP）、operators 28/28、crasher 44/44、std 27/27、applies 2/2；compiler 84/107（其餘為 `fail/` 預期失敗 fixture，正確報錯才算過）。
- rAthena 對齊審計（真樹/真表分母、可重跑 `tools/compat_audit.py`）：npc 指令加權覆蓋 99.96%、bonus 加權認識 97.5%、SC 加權真結算 75.0%（剩餘多為視覺特效與技能名假陽性，不灌水）。
- 官方 rAthena npc 整樹載入開機：1,138 檔、解析率 99.97%。

## 誠實保留

- 真 RO client / 真 roBrowser + 真 GRF 的完整實機驗證仍在進行；協定以模擬 client e2e 全流程驗證為準，欄位佈局有推斷成分處已在文件標明。
- Windows x64 driver 由 CI 在 windows-latest 真機驗證（build＋自帶測試＋smoke）；Windows GUI、Windows/Linux arm64 仍未經實機驗證；APK 為 debug 簽名，正式分發請自備 keystore 重簽。
- wss/TLS 需反向代理；GRF/SPR-ACT 等原廠資源需自備，本 repo 不附。
- 公式多為 rAthena 形狀近似並逐項校準中；地圖為程式生成骨架地形，非原廠 GAT。
- examples 內的遊戲資料與美術資產來源見 `NOTICE.md` 的權利聲明——它們不在本專案授權範圍內。

## 架構原則

1. **driver 通用、遊戲差異在 LPC**：不把單一遊戲的邏輯寫死進 driver，也不退回純 LPC 逐 byte 處理拖垮效能。
2. **先驗證再擴張**：每批工作以 testsuite 與 e2e 數字驗收，誠實區分已驗證與未驗證。
3. **繁體中文**：內容、註解、文件以繁體中文為主；程式識別字英文，第三方原文欄位保留相容、顯示層繁中。
4. **借機制不借形狀**：參考 Skynet / ManaServ / DGD 等設計思想，自行實作，不複製受限制的源碼。

深入文件：`ARCHITECTURE.md`、`MMORPG.md`、`docs/協定對齊.md`、`docs/頁遊與roBrowser.md`、`docs/GUI與Android開服.md`。

## 致謝／血統

LithosNet 不是從零發明的，它站在兩個開源 driver 的肩膀上：

- **[Neolith](https://github.com/taedlar/neolith)**（作者安息特尼爾 taedlar）：MudOS v22pre5 的 fork、ES2（Eastern Stories 2）的 driver。LithosNet 以 Neolith 為地基，用 C# 復刻其架構與語意，再往跨平台與 MMORPG 引擎層演進。名稱裡的 Lithos（石）也來自 Neolith。
- **[FluffOS](https://github.com/fluffos/fluffos)**：持續維護的 MudOS 後繼 driver。LithosNet 全面對齊 FluffOS 的 LPC 語意與 efun 面，並以其官方 testsuite 作為驗收基準，讓既有 mudlib 與知識能直接沿用。

沒有這兩個專案的開源，就沒有 LithosNet——復刻的前提，是前人願意把源碼攤開。謹此致謝，也希望這份地基能繼續傳下去。

## 參與與支援

這是個人長期專案，成品放在這裡，有心的人歡迎 fork 改進、送 PR。Issue 會看，但**不保證回覆時效、不包售後、不提供一對一架站教學**——文件與範例已經盡量寫到照著做就能跑。提 bug 時附上 log、config 與重現步驟，會大幅提高被修好的機會。

## 授權

本專案自寫程式碼採 MIT 授權，見 `LICENSE`。第三方資源與 examples 資產的權利聲明見 `NOTICE.md`——examples 資產不在 MIT 授權範圍內。

## 遊戲專案

各遊戲為單獨專案，引用本 driver 地基，README 互相備註連結：

- RO mudlib：內建於本 repo `mudlib/`
- AO 幻境奇緣：`examples/ao-lib/`（之後拆獨立專案）
- 神劍 Online：`examples/shenjian-lib/`（之後拆獨立專案）
- 末日聖戰／末日大逃殺：盤點中
