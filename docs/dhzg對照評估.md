# dhzg-server（大話戰國）對照評估

繁體中文文件。dhzg-server 是使用者早年取得的商業 MMORPG
server 端 LPC lib（driver 無源碼），留作紀念放在 GitHub
（dyher/dhzg-server）。本評估為**靜態盤點**（只讀文字），
未載入執行、未複製內容進本 repo。

## 盤點

- 規模：約 115MB、14,685 檔；LPC 原始碼（`.c`）5,648 檔、
  約 83 萬行。另有大量 `.svn` 殘留與 `.tmp`，實際內容以
  `.c/.h/.ini` 為主。編碼為 GBK（繁/簡混雜的舊商業碼）。
- 結構（ES2 傳統的變體，扁平分工）：
  - `sys/` 系統 daemon（main/master、login、chat、city、
    family、party、school、task、user、item、npc、char）
  - `inh/` inherit 層（std/feature/equip/job/skill 形狀，
    267 檔）
  - `cmd/` 指令（user/gm/gm3/sys/debug 分權限目錄，435 檔）
  - `npc/`（2,721）、`skill/`（3,760）、`map/`（2,070）、
    `quest/`、`effect/`、`inc/` 標頭（17）、`ini/` 設定、
    `data/`、`make/`（947，疑似產物/工具）
  - `sys/main/main.c` 是 master（epilog/preload/connect/
    compile_object/error_handler 等 apply 齊全），
    `sys/main/efun.c` 是 simul_efun（is_gm、file_exist、
    log_file、md5 等）。
- 語法/efun：標準 MudOS/FluffOS 血統 LPC（inherit、mapping、
  mixed、sprintf/sscanf、call_out、destruct、load_object），
  外加該 driver 的專屬 efun：
  - 協定：`send_user(user, fmt, ...)` / `write_user` /
    `notify`——格式化二進位封包直接下送，封包形狀散在
    各呼叫點的 format 字串（商業 lib 常見形狀）。
  - 持久化：`get_save_2` / `set_save_2`（高頻，約 1,300/
    540 次）——driver 側的存檔欄位存取，非 save_object。
  - 場景/AOI：`add_to_scene`、`get_x/get_y/get_z`、
    `getoid`——driver 原生場景索引，LPC 以 efun 操作
    （與我們「熱路徑下沉 driver」的方向一致，二十年前
    商業 lib 就這樣做了）。
  - 其他：`get_char_picid`、`get_effect`、`range_value`、
    `to_int` 等遊戲形狀 efun。
- 設定：`GSE.ini`（port 8888、script path、map file），
  preload 清單走 `ini/preload.ini`。

## 在我們 driver 上可跑性缺口（靜態評估）

1. **編碼**：GBK 原始碼需轉 UTF-8（字串常數與註解），
   driver 的 charset 轉換可做批次轉碼工具，內容不進 repo。
2. **專屬 efun**：send_user/write_user/notify（協定）、
   get_save_2/set_save_2（持久化）、add_to_scene/getoid
   （場景）是三大缺口。通用補法：
   - send_user 形狀可對映到通用協定引擎的 raw/format
     發送（format 字串解析在 LPC 相容層，不寫死 driver）。
   - get_save_2 對映 journal store 的欄位存取。
   - add_to_scene 對映 mmorpg_entity_* 空間索引。
   這些都是「通用機制 + LPC 相容層」，與 rAthena/Hercules
   資源相容同一套路；本批未實作，列為後續候選。
3. **apply 形狀**：master 的 connect/epilog/preload/
   compile_object 我們都有對應；valid_* 授權形狀需對照。
4. `.cpp` 並存檔（sys 下多處）疑似編譯產物或另一層
   實作，未深查。

## 借鑒

- 商業 lib 的分工驗證了 ES2 扁平佈局的耐久性：
  sys/inh/cmd/npc/skill/map 一層分工、指令依權限分目錄，
  與我們 mudlib 整理方向同形。
- 場景/AOI 與持久化下沉 driver、LPC 只做邏輯——
  商業實證我們的架構取捨不是自嗨。
- 反面教材：封包 format 散在呼叫點、專屬 efun 無文件、
  編碼綁死 GBK，driver 一消失 lib 就成紀念品——正是
  我們堅持通用引擎 + LPC 設定 + 文件化的理由。

## 相容層實作與整樹量測（2026-12-23）

本批把上節的通用補法落地（opt-in，stock FluffOS efun 面不變）：

- **編碼**：config `source charset: auto|utf-8|gbk|gb2312|big5`
  （auto = 嚴格 UTF-8 失敗退 GBK），載入時轉碼，中文註解/字串
  不亂碼；另有 `global include file` 與
  `predefined macros: GAME_NAME`（舊 driver 烘進 binary 的
  遊戲名巨集改放 config）。
- **專屬 efun 相容層**：config `compat efuns: dhzg` 啟用。
  場景（add_to_scene/getoid/get_x/y/z/get_scene_object(_2)/
  set_block/remove_block）對映 driver 空間索引；
  持久化（get_save_2/set_save_2/add_save_2/delete_save_2，
  點號 key）對映 journal store；協定
  （send_user/write_user/notify/tell_user）**誠實 stub**：
  只記錄呼叫形狀與估計長度（%c=1/%w=2/%d=4/%s=字串長），
  `compat_stub_stats()` 明標
  `protocol="stub: not implemented, shape recorded only"`，
  不假造 wire 協定。另補高頻通用形狀 strchr/time2/
  gone_time/get_d/set_d/set_x/y/z/log_file/range_value；
  get_char_picid/get_effect/is_god 回 0 不捏造。
  註：盤點時以為 get_save_2/add_to_scene 是 driver efun，
  實查是 lib 方法（inh/feature/dbase.c、inh/char/char.c），
  driver 專屬的是其內部的 get_x/getoid/send_user 等。
- **整樹編譯量測**（`--compile-check`，只量測不複製內容；
  5,648 檔）：無全域 include 時 40.44%（2,284 檔）→
  加 `global include file: <public.h>` 後 77.05%（4,352）→
  修全域 initializer `new(class X)`、呼叫尾逗號、
  `(class X) expr` cast、MergeInherit 字典化
  （整樹量測原本 >300 秒，修後約 67 秒）與 GAME_NAME
  巨集後 **99.96%（5,646/5,648）**。剩 2 檔是 lib 本身
  缺陷（一檔用了未宣告變數、simul_efun 檔尾未閉合），
  不為筆誤放寬文法。未解析呼叫 distinct 139 種，
  高頻多為心跳/特效/場景形狀（set_heart_count、
  set_effect、get_front_xy 等），計數含 inherit 合併
  重複，僅供排序參考。
- **誠實界線**：編譯通過 ≠ 可開機。master/simul_efun 的
  apply 形狀、preload 順序、登入流程、協定 framing/加密
  都未驗證；沒有原 client/driver binary 可抓包，
  真協定不可猜（見下節反推路線）。

## 自訂協定反推可行性（2026-12-23 使用者想法）

想法：若 lib 能相容，用**自訂協定**反向推導，配開源美術
資源把遊戲重新做起來。結論：**可行，且是這條線的正解**——
我們不需要原 client 的 wire 相容，只需要 lib 的邏輯能跑，
再把 send_user 的呼叫形狀定義成我們自己的封包表。

### 訊息種類與參數形狀統計（全樹呼叫點）

- 呼叫量：send_user 31,660、notify 904、tell_user 789、
  write_user 326。send_user 佔絕對多數，是封包表主體。
- format 字串：字面 format 共 478 種 distinct（含技能檔
  大量產生的參數個數變體）；1,472 個呼叫點的 format
  非字面（變數/拼接），需逐點看或以 stub log 動態收集。
- 參數型別分佈（format specifier 計數）：%c 76,742、
  %w 73,825、%s 16,208、%d 14,179（%O/%x 僅 11）。
  即封包以 byte/word 為主、字串與 dword 為輔，
  自訂協定用固定寬度小端 + 長度前綴字串即可全覆蓋。
- 訊息種類（opcode）：send_user 首參數多為 %c 字面值，
  distinct 首 byte 共 109 種，涵蓋 22,785 個呼叫點；
  高頻 0x60（6,232）、0x5a（3,849）、0x51（2,868）、
  0x50（2,135）、0x2d（2,043）、0x6f（1,421）。
  同一 opcode 下 format 變體最多 30 種（0x83），
  表示 opcode 之下還有子型別 byte——封包表需以
  （opcode, 子型別）或 format 本身為鍵，不能只用 opcode。
- 目標形狀：send_user 第一參數 me/this_object 18,275、
  其他運算式 13,369（多為 get_scene_object 廣播清單）、
  陣列字面僅 16。廣播語意在呼叫點已表達，
  自訂協定只需「單播/廣播清單」兩種投遞。

### 工作量級距（誠實估計）

1. **封包表萃取（小，數天）**：478 種 format 以程式萃取
   成表（opcode/子型別/欄位型別），非字面 1,472 點
   以 stub log 動態補。產物是 LPC 設定表，不是 driver 改動。
2. **自訂協定實作（中，1–2 週）**：通用協定引擎已存在；
   send_user stub 改接真發送（format→欄位打包）、
   notify/tell_user/write_user 對映文字/系統訊息通道；
   client 側需新寫（見美術節），上行指令（移動/攻擊/
   對話選項）需從 cmd/ 與 login 流程反推輸入形狀，
   這是比下行封包表更費工的部分（級距：中到大）。
3. **lib 開機（大，未知數最高）**：編譯 99.96% 之後，
   master apply、preload、simul_efun、登入/建角流程
   逐個對齊；心跳/特效等 139 種未解析呼叫需補語意
   （多數可由呼叫形狀猜，少數需試錯）。級距以週計，
   且可能撞到 lib 依賴原 driver 未文件化行為的牆。
4. **內容可用性（大）**：地圖/技能/NPC 資料形狀完整，
   但數值平衡、任務鏈完整性、美術對映（picid/effect id
   目前回 0）都要重建對映表；這是「把遊戲做起來」
   的主要成本，不在協定。

### 玩法形狀盤點（武俠 MUD 套路）

關鍵詞全樹出現（次數/檔案數）：門派 1,221/510、
師父 841/772、拜師 74/38、幫派 491/123、鏢局 153/55、
暗器 203/96、鍛造 540/467、技能 7,816/1,566、
任務 6,007/602、寵物 790/219、裝備 1,125/668、
強化 369/107、戰場 202/68、副本 84/43、擺攤 73/38。
結構上 sys/school（門派）、sys/party、sys/family、
sys/task、inh/job（actor/farmer/scholar/soldier/trader
五種生活職業）、cmd/std（learn/pf 技能施放/kill/go/
exchange/pawn/mix 合成/pet）齊全——確實是 ES2 武俠
MUD 套路的圖形化商業版：門派拜師學武功、幫派、
鏢局押鏢、鍛造合成、寵物、戰場副本。
與我們 mudlib 對照：組隊/公會/倉庫/交易/擺攤/郵件/
寵物/副本/精煉合成的通用機制多已存在（RO 形狀），
門派/拜師/鏢局是內容層差異，可用 LPC daemon 形狀
新增，不需 driver 改動；反過來說，若 dhzg lib 開機
成功，這些玩法是 lib 自帶的，我們只補協定與美術對映。

### 開源美術資源路線（只建議，不下載複製）

- **來源類型**：OpenGameArt、itch.io 免費素材包、
  Kenney（CC0）、Liberated Pixel Cup（LPC，CC-BY-SA，
  與本專案縮寫撞名但無關）、Wikimedia Commons。
  武俠題材現成圖形素材稀少，現實路線是 2D 俯視角
  通用 RPG 素材（地圖磚、角色行走圖、圖示）+ 自製
  UI 皮膚，picid/effect id 對映到素材表。
- **授權注意**：CC0 最省事；CC-BY 需署名清單；
  CC-BY-SA 有傳染性（衍生美術須同授權），與未來
  開源定位需先想清楚；itch.io 免費包常為
  「免費使用、不可再散布」，不能直接進公開 repo。
  每項素材記錄來源/授權/署名，建 ASSETS.md 清單，
  不整包複製進 repo 前先過授權。
- **client 形狀**：自訂協定意味 client 也自寫——
  跨平台優先（與 driver 同原則）：Godot（MIT）或
  Web client（Canvas/WebSocket）都是合理選項；
  先做能登入、走地圖、看 NPC、打怪的最小 client
  驗證封包表，再談完整度。
