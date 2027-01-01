# GUI 與 Android 開服（小地球托盤形狀）

借 Fusion/Weiss 的新手介面設計（旋鈕一覽、預設值說明），
形狀參考早期 Windows 版小地球執行檔：指定 mudlib 與 config
開服、縮小到右下角狀態列、可重開/停止 driver。

## Windows GUI（neolith-sharp-gui.exe）

Windows 包（win-x64 / win-arm64 zip）內附
`neolith-sharp-gui.exe`，與 console 版 `neolith-sharp.exe`
同目錄、共用同一個 `mudlib/`。

1. 雙擊 `neolith-sharp-gui.exe`。第一次打開選 mudlib
   資料夾與 config 檔（「選擇…」按鈕，選資料夾會自動
   帶入該 lib 的 config：`config.mmorpg` → `config.ini` →
   `config.neolith` → `adm/etc/config.*`）；**選擇會記住**
   （`%AppData%\LithosNet\gui-settings.json`），之後打開
   不用重選、不用批次檔。沒記住設定時會自動偵測執行檔旁
   的 `mudlib/`（或執行檔所在目錄本身就是 lib 根目錄）。
   終端第一行會寫設定來源，路徑不存在會白話警告、
   不會靜默改用別的 lib。
2. 按「啟動伺服器」。狀態列顯示監聽 port、目前連線數、
   已運行時間；下方終端窗口即時捲動 driver 輸出（只留
   尾巴約 600 行），可「清屏」「複製 log」；log 同步
   寫檔在 `mudlib/log/debug.log`，「開啟 log 檔」直接開。
   config 有 websocket port 時「開啟 www 入口」按鈕會
   啟用，點了開瀏覽器進遊戲不用記 port（port 只寫在
   LPC 裡的 lib 推不出來，按鈕維持停用、不亂猜）。
3. 「縮小到托盤」或最小化/關閉視窗，程式收進右下角
   系統托盤（小地球），伺服器繼續跑。托盤圖示雙擊
   開啟窗口；右鍵選單：開啟窗口（終端）、重新啟動、
   停止伺服器、開啟 www 入口、停止並結束（先乾淨停止
   driver 等 port 釋放才結束）。
4. 「重開 driver」= 乾淨停止後再啟動。運行中在窗口改了
   lib/config，狀態列會提示「設定已變更」，按重開就以
   新設定生效（改完 mudlib/旋鈕也是用這個）。「停止」
   只停伺服器，視窗與托盤還在，可再啟動。config 路徑
   填錯等問題按啟動時會給白話錯誤、不閃退。
5. 「新手旋鈕」分頁：最常改的旋鈕一覽（名稱、預設值、
   說明、所在檔案），雙擊列用系統編輯器開啟檔案。
   經驗/掉落倍率、稅率、城戰開關在
   `mudlib/adm/battle_config.lpc`；只改少數值建議寫
   `mudlib/conf/import/battle_conf.txt` 差分檔（複製
   sample 改名）；port 在 `mudlib/config.mmorpg`；
   協定/packetver 在 `mudlib/adm/protocols.lpc`。

### 一鍵包 preset（跳過首次設定）

lib 一鍵包作者在 `neolith-sharp-gui.exe` 旁放
`lithosnet-gui.json`，使用者雙擊就帶好 lib/config，
`autoStart` 為 true 時開啟即自動啟動：

```json
{
  "mudlibDirectory": "mudlib",
  "configPath": "mudlib/config.ini",
  "autoStart": true
}
```

相對路徑以該檔所在資料夾為基準，整個包搬移仍有效；
使用者之後在 GUI 改的選擇也寫回同一檔（唯讀時退到
`%AppData%\LithosNet\gui-settings.json` 並在終端明說）。
刪掉 preset 就回到記住設定/自動偵測形狀。設定解析、
持久化與 log 緩衝的邏輯層在 Core（`ShellLaunch`），
console 版 `./neolith-sharp --selftest-shell` 可自測。

誠實註記：GUI 為 WinForms（Windows 專屬），已在雲端
交叉編譯與 win-x64 單檔打包成功，**尚未在真 Windows
實機驗證**（托盤行為、視覺排版、單檔 self-contained
啟動待 K20 Pro WoA 或 PocketNT x64 實機確認）。Linux 形狀：
用 console host `neolith-sharp -f mudlib/config.mmorpg`
開服（Ctrl+C 停止），或包 systemd/桌面捷徑；Linux 托盤
需另接 toolkit，本批未做、不假裝有。

## Android 版

APK 介面（繁中）：狀態（port/連線數/運行時間）、
目前 mudlib 路徑與 config（存在與否、執行中 config）、
啟動/停止/重開 driver、指定 mudlib 資料夾、指定
config（下拉選或手動輸入）、儲存權限設定、重新解壓
內建 lib、新手提示、log 尾巴。

### 指定 config（跑任意 lib，例如人在江湖/ES2 形狀）

1. 按「指定 mudlib 資料夾」，選手機儲存區內的 lib
   資料夾（本身即 mudlib，或其下有 `mudlib/` 子目錄
   皆可；判斷看根目錄/`adm/etc/` 有沒有 `config.*`、
   或有沒有 `adm/obj/master`）。指定資料夾**永遠不會
   被內建 lib 解壓覆寫**，「重新解壓內建 lib」在指定
   資料夾模式下會直接拒絕。
2. 「啟動 config」下拉會掃描該 mudlib 根目錄與
   `adm/etc/` 的 `config.*` 與 `*.ini` 列出可選
   （`config.mmorpg` 第一、`config.ini` 第二，例如
   人在江湖選根目錄 `config.ini`、ES2 選
   `adm/etc/config.ES2`）；也可手動輸入 mudlib 內的
   相對路徑按「套用輸入的 config」。選擇會記住
   （SharedPreferences），下次啟動/重開生效；預設
   `config.mmorpg`，與舊版行為相同。放了新 config
   檔可按「重新掃描」。
3. 按「啟動伺服器」。選定的 config 不存在時會明確
   報錯、列出掃到的 config 並中止，**不會靜默改用
   其他 config 或內建 lib**；介面也會先標「⚠ 不存在」。
4. 老 lib 的 config 常把 `mudlib directory` 寫成原
   作者機器的絕對路徑（手機上不存在）：driver 會
   從 config 位置推斷 mudlib 根目錄（`adm/etc/` 的
   上兩層、或 config 所在目錄），但只在推斷出的根
   目錄真的有該 config 指定的 master 檔時才用，
   log 會明說推斷結果；推斷不到就照常報錯中止。
   相對路徑的 `mudlib directory` 本來就以 config
   所在目錄為基準解析。
5. 網頁客戶端：lib 自帶 `www/` 且 config 有開
   HTTP/WebSocket port 時，瀏覽器開對應 port 即可
   （內建 lib 為 `http://127.0.0.1:18080/`）；別的
   lib 的 port 以其 config/master 設定為準，狀態列
   會顯示實際監聽 port。

### 手機跑人在江湖（範例）

1. 把人在江湖 lib 解壓到手機儲存區（資料夾內應有
   根目錄 `config.ini` 與 `www/`）。
2. App 按「指定 mudlib 資料夾」選該資料夾。
3. 「啟動 config」選根目錄 **`config.ini`**（不要選
   `adm/etc/config.ES2`，那是原 ES2 範例、只有
   telnet 4000、沒有網頁）。
4. 按「啟動伺服器」，狀態列應顯示監聽 8888。
5. 手機瀏覽器開 `http://127.0.0.1:8888/` 即進
   HTML5 網頁客戶端（頁面預設連
   `ws://127.0.0.1:8888`，不用改）；telnet 則連
   5555/6666。

### mudlib 放哪裡（可直接修改）

首次啟動自動在手機儲存區建立資料夾並解壓內建 lib，
優先序：

1. **指定資料夾**：按「指定 mudlib 資料夾」用系統
   檔案選擇器（SAF）選手機儲存區內的資料夾；其下
   有 `mudlib/` 子目錄、或資料夾本身就是 mudlib
   （根目錄/`adm/etc/` 有 `config.*`，或有
   `adm/obj/master`）皆可。選擇會記住，下次
   啟動/重開生效。「改回預設資料夾」取消指定。
   SD 卡等非主儲存區路徑轉換尚未支援，會明確報錯。
2. **儲存區 `Documents/NeolithSharp/mudlib`**（預設
   目標）：用檔案管理員/文字編輯器直接改 lib，
   改完回 App 按「重開 driver」。Android 11+ 寫入
   此處需「所有檔案存取權」：按「儲存權限設定」
   到系統設定開啟後再啟動。
3. 無權限時自動退到 App 專屬外部目錄
   `Android/data/com.neolithsharp.server/files/NeolithSharp/mudlib`
   （免權限、檔案管理員看得到，一樣可改）。
4. 最後退路才是 App 內部目錄。

實際使用的路徑會顯示在介面與 log（「mudlib 位置：…」）。

### 注意

- 內建 lib 更新（裝新版 APK 且 lib 有變）或按
  「重新解壓內建 lib」時會重新解壓，`mudlib/data`
  存檔保留，但**改過的 lib 檔案會被覆寫**；大量
  自訂內容建議用「指定資料夾」放自己的 lib，或
  改前備份。
- 長期常駐：系統設定把本 App 省電策略設「無限制」、
  允許自啟動（Xiaomi 等廠牌尤其需要）；前景服務
  通知常駐是正常形狀。
- 瀏覽器開 `http://127.0.0.1:18080/` 可玩 www 版
  （示範帳號 hero/secret）；同 Wi-Fi 其他裝置把
  127.0.0.1 換成手機 IP。
- APK 為 debug 簽名，正式分發需自備 keystore。
  指定 config 介面已編譯打包，**尚未實機驗證**
  （舊版 APK 曾在 Leitzphone 實機成功啟動；
  人在江湖 lib 本身也尚未在手機實跑）。
