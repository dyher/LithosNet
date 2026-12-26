# ragnarok-offline 對照評估

對象：arkadeleon/ragnarok-offline（使用者提供連結，iOS/macOS/
visionOS 的 Swift 離線 RO）。本評估只讀其公開文件與目錄形狀，
**未複製任何程式碼或資源進本 repo**；其授權為 GPL-3.0，
若未來真要引用其程式碼，必須走 GPL 相容與標示義務，
不能默默搬運。RO 官方 client 資源（GRF/BGM 等）更不在其
授權範圍內，由使用者自備——這一點它與 roBrowser 相同。

## 設計想法盤點

- **內嵌 server 的離線形狀**：不是把遊戲邏輯改寫成單機，
  而是把 rAthena 三伺服器（swift-rathena 子模組）連同資料庫、
  NPC script 一起內嵌進 App，client 與 server 同 process
  共存。離線 ≠ 拿掉 server，而是 server 隨身帶。
- **Swift Package 分層**：Packages/ 下依領域切小套件——
  FileFormats（ACT/GAT/GND/IMF/PAL/RSM/RSW/SPR/STR 各一檔）、
  Resources（ResourceProvider/Manager/Cache、名稱表）、
  Sprites、Rendering（Metal、Camera、RenderQueue、紋理快取）、
  Network（NetworkClient、PacketFactory、Sessions）、Packets、
  Database、Script、Localization、Game/World/Models。
  每套件自帶 Tests。格式、資源、渲染、網路、邏輯互不糾纏。
- **資源組織**：GRF 由獨立套件（ragnarok-grf）讀取；
  本機 client 檔案（data.grf、BGM）由使用者自行拷入裝置，
  也可選 Remote Client（HTTP 服務按需抽 GRF 條目）。
  轉換工具（data-converter、script-translator）在建置外
  離線跑，產出 JSON 進 App，執行期不背轉換成本。
- **渲染**：Metal 原生渲染（RenderView/Renderer/RenderQueue），
  SPR/ACT 精靈、RSM 模型、GND/RSW 地圖、STR 特效各有
  格式層，紋理有快取層。
- **切分原則**：server 邏輯（rAthena）與 client 表現
  （Swift 原生）之間仍走封包（Packets/Network 套件），
  離線只是傳輸變成本機，不是把兩邊揉成一團。

## 對我們的借鑒清單

1. **離線/單機模式形狀**：我們已有同形狀的另一半——
   Android APK 內嵌 driver+lib 開 server。下一步可借其
   「一 App 內 server+client」：APK 內嵌 WebView 開
   `mudlib/www` 頁遊、連本機 wsproxy，就是離線單機版，
   且同一份 lib 還能開給區網朋友連。比它多一層：
   我們的 server 本來就是跨平台 driver，不綁單一 OS。
2. **資源載入分層**：www client 未來接真資源時，照
   「格式層 / 資源提供者 / 快取 / 渲染」切：GRF/SPR/ACT
   解析做成 www 內的 JS 模組（使用者自備 GRF、瀏覽器本機
   讀取不上传），ResourceProvider 形狀統一本機檔案與
   HTTP 遠端兩種來源，快取用 IndexedDB。server 端維持
   不碰美術資源。
3. **轉換工具離線跑**：梁山群俠/RO 資源轉換同理——
   轉換器是建置外工具，產出進 www 或 lib，執行期只吃
   成品，不把轉換邏輯塞進 driver。
4. **套件化與測試**：其每格式一套件一測試的形狀，
   對照我們 driver 通用引擎+LPC 設定的分工，方向互證；
   www client 長大後應拆模組（protocol/render/resource/ui）
   而不是單檔膨脹。
5. **不借**：Swift/Apple 平台綁定、Metal 專屬渲染、
   把 rAthena C++ 內嵌的作法（我們是 LPC lib+通用 driver，
   自由度與跨平台是賣點）、GPL 程式碼直接引用。

## 誠實界線

- 本評估為文件與目錄形狀層級，未編譯或執行其程式，
  細節行為（效能、完整度）未驗證。
- 授權：其程式碼 GPL-3.0；本 repo 只學設計形狀。
  RO 官方資源不在任何開源授權內，使用者自備、
  僅供學術研究與技術交流。
