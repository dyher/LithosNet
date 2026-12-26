# auriga RO 模擬器對照評估

評估日期：2026-12-23（唯讀查閱，未複製任何程式碼／內容進 NeolithSharp）
對象：https://github.com/auriga/auriga ，clone 於 `reference/auriga`，HEAD `a84dc6e`（2026-11-27，Merge PR #109 emotion-pack），depth-1，46MB。
對照基準：NeolithSharp 現況（`MMORPG.md`、`docs/COMPAT-rAthena.md`：npc 指令 185 個（真 npc 樹量測批後 374 個）、通用解析 table/yaml/kv/libconfig/grid、rAthena 全量匯入 item 29,356／mob 2,675／skill 1,635）。

## 一句話結論

auriga 不是考古遺跡：它是仍在高頻維護、且已跟上 2023 年客戶端功能（emotion pack、stylist、cashshop、searchstore）的日系 Athena 分支。對 NeolithSharp 的價值不在架構（C11 單體、編譯期 PACKETVER、CP932 都不借），而在三件事：**覆寫分層的資源組織法（pre/addon/import）**、**把封包表與新系統做成資料驅動的形狀**、以及**一份可直接當相容清單用的 361 個 script 內建函數全表**。資源格式相容性：db txt／conf 現在就能吃大半，真正的缺口是 CP932 編碼、item script 欄位的大括號逗號、Lua db、與舊 Athena 腳本語法（`set`／`'@` 變數／duplicate）。

## 1. 架構

- 語言 C11（`AGENTS.md` 明載），GPLv2（`COPYING`，另有日文版 `COPYING_JA`）。
- 三伺服器分離：`src/login/`（帳號認證，含 `login_httpd.c`）、`src/char/`（角色＋inter-server，`int_*.c` 依子系統拆：guild/party/pet/homun/merc/mail/quest/storage/achieve/elem/status）、`src/map/`（地圖/戰鬥/NPC/腳本）、`src/common/`（socket/timer/db/journal/grfio/lua/zlib/httpd）、另有 `src/converter/`（txt↔SQL 存檔轉換工具）。
- 規模：`src/` 共 183 個 .c；`src/map/*.c` 68 檔、159,333 行；common+login+char 合計 25,513 行。map-server 是絕對主體。
- 值得注意的拆分方式（形狀可借）：
  - script 內建函數依領域拆檔：`src/map/buildin_{csv,dialog,effect,item,map,md,misc,mob,npc,party,pc,pet,quest}.c`（註解明載自 script.c 拆出，Issue #61）。
  - 戰鬥/狀態拆分：`skill_{castend_damage,castend_ground,castend_support,check_condition,unit_onplace,readdb}.c`、`status_{calc_ctrl,calc_pc,change_start,change_end,change_handlers}.c`、`bonus.c` 獨立。
  - 存檔雙軌：`src/map/{sql,txt}/mapreg_*`、`src/char/{sql,txt}/`、`src/login/{sql,txt}/`，txt 與 MySQL 兩種後端並存，`sql-files/` 放遷移 SQL，converter 負責互轉。
- 腳本引擎：自家 Athena script 直譯器（`src/map/script.c`，parse 時把 if/for/while/do-while/switch 降成 label+goto 的 bytecode 形狀），外加內嵌 Lua（`src/common/lua/`、`src/map/luascript.c`）——但 Lua 只用來讀 db 資料（見第 4 節），不寫 NPC 邏輯。這點和我們「LPC 是唯一內容語言」不衝突，形狀上反而印證：第二語言只做資料、不做邏輯是對的。
- 封包：編譯期 `PACKETVER`（Makefile／vcproj 預設 `20151029`），但程式碼已處理到 2023 年的功能門檻（emotion pack 需 20230705、stylist 職業衣裝 20231220、searchstore 20100706、cashshop 20120328，見 `conf/battle_auriga.conf` 註解與 CHANGELOG #1633–1635）。封包長度/handler 表資料化在 `db/packet_db.lua`（3,529 行，`p(0x0064,55)` 形狀，含 handler 名與欄位 offset）。

## 2. 獨有／值得注意的系統

`src/map/` 子系統清單本身就是一份 RO 系統地圖。除常見的 guild/party/pet/homun/merc/mail/quest/storage/trade/vending/buyingstore/chat/friend 外，auriga 有而 rAthena 形狀不同或較新的：

| 系統 | 檔案 | 備註 |
|---|---|---|
| 成就 | `achieve.c`（619 行）＋`db/achievement_db.lua`（795 行） | 資料驅動，char 端 `int_achieve.c` |
| 副本 | `memorial.c`（826 行） | 即 instance，script 指令 mdcreate/mdenter/mddelete/mdopenstate |
| 銀行 | `bank.c`（118 行） | 帳號級 zeny 銀行 |
| 組隊招募 | `booking.c`（625 行）＋`db/booking_{job,map}_db.txt` | party booking 板 |
| 排行 | `ranking.c`（392 行） | |
| 露店搜尋 | `searchstore.c`（530 行） | 2026-11 新增（#1634），script 指令 searchstores |
| 造型商店 | `stylist.c`（212 行）＋`db/stylist_db.lua` | 2026-11 新增（#1633），openstylist |
| 現金商店 | `cashshop.c`（269 行）＋`db/cashshop.lua` | 2026-11 新增（#1633），購買前驗證期間/價格/重量/欄位 |
| 表情包 | `emotion_pack.c`（321 行）＋`db/emotion_pack.lua` | 2026-11 新增（#1635），無期限包合併存一個帳號變數、租用期限個別存 |
| 元素精靈 | `elem.c`＋`db/elem_db.txt` | char 端 int_elem |
| 其他 | `extra.c`、`date.c`、`emotion` 相關、`msg.c`（訊息表） | |

工程面獨有物：

- **csv script 指令族**（13 個：csvread/csvwrite/csvfind/csvsort/csvinsert/csvdelete/csvflush/csvreload 等，`buildin_csv.c`）：NPC 腳本直接讀寫 CSV 檔當資料庫，有快取、需 csvreload。這是 auriga 標誌性擴充，日本私服圈用它做活動/排行資料。
- **sqlquery**：腳本直接下 SQL。
- **內建 httpd + CGI**（`src/common/httpd.c`、`httpd/index.html`、`tool/cgi/`）：login/map 內嵌 web 介面查狀態。
- **journal**（`src/common/journal.c/.h`）：CRC32 + tick + timestamp 的寫入日誌、rollforward 回復——和我們已落地的 journal+增量 snapshot 是同一個機制，互相印證。
- **grf_protected**（`src/common/grf_protected.c`）：GRF 保護/驗證，有專門測試 `tests/test_grf_protected.c`。
- **converter**：txt↔SQL 存檔互轉的獨立工具群。
- **單元測試 + CI 矩陣**：`tests/` 11 個 test_*.c（cashshop/db/md5/pc_ui/searchstore/status_calc_ctrl/stylist/utils…），`.github/workflows/` 10 條（Windows MSVC 2022/2026、Linux GCC/Clang、macOS Clang × build/unit-test）。
- **AI 協作規範**：repo 根有 `AGENTS.md` + `.agents/`（project/coding/build/git/workflow 分檔）、`CLAUDE.md` 為其連結；近期 PR 有 codex 參與（#109）。這是活專案在用 AI 維護的證據，也是一種可借的 repo 組織形狀。

## 3. 腳本語法與 rAthena 差異

內容規模：`script/` 389 檔、656,057 行（.sc 副檔名），分類 `npc/{town,quest,job,event,gvg,memorial,misc}`、`monster/`、`warp/`、`mapflag/`、`function/`、`sample/`。城鎮腳本完整（光 `npc_town_verus.sc` 就 23,397 行）。Header 行形狀與 rAthena 同族（tab 分隔：地圖座標、型別、名稱、sprite/參數），實測型別分布：script 5,885、monster 3,753、mapflag 1,765、warp 1,607、shop 201，另有 `duplicate(名稱)` 大量使用（town 內 627 處）、`script(CLOAKED)` 179、`script(HIDDEN)` 106。

與現代 rAthena 的語法差異（舊 Athena 形狀）：

- 賦值用 `set 變數,值;` 指令形狀（rAthena 現代寫法是 `變數 = 值;`），迴圈寫 `for(set '@i,0; '@i<'@size; set '@i,'@i+1)`。
- 區域變數前綴是 `'@`（rAthena 是 `.@`），陣列元素存取 `'@max['@i]`。
- 全域函數定義形狀 `function script 名稱 { ... }`（`script/function/function_global.sc`），以 callfunc/callsub 呼叫、getarg 取參。
- switch 存在且常用；bonus/bonus2/bonus3/bonus4（無 bonus5，我們反而多一個）。
- 內容語言日文、編碼 **Shift-JIS/CP932**（`AGENTS.md` 明令不得轉 UTF-8 保存）。這是相容上最大的一堵牆，見第 6 節。

內建函數全表：`src/map/script.c` 的 `buildin_func[]` 共 **361 個**。與我們 `script_d.lpc` 的 known_commands 185 個比對：重疊 114、auriga 獨有 247、我們獨有 71（instance_*、rebirth、eaclass、explode、petcapture 等 rAthena 現代形狀，auriga 用 md*/adoption 等舊名）。auriga 獨有中值得排進相容清單的（依通用價值）：

- 流程/資料：callfunc、callsub、getarg/getargcount、setarray/cleararray/copyarray/deletearray/getarraysize/getelementofarray、getstrlen/strstr/substr/strescape、debugmes、printarray。
- NPC/地圖：dynamicnpc、cloakonnpc/cloakoffnpc、hideonnpc/hideoffnpc、npcwalkto/npcwalkwait、setnpctitle/setnpcdisplay/setnpcspeed/setnpcgroup、getnpcposition、waitingroom 全族（delwaitingroom/kickwaitingroom/getwaitingpcid/warpwaitingpc…）、areawarp/mapwarp、setcell/areasetcell、checkmapflag/setmapflag/removemapflag。
- 玩家/UI：mesalign/mespos/messize、openbook/openupgrade/openrefineui/opendressroom/openbuyingstore/openstylist、camerainfo、navigateto、viewpoint/viewpointmap、showevent/showdigit/showmessage、questinfo 全族、itempreview、setfont。
- 系統：achievement/achievement2、sysmail、searchstores、getrandombox/getrandommob、produce/making、repairitem、successrefitem/failedrefitem/downrefitem、getrefinecost、sc_ison/sc_onparam/sc_start3/sc_starte/getscrate、mobuseskill/npcskillattack 等技能驅動族、areamonster/areakillmonster、setmobhp/getmobhp。
- 不建議相容的：csv* 13 個、sqlquery、gmcommand（見第 5 節理由）。

## 4. db 格式與 rAthena/Hercules 差異

`db/` 共 69 個 txt/lua，形狀是**舊 Athena 位置式 CSV**，與 rAthena 現代 YAML、Hercules libconfig 都不同：

- `item_db.txt` 14,894 行：22 欄位置式（ID,Name,Jname,Type,Price,Sell,Weight,ATK,DEF,Range,Slot,Job,Gender,Loc,wLV,eLV,View,Refine,{UseScript},{EquipScript},{UnEquipScript}）。注意 Job 是數字位元遮罩（如 2074075135），script 欄位是大括號包住、**內含逗號**。
- `mob_db.txt` 6,088 行：約 58 欄位置式，掉落是 Drop1id/Drop1per…DropCardid 攤平欄位，Mode 是數字（如 149），Element 是數字編碼（如 23）。
- `skill_db.txt` 1,844 行，且技能拆四檔：skill_db + skill_cast_db + skill_require_db(+2) + skill_unit_db + skill_tree；另有 job_db1/job_db2/job_db2-2、job_hp_db/job_sp_db、exp/exp_guild/exp_homun 分檔。
- `quest_db.txt` 3,339 行。
- **覆寫分層**（最值得借的組織法）：`db/pre/*_pre.txt`（前置覆寫）＋主檔＋`db/addon/*_add.txt`（後置追加），程式碼以固定順序載入（`src/map/itemdb.c` 載入 pre→主→addon）；設定同理：`conf/*_auriga.conf` ＋ `conf/import/*_conf.txt`（運維差分，預設空檔）。使用者改資料不用動上游檔案，升級不衝突。
- **Lua db**（8 檔）：packet_db.lua（3,529 行封包表）、achievement_db.lua、achievement_level_db.lua、cashshop.lua、emotion_pack.lua、stylist_db.lua、item_randopt_db.lua、enumvar.lua（常數表）。由 `conf/lua_auriga.conf` 列清單載入。形狀是 Lua table literal 與函數呼叫（`p(0x0064,55)`）混用。
- conf 形狀：`key: value` 冒號分隔、`//` 註解、yes/no 布林；`conf/battle_auriga.conf` 1,911 行戰鬥設定、`conf/atcommand_auriga.conf` 242 行（指令:GM等級，另支援 `h= help` 別名行與 command_symbol 設定）。
- pre-re/renewal 切換靠 `db/pre/` 目錄與 checkre 指令，而非 rAthena 的 db/pre-re + db/re 雙樹。

## 5. 社群／維護狀態

- CHANGELOG 共 1,635 條，起於 2006-11-21，最新 #1635 於 2026-11-25；光 2026 年 11 月就有 #1622–#1635 共 14 條（searchstore、cashshop、stylist、emotion pack 都是這波）。維護者以 refis 為主，README 列 3 名 collaborators，官方站 auriga.moe.hm、Slack 社群。
- 文件全日文：`doc/` 21 檔（script_ref/db_ref/conf_ref/client_packet/inter_server_packet/lua_ref/item_bonus/save_ref…），README 本體甚至還寫著「工事中」。對繁中使用者是閱讀門檻，但 doc 覆蓋面（封包表、存檔格式、inter-server 協定都有專文）本身是形狀範本。
- CI 五平台 build + unit test（見第 2 節），MSVC 2026 已在列——工具鏈跟得很緊。
- 授權 GPLv2：只借形狀/機制、不搬程式碼，與我們既定原則一致；內容（日文 NPC 腳本）同理不搬。

## 6. 對照 NeolithSharp：借什麼、不借什麼

### 值得借（形狀/機制，依收益排序）

1. **資源覆寫分層**：pre（前置覆寫）→ 主檔 → addon（後置追加）＋ conf/import 運維差分。我們的 resource_d 目前是單一路徑匯入；加一層「使用者覆寫不動上游檔」的載入順序，是私服使用者最有感的升級體驗，且純 LPC 設定可表達、driver 不用改。
2. **封包表資料化**：packet_db.lua 把封包長度/handler/欄位 offset 做成資料表。我們的 mmorpg_proto_define 已是 LPC 設定形狀，可再往前一步：提供一份「封包長度表」資料格式，讓不同 PACKETVER 的長度差異用換表而非改程式處理。
3. **script 指令相容清單擴充**：以 361 全表為基準，優先補 callfunc/callsub/getarg、陣列族（setarray/copyarray/deletearray/getarraysize）、dynamicnpc、waitingroom 族、npcwalkto、setcell、questinfo、sysmail、achievement——這些是日系腳本與部分 rAthena 舊腳本的共同需求。補的同時維持「未知指令載入時 log、執行期明確 error」的既有誠實原則。
4. **新系統的 LPC daemon 形狀**：achievement（資料驅動成就表）、bank（帳號級金庫）、booking（組隊招募板）、searchstore、stylist、cashshop、emotion_pack（租用/無期限分開存的形狀）。等客戶端封包版本跟上時，照「通用引擎原生、遊戲差異 LPC 設定」原則逐個落地；cashshop「購買前全驗證（期間/價格/重量/欄位）再扣款」的順序值得直接學。
5. **buildin 依領域拆檔、status/skill 結算拆檔**的組織法：我們的 script_d 已 185 指令單檔，往 250+ 走時照 buildin_{dialog,item,map,mob,npc,pc,quest} 的分法拆 LPC 模組，避免單檔失控。
6. **converter 形狀**：存檔格式遷移做成獨立工具而非塞進 server；我們 journal/snapshot 格式演進時同理。
7. **repo 工程形狀**：AGENTS.md + .agents/ 分檔給 AI 協作者、doc/ 每個子系統一篇 ref、CI 矩陣含 unit test。我們已有 MMORPG.md/COMPAT 文件習慣，可補「每個 daemon 一篇 ref」的覆蓋。

### 不借（與理由）

- **C11 單體 + 編譯期 PACKETVER**：與跨平台/Android 原生開 server、C# 路線直接衝突；封包版本應是執行期資料（借第 2 點的表、不借編譯期開關）。
- **CP932 編碼**：我們堅持繁中 UTF-8；auriga 資源進來只能轉碼，不能跟著用 CP932 存。
- **Lua 當第二內容語言**：auriga 自己也只拿 Lua 讀 db；我們 LPC 已是內容語言，再加 Lua 只會分裂。Lua db 的「資料」可相容讀取（見下節），但不引入 Lua 直譯器進 driver。
- **csv*/sqlquery 腳本指令**：腳本直接寫檔/下 SQL 繞過持久化層與權限模型；等價需求用 LPC daemon + journal/snapshot 表達。相容層若要支援，只做唯讀 csvread 形狀的對映評估，不做寫入。
- **內建 httpd 塞進 login/map**：攻擊面與職責混雜；狀態查詢走既有封包/管理指令即可。
- **位置式 txt db 當主格式**：欄位靠位置、數字遮罩（Job 2074075135、Mode 149）不可讀；YAML（rAthena）/libconfig（Hercules）形狀優於它。txt 只做相容讀取。
- **txt/MySQL 雙存檔後端**：我們 journal+snapshot 已覆蓋崩潰回復；多後端是維護乘數，Android 場景也不需要 MySQL。

## 7. auriga 資源相容評估（現有通用解析能否吃）

| 資源 | 形狀 | 現況 | 缺什麼 |
|---|---|---|---|
| conf/*.conf | `key: value`、`//` 註解、yes/no | **可吃**：mmorpg_parse_kv separator=":"、comment="//"；scalar 型別推斷含 yes/no 需確認（YAML 1.2 不作 bool，kv 沿用同推斷時 yes/no 會是字串，LPC 層轉換即可） | atcommand 的 `h= help` 別名行（無冒號）會丟錯，需 LPC 前處理或 kv 加寬容模式 |
| db/*.txt（mob/skill/quest 等純數字 CSV） | 位置式 CSV、`//` 註解 | **可吃**：mmorpg_parse_table + columns 型別設定；欄位數固定、空欄位補 0 的既有行為正合此形狀 | 欄位對映表要逐檔寫 LPC 設定（mob 約 58 欄、掉落攤平欄位需 LPC 重組成 Drops 陣列、Mode/Element 數字編碼需解碼表） |
| db/item_db.txt | 22 欄，末三欄 `{script}` 內含逗號 | **部分**：COMPAT 已載舊 txt 只讀前 11 欄、script 不執行；主因正是大括號內逗號會被 table 解析切錯欄 | table 解析加「大括號感知」選項（brace 深度內不切分隔符），或 LPC 前處理；屬通用引擎小擴充，不綁 RO |
| db/*.lua（8 檔） | Lua table literal + 函數呼叫 | **不能吃**：無 Lua 資料解析 | 二選一：(a) driver 加通用「Lua table literal 子集」解析（只吃資料、不執行，形狀同 yaml/libconfig 解析器）；(b) 離線轉換工具把 lua db 轉 YAML/JSON 再匯入。packet_db.lua 是函數呼叫形狀，(a) 需額外支援 `p(...)` 呼叫列，或 LPC 用 table 解析逐行拆。建議先 (b) 驗證需求、量大再 (a) |
| script/*.sc header | tab 分隔、型別 script/shop/warp/monster/mapflag/duplicate | **大半可吃**：npc_d 已處理 warp/shop/monster/script，未知型別計數跳過 | duplicate（town 627 處）、script(CLOAKED/HIDDEN)、function、mapflag 需補形狀；duplicate 是最高頻缺口 |
| script 本體語法 | `set` 賦值、`'@` 變數、callfunc/getarg、switch | **部分**：引擎已支援 rAthena 現代形狀；舊形狀未驗證 | script 引擎加舊形狀相容：`set x,v;` 等價賦值、`'@` 等價 `.@`、function script 定義與 callfunc/callsub。屬通用引擎的語法別名層，LPC 指令語意不變 |
| 全部文字資源 | CP932 日文 | **不能直接吃**：解析器 UTF-8 解碼 | 匯入前轉碼步驟：driver 已有 charset 相關 efun（CharsetTables），評估加通用 transcode（CP932→UTF-8）供 resource_d 在解析前呼叫；或離線 iconv 轉換。轉碼後日文內容仍是日文——顯示層繁中是另一回事，不在本評估範圍 |
| 地圖/GAT | 與 rAthena 同族 | **可吃**：mmorpg_parse_grid / map_load format="grid" 的 layout 設定形狀已覆蓋 | 無（auriga 無自有地圖格式） |
| 存檔（txt/SQL） | 自有格式 | 不相容、也不建議相容 | 角色存檔遷移若有需求，照 converter 形狀做離線工具，不進 driver |

總結：**conf 與純數字 db 現在就能吃；item_db 差一個大括號感知選項；script 差 duplicate 與舊語法別名；Lua db 與 CP932 是兩個真缺口**，且都可用「通用解析/轉碼」形狀解，不必把 auriga 專屬邏輯寫進 driver，符合既定協定/資源原則。

## 8. 建議優先序（供下一批挑選，非本批執行）

1. resource_d 覆寫分層（pre/addon/import 形狀）——收益最大、純 LPC。
2. table 解析大括號感知選項 + item_db 全欄位匯入（含 script 欄）。
3. script 舊形狀相容（set/`'@`/callfunc/duplicate）＋指令清單往 250 補（陣列族、dynamicnpc、waitingroom）。
4. CP932 轉碼路徑評估（driver 通用 transcode vs 離線工具）。
5. Lua db 離線轉換工具驗證（先 packet_db + achievement 兩檔）。
6. achievement/bank/booking daemon 形狀（等封包版本需求明確再做）。

誠實保留：本評估為靜態查閱（檔案清單、行數、表頭、CHANGELOG、指令表比對），未編譯/執行 auriga，未驗證其實際行為與效能；commit 活躍度以 CHANGELOG 日期與 HEAD 推斷（depth-1 clone 無完整歷史）；auriga 獨有指令的精確語意未逐一讀 doc/script_ref.txt，補相容前需逐指令查證。
