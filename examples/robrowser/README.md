# roBrowserLegacy 對接（免設定範本）

2026-12-26 查證 roBrowserLegacy 官方文件（docs/README.md）後
定版的組合。原則：設定我們備好，你只需放 GRF。

## 選定組合與理由

- **packetver 20211103（首選）**：本 server 的現代形狀
  （64-bit HP/SP、現代 spawn 0x09ff、背包清單 0x0b09/0x0b0a）
  都以此版驗證（`tools/ro_client_e2e.py`、
  `tools/robrowser_ws_e2e.py`）；內容是 renewal（112 職），
  資產也要 renewal 世代。roBrowser 文件說所有版本都支援、
  越新缺功能越多、建議 2015 以前體驗最好——那是「功能完整
  度」建議，不是不能連；先以雙方都驗證過的 20211103 實測，
  缺功能太多再退版（見文末）。
- **packet_obfuscation 關閉**：roBrowser 文件明說不支援、
  開了會收到無效封包。本 server 預設就不混淆
  （不設 `NEOLITH_PACKET_KEYS` 即關閉），範本
  `packetKeys: false` 對齊。
- **wsProxy 用內建的**：server 內建 `:5999` wsproxy 白名單
  （只含本機 login/char/map），不必另裝 Node wsproxy。
- **GRF 用本地拖放**：範本 `skipIntro: false`，Intro 畫面
  把 GRF 拖進去就好，不必架 Remote Client（PHP/JS）。
  GRF 需未加密 0x200 版、與 packetver 世代相符的 kRO 資產
  （data.grf、DATA.INI、System/、BGM 等），**自備**，
  本 repo 不內含、不提供下載。

## 桌面路（server 與瀏覽器同機，最少步）

1. 啟動 server（ro 模式）：環境變數
   `NEOLITH_PROTOCOL=ro`（packetver 預設 20211103），
   用桌面包或 `dotnet neolith-sharp.dll -f mudlib/config.mmorpg`。
2. 下載 roBrowserLegacy（GitHub release 或 clone 後
   `npm install && npm run dev`，需 Node 22+；也有
   Electron 桌面版 `npm run electron:build`）。
3. 把本目錄 `Config.local.js` 複製到 roBrowserLegacy 根目錄。
4. 瀏覽器開 roBrowser 頁面（dev 版 `http://localhost:3000/`），
   Intro 畫面拖入 GRF 等資產。
5. 登入 `hero/secret`，選角進圖；卡住按 F12 看主控台錯誤，
   連同 server log 最後十幾行回報。

## 手機路（APK 開服、手機或電腦瀏覽器玩）

1. 手機 lib 資料夾裡把
   `conf/import/protocol_conf_sample.txt` 複製改名為
   `protocol_conf.txt`（內容已是 ro + 20211103），
   APK 啟動內建/指定 lib（config.mmorpg），確認 Running
   （login 16900 / char 16121 / map 15121）；省電策略設
   「無限制」+ 允許自啟動。改回 demo 就刪掉該檔重啟。
2. 瀏覽器與 server 不同機時：`Config.local.js` 三處
   `127.0.0.1` 換 server 區網 IP，server 端設
   `NEOLITH_PUBLIC_IP=<同 IP>`，同一 Wi-Fi。
3. 其餘同桌面路 3–5 步；手機瀏覽器需支援 WebGL
   （Chrome/Firefox/Safari 皆可，官方已測）。

## 退版備案（20211103 缺功能太多時）

server 改 `NEOLITH_PACKETVER=20150513`、範本 `packetver`
同步改 20150513、資產換 2015 世代 GRF。注意：20150513
是本 server 現代 spawn 門檻起點，但 char 清單等形狀未以
此版跑過 e2e，退版前先跑 `tools/robrowser_ws_e2e.py`
改版驗證，不要直接實測碰運氣。

## 已驗證 / 未驗證

- 已驗：wsProxy 形狀模擬 client 經 `:5999` 走
  login→char→map 進圖（`tools/robrowser_ws_e2e.py`，
  obfuscation 關閉、白名單外 403）。
- 未驗：真 roBrowser 瀏覽器 + 真 GRF 實跑（資產自備）、
  Electron 版、APK 實機 ro 模式（conf 切換已在雲端驗證
  開機 log）、wss/TLS（公開部署需反向代理，區網 ws 即可）。
