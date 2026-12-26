# 頁遊與 roBrowser 對接

免端網遊（頁遊）形狀：lib 裡放 `mudlib/www/`，driver 內嵌 HTTP
靜態服務 + WebSocket 傳輸，瀏覽器開啟即玩；要做成執行檔時再包
瀏覽器核心（方案評估見文末，本批不實作打包）。

## 已落地形狀

- **WebSocket 傳輸（driver 通用）**：`mmorpg_listen(port, proto,
  handler, ([ "transport": "ws" ]))`，RFC 6455 binary frame 原樣
  承載協定 byte 串流（demo 與 ro 封包皆可），`on_connect` 在
  upgrade handshake 後才觸發；ping→pong、fragmentation、close
  已處理，frame 上限 16MB。TCP 為預設，行為不變。
- **wsproxy 形狀內建**：`mmorpg_wsproxy_listen(port, routes)`，
  client 連 `ws://host:port/<目標 host:port>`，routes 是白名單
  mapping（目標 → `({ proto, handler })`），白名單外回 403，
  不是 open proxy。這正是 roBrowser `socketProxy` 期待的形狀，
  不必再跑外部 Node wsProxy。
- **HTTP 靜態服務**：`mmorpg_http_listen(port, "/www")`，GET/HEAD、
  目錄回 `index.html`、路徑 canonicalise 在 root 內（穿越回 404）。
- **boot 預設開啟**（單機/coordinator）：www `:18080`、ws `:5999`，
  環境變數 `NEOLITH_WWW_PORT` / `NEOLITH_WS_PORT` 可改、設 0 停用。
  wsproxy 白名單含 `127.0.0.1`/`localhost`/`NEOLITH_PUBLIC_IP`
  三種寫法的 login/char/map 目標。
- **HTML5 示範 client**：`mudlib/www/index.html`（自寫、繁中），
  登入→選角→canvas 地圖→點擊移動→聊天，接 demo 協定；
  查詢參數可覆寫 ws 與三目標。開 `http://127.0.0.1:18080/` 即玩
  （hero/secret）。

## roBrowser 對接（使用者自備，未複製其內容）

roBrowser/roBrowserLegacy 是瀏覽器 RO client，需要使用者自備
client 檔案（GRF 等）與其程式，本 repo 不內含。對接步驟：

1. server 以 ro 模式啟動並選 packetver：
   `NEOLITH_PROTOCOL=ro NEOLITH_PACKETVER=20211103`
   （packetver 必須與 roBrowser 設定一致；其文件指出版本越新
   未實作功能越多，選版要對齊雙方都支援的形狀）。
2. 部署時設 `NEOLITH_PUBLIC_IP=<瀏覽器可達的 server IP>`，
   因為 login/char 回覆裡的 char/map 位址會被 roBrowser 拿去
   組 wsproxy 目標路徑，必須命中白名單三種寫法之一。
3. roBrowser 設定形狀（概念對照，欄位名以其版本文件為準）：
   `servers: [{ address: "<公開IP>", port: 16900,
   packetver: 20211103, renewal: true,
   socketProxy: "ws://<公開IP>:5999/",
   packetKeys: <與 NEOLITH_PACKET_KEYS 一致或 false> }]`
   其中 port 是本 server 的 login port（預設 16900，非 rAthena
   慣例 6900；要改用 `NEOLITH_LOGIN_PORT` 等環境變數）。
4. 瀏覽器開啟使用者自備的 roBrowser 頁面即可連入；
   login→char→map 三段都走同一個 `:5999` wsproxy 入口。

### 缺口（誠實）

- **未以真 roBrowser 實機驗證**：本批以 wsproxy 形狀的模擬
  client（`tools/www_e2e.py`）驗證 demo 協定全流程；ro 封包
  走 ws binary 的路徑與 TCP 相同，但 roBrowser 實際封包覆蓋
  受 `docs/協定對齊.md` 的缺口限制（現代 spawn 封包族、技能/
  物品/商店/NPC 真封包等未逐一對齊），進圖後可能缺畫面元素。
- wss（TLS）未內建：公開部署建議前面放反向代理做 TLS，
  或只在區網使用 ws。瀏覽器在 https 頁面會擋 ws 明文連線。
- GRF/remoteClient 資源服務不在本 server 範圍，由使用者自備。

## 段C www 完整化（2026-12-24）

頁遊 UI 補齊倉庫（個人/公會、存入/領出含裝備實例
uid）、公會（建立/邀請/列表/成員/公告/同盟敵對 +
公會聊天，demo 封包 0x00be op18 新增）、交易
（邀請/放物品/zeny/鎖定/取消/狀態）、郵件（寄送
含附件/收件匣/讀信/領附件/退信）、拍賣（列表/
上架/出價/一口價/取消），全接既有 demo 封包
（0x00be-0x00da），繁中介面。`tools/www_e2e.py`
擴充驗證倉庫存領、公會列表/聊天閘門、交易狀態、
郵件收件匣、拍賣列表。

## 瀏覽器核心包執行檔方案評估（不實作）

| 平台 | 方案 | 取捨 |
|---|---|---|
| Windows | WebView2（Edge 核心，系統內建） | 體積小、微軟維護；舊系統需另裝 runtime |
| Windows/Linux/macOS | Tauri（系統 WebView） | 體積小、Rust 殼；各平台 WebView 行為差異要測 |
| 全桌面 | Electron（內嵌 Chromium） | 行為一致、最好打包；體積 100MB+、記憶體高 |
| Android | WebView（系統）包 APK | 與現有 APK 共存最自然；WebView 版本隨系統 |
| Android | Chrome Custom Tab / TWA | 最輕；離線與全螢幕控制較弱 |

建議順序：先頁遊（零安裝、超級跨平台）驗證玩法；真要執行檔，
桌面選 Tauri、Android 沿用現有 APK 內嵌 WebView 開 www 頁，
Electron 只在需要完全一致 Chromium 行為時才考慮。

## roBrowserLegacy 對接定版（2026-12-26 查證）

查證來源：roBrowserLegacy 官方 docs/README.md（Getting
Started）與 repo README（master，Vite + ES6、Node 22+、
Electron/PWA 建置形狀、Remote Client PHP/JS/Rust、
本地資產 Intro 拖放）。

- 文件要點：所有 packetver 都支援但越新缺功能越多、
  建議 2015 以前體驗最好；**必須關 packet_obfuscation**
  （不支援，開了收無效封包）；GRF 只收未加密 0x200 版，
  資產版本須與 packetver 世代相符；設定兩檔制
  `Config.js` + `Config.local.js`（本地覆寫不被更新蓋掉），
  servers 欄位 display/address/port/packetver/renewal/
  packetKeys/socketProxy/adminList，另有 skipIntro、
  forceUseAddress 等。
- **選定組合：packetver 20211103 + renewal 資產 +
  obfuscation 關閉 + 內建 wsProxy :5999 + 本地 GRF 拖放**。
  理由：server 現代形狀以此版 e2e 驗證、內容 renewal；
  2015 建議是功能完整度取捨，退版備案 20150513 寫在
  `examples/robrowser/README.md`（退版前先改 e2e 驗證）。
- 免設定範本：`examples/robrowser/Config.local.js`
  （填好 127.0.0.1:16900、packetver、socketProxy、
  packetKeys false、forceUseAddress），複製到
  roBrowserLegacy 根目錄、拖 GRF、登入 hero/secret。
- 手機切 ro 模式：`mudlib/conf/import/protocol_conf.txt`
  （範例複製改名，env 缺席時 packetver_d 讀取；
  env 優先），APK 不必設環境變數。
- 驗證：`tools/robrowser_ws_e2e.py` 經 wsProxy 走
  login→char→map 進圖通過（obfuscation 關閉、
  白名單外 403）。真 roBrowser + 真 GRF 瀏覽器實跑
  未驗（資產自備）。
