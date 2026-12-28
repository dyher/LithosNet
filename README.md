# LithosNet

**用 C# 寫的跨平台 MUD / MMORPG driver：LPC 寫世界，原生引擎扛效能，手機也能開 server。**

LithosNet 以 Neolith 為地基、全面對齊 FluffOS 的 LPC 語意與 efun 面，用 C# 復刻並往上長出 MMORPG 需要的通用引擎層——空間索引、AOI、尋路、封包協定引擎、持久化——全部下沉 driver 原生實現，遊戲邏輯用 LPC 寫。換一個遊戲，換一份 mudlib，不換引擎。

> 初心很簡單：讓停服的老遊戲有機會活過來，也讓想做自己 MMORPG 的人，不必從引擎開始重寫。
>
> 本倉庫只介紹 driver 本身。各遊戲內容在各自的 lib 倉庫，見下方「範例 lib」連結，不與 driver 捆綁。

## 圖標

主圖標是復古小電腦＋藍綠地球，致敬 MudOS／Fusion 那顆縮到狀態列的小地球：小電腦是 driver，地球是它承載的世界。各平台版在旁邊加上平台吉祥物，執行檔與打包隨平台帶對應圖標（`assets/icons/`，PNG 16–512 與 Windows `.ico` 多尺寸內嵌）。

| 主圖標 | Windows | Linux | Android | macOS |
|---|---|---|---|---|
| ![主圖標](assets/icons/main-128.png) | ![Windows](assets/icons/windows-128.png) | ![Linux](assets/icons/linux-128.png) | ![Android](assets/icons/android-128.png) | ![macOS](assets/icons/macos-128.png) |

> 平台吉祥物（企鵝、機器人、四色窗格、蘋果）為各平台商標，僅作平台標示用途，非官方認證或背書。

## 名稱與演進

LithosNet 最早是手機 Linux 容器 + 人肉貼上測試做的 Neolith 1:1 復刻。本 repo 是它的繼承者：同一條路線、同一位作者，driver 已全面超越舊版，舊 LithosNet 就此棄置封存，名稱由新 driver 繼承。開發期間的內部代號為 NeolithSharp，文件與程式識別字中仍可見此名。名稱裡的 Lithos（石）來自 Neolith（地基）。

## 為什麼是 driver + LPC

- **內容改得快**：玩法、NPC、任務、商店都在 LPC，改完重載，不必重新編譯整個 server。
- **效能不拖垮**：吃效能的邏輯（AOI/視野、A* 尋路、空間索引、大量實體 tick、封包加解密與組拆）是 driver 原生 efun，LPC 只做設定與呼叫。
- **協定不寫死**：driver 只提供通用協定引擎（schema、framing、crypto 管線、legacy 框架），遊戲專屬封包表在 LPC 定義。
- **資源不用放棄**：既有 mudlib 與遊戲資源可匯入，欄位對映是 LPC 設定。既有積累是過渡橋，不是要你重學一套。

## 功能一覽

### Driver 核心
- LPC 編譯器 + VM：對齊 FluffOS 語意（undefined、closure、class、async/promise、hooks 等），官方 testsuite 驗收（見下方數字）。
- telnet（含 IAC 協商、密碼 no-echo、UTF-8 中文組裝）、WebSocket、HTTP 靜態服務、二進位封包 listener，共用同一 session 抽象；`connect(port)` 可依連入 port 分派表現模式（同一 lib、不同 port 不同表現）。
- MMORPG efun：uniform grid 空間索引、AOI、A*、LOS、entity 批次 tick、worker pool 純計算卸載、封包 coalescing、廣播 encode-once。
- 持久化：save/restore（FluffOS 格式）、SQLite（db_* efun）、journal + snapshot 崩潰回復。
- 安全上限：eval cost、call depth、per-IP rate limit，LPC 程式跑不垮 driver。
- 健康探針與 watchdog 安全停機、開機自檢、efun `mmorpg_health()`（見 `docs/健康探針與watchdog.md`）。

### 跨平台（原生，不靠 Termux）
| 平台 | 形狀 |
|---|---|
| Android arm64 / x64 | APK，前景服務原生跑 driver，可指定 mudlib 資料夾與 config |
| Windows x64 / arm64 | self-contained single-file + 托盤 GUI（指定 mudlib/config、啟動/停止/重開） |
| Linux x64 / arm64 | self-contained single-file（需系統 libicu） |
| macOS | self-contained 二進制 |
| iOS | client-only（平台政策不適合架站；用瀏覽器連 www 即可） |

Release 只放純 driver 跨平台二進制；各遊戲即玩包（lib＋driver）放在各 lib 倉庫的 Release，形狀見 `docs/lib-Release即玩包規範.md`。

## 快速開始

### 用現成包
到 Releases 下載對應平台的 driver 包，準備一份 mudlib（自己的、範例 lib、或既有 ES2 形狀 lib），指定 config 啟動：

```bash
./neolith-sharp -f <mudlib目錄>/config
```

桌面 GUI：開啟後指定 mudlib 資料夾與 config，按啟動，可縮到狀態列、可停止/重開。
Android：安裝 APK，開 App 指定 mudlib 資料夾與 config（或用內建範例），按「啟動伺服器」。

### 從源碼編譯
需求：.NET SDK 8.0；Android 另需 android workload、JDK 17、Android SDK（platform 34 + build-tools 34）。

```bash
tools/build_all.sh                # 多平台打包到 dist/pkg/
tools/build_all.sh --skip-android # 只編桌面
```

詳見 `BUILD.md`。

### 跑測試
```bash
./neolith-sharp --test tests   # 自帶 LPC 測試
```

Windows 真機驗證走 GitHub Actions（`.github/workflows/windows.yml`，公開倉庫免費）：windows-latest 上 build win-x64、跑自帶測試、smoke 起 driver 驗 telnet 登入與 WebSocket 標記幀。

## 驗收數字（誠實版）

- 自帶測試：**45 檔、6,984 項檢查全過**。
- FluffOS 官方 testsuite：efuns 508/508 檔、operators 28/28、crasher 44/44、std 27/27、applies 2/2；compiler 84/107（其餘為 `fail/` 預期失敗 fixture，正確報錯才算過）。
- ES2 真 lib 開機登入通；改 driver 後驗舊 lib 相容。

## 誠實保留

- Windows x64 driver 由 CI 在 windows-latest 真機驗證（build＋自帶測試＋smoke）；Windows GUI、Windows/Linux arm64 仍未經實機驗證；APK 為 debug 簽名，正式分發請自備 keystore 重簽。
- wss/TLS 需反向代理。
- 各遊戲 lib 的完成度與實機校準狀態見各 lib 倉庫，不在此宣稱。

## 架構原則

1. **driver 通用、遊戲差異在 LPC**：不把單一遊戲的邏輯寫死進 driver，也不退回純 LPC 逐 byte 處理拖垮效能。
2. **先驗證再擴張**：每批工作以 testsuite 與 e2e 數字驗收，誠實區分已驗證與未驗證。
3. **繁體中文**：內容、註解、文件以繁體中文為主；程式識別字英文，第三方原文欄位保留相容、顯示層繁中。
4. **借機制不借形狀**：參考 Skynet / ManaServ / DGD 等設計思想，自行實作，不複製受限制的源碼。

深入文件：`ARCHITECTURE.md`、`MMORPG.md`、`docs/`。

## 範例 lib（各自獨立倉庫）

- RO mudlib：https://github.com/dyher/mudlib_ro
- 人在江湖：https://github.com/dyher/renjianghu-lib
- AO 幻境奇緣：https://github.com/dyher/ao-lib
- 神劍 Online：https://github.com/dyher/shenjian-lib
- 末日聖戰：https://github.com/dyher/mori-lib
- 末日大逃殺：https://github.com/dyher/fho-lib

## 致謝／血統

LithosNet 不是從零發明的，它站在兩個開源 driver 的肩膀上：

- **[Neolith](https://github.com/taedlar/neolith)**（作者安息特尼爾 taedlar）：MudOS v22pre5 的 fork、ES2（Eastern Stories 2）的 driver。LithosNet 以 Neolith 為地基，用 C# 復刻其架構與語意，再往跨平台與 MMORPG 引擎層演進。
- **[FluffOS](https://github.com/fluffos/fluffos)**：持續維護的 MudOS 後繼 driver。LithosNet 全面對齊 FluffOS 的 LPC 語意與 efun 面，並以其官方 testsuite 作為驗收基準。

沒有這兩個專案的開源，就沒有 LithosNet——復刻的前提，是前人願意把源碼攤開。謹此致謝，也希望這份地基能繼續傳下去。

## 參與與支援

這是個人長期專案，成品放在這裡，有心的人歡迎 fork 改進、送 PR。Issue 會看，但**不保證回覆時效、不包售後、不提供一對一架站教學**——文件與範例已經盡量寫到照著做就能跑。提 bug 時附上 log、config 與重現步驟，會大幅提高被修好的機會。

## 授權

本專案自寫程式碼採 MIT 授權，見 `LICENSE`。第三方資源與範例資產的權利聲明見 `NOTICE.md`——範例資產不在 MIT 授權範圍內。
