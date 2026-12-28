# 變更紀錄

## v0.2.0（2026-12-28）

純 driver 跨平台二進制（win-x64／win-arm64／linux-x64／linux-arm64／osx-x64／osx-arm64），不再捆綁任何遊戲 lib；各遊戲 lib 於各自倉庫 Release 提供即玩包。

### 修復
- Windows 路徑斜線：路徑正規化統一處理反斜線，Windows 上測試與物件載入不再出現 `/\tests\...` 混合斜線找不到檔（Windows CI 首跑抓到）。
- `connect(port)`：連線物件正確取得 config 宣告的 port，master 可依 port 分派（多 port／轉譯層形狀的基礎）；舊 lib 無參 `connect()` 不受影響。

### 新增
- 健康探針與 watchdog 安全停機屏障、開機自檢（吸收 xd 設計形狀）；efun `mmorpg_health()`。
- 平台圖標：小電腦地球復古配色（致敬 MudOS），各平台版旁加吉祥物（Windows 窗格／Linux 企鵝／Android 機器人／macOS 蘋果）；Windows 執行檔與 GUI 托盤帶圖標，各平台包內含 icons/。
- Windows CI：GitHub Actions windows-latest 真機驗證（build win-x64＋自帶測試＋telnet／WebSocket smoke），推 driver 自動跑。

### 驗證
- 自帶測試 6,984 項全過；ES2 舊 lib 相容開機登入驗證通過。
- 誠實保留：macOS 包未實機、未簽名（Gatekeeper 需手動允許）；Windows／Linux arm64 未實機；Linux 需系統 libicu；iOS 為 client-only，不提供 server 包。

## v0.1.0

首版：六平台資產＋SHA256SUMS，tag 自動打包。Neolith 地基 C# 復刻、對齊 FluffOS，Android／Windows／Linux arm64＋x64。
