# Hercules 對照評估

對照基準：Hercules master tarball（只讀參考，位於工作區
reference 目錄；GPL——**只學形狀，不複製程式碼與內容**）。
本文件逐項對照 Hercules 的架構機制與 NeolithSharp 現況，
記錄借／不借與理由、已落地清單、Hercules 資源換過來能吃
多少（db/npc 格式相容結論），以及下一批建議。rAthena 相容
細節見 `docs/COMPAT-rAthena.md`。

一句話結論：Hercules 與 rAthena 同源（Athena 系），差異主要
在**設定與資料格式**（libconfig `.conf` 取代 YAML/CSV 的
多數 db）、**HPM 原生插件**、**封包版本管理方式**。我們的
方向（通用引擎下沉 driver、遊戲邏輯全 LPC、ES2 扁平
mudlib）與 Hercules 的 C 核心 + script 形狀不同，但其
「設定外置、指令分權、資料驅動」形狀已多數借鑒落地；
HPM 插件 ABI 與真 client 封包相容則明確不借（理由見下）。

## 逐項對照

### 1. HPM 插件（src/plugins、src/common/HPM.*）

Hercules 形狀：原生 C 插件（dlopen/LoadLibrary），核心以
HPMHooking 暴露大量 hook 點與符號表，插件可注入自訂資料
（hplugin_data_store）、新增 script 指令/atcommand、攔截
封包；附 sample/httpsample/mapcache 等範例插件，插件需與
核心同 ABI 編譯、資料一致性以 HPMDataCheck 把關。

我們的對應：**不建原生插件 ABI**。擴充點就是 LPC 本身——
新系統寫一個 daemon（`adm/daemons/*_d.lpc`）+ battle_config
設定 + atcommand/script 指令接線，不需重新編譯 driver、
跨平台（含 Android）一致。driver 只提供通用 efun（空間
索引、AOI、戰鬥批次、協定編解碼、libconfig/YAML 解析），
不含遊戲概念，這正是 HPM hook 想達成的「核心不改、功能
外掛」，只是層級不同。

借：插件「自訂資料注入」形狀已由 LPC mapping/存檔
（save_object、journal）天然涵蓋；「插件清單/啟停」形狀
未來可做 mudlib 模組註冊表（daemon 清單 + 設定開關）。
不借：原生 ABI、符號表、hook 攔截封包——維護成本與
Android/五平台一致性不划算，且與「driver 簡潔通用」原則
衝突。

### 2. 腳本引擎（src/map/script.cpp，約 3.3 萬行）

Hercules 形狀：NPC script 編譯為 bytecode，`BUILDIN_DEF`
註冊約 600 個內建指令（doc/script_commands.txt），變數
作用域（全域/角色/NPC/暫時/副本）、label 事件
（OnInit/OnTimer/OnTouch…）、attachrid 等。與 rAthena
script 語法同源，指令集高度重疊。

我們的對應：script_d 自研引擎（LPC 實作）編譯同一語法
子集，`known_commands` 119 個全有 handler；未知指令載入
時明列 unsupported、執行期明確 error（不靜默）。變數
作用域、事件 label、attachrid、instance 變數、refs 寫回
（getmapxy 真形）皆已落地。

借（已落地）：高頻指令缺口補齊（gettime/gettimetick/
getstrlen/substr/atoi/mesf/getequipcardcnt/getitemslots/
getpartyname/getpartymember/openstorage/openmail/
checkvending/checkcart/checkfalcon，段 2）；agitstart/
agitend 的「GM/腳本開關攻城」形狀由 `@woe start/stop`
落地（script 指令 agitstart 本身未加，見下一批建議）。
不借：bytecode 與 C 指令實作形狀——我們的指令 handler
是 LPC，新增指令不動 driver；約 480 個未做指令多屬寵物/
傭兵/元素/單位操作等未建模系統，隨系統落地再補，不先
做空殼。

### 3. 封包版本管理（PACKETVER、packet_db 形狀）

Hercules 形狀：編譯期 `PACKETVER`（src/common/mmo.h，
預設 20190530）+ RE/ZERO 變體，封包長度表
（src/common/packets_len.h 等）與 shuffle/keys 表依版本
切換，clif.cpp 以 packet_db 位置表解析 client 封包——
目標是相容真 RO client 的多個版本。

我們的對應：自有封包格式（adm/protocols.lpc 宣告式
定義 91 個封包，driver 通用編解碼 + LCG cmd 混淆），
**不相容真 RO client**，也沒有版本切換需求：client 是
我們自己的（未來），協定演進靠宣告表加欄位尾綴相容
（如裝備實例 uid 尾欄）。

借：封包定義集中宣告、長度/欄位表驅動的形狀（已是
protocols.lpc 的做法）；shuffle/keys 的「cmd 混淆」概念
以 LCG 形狀借鑒（段 1 已落地）。
不借：PACKETVER 多版本表與真 client 相容——那是另一個
產品方向（需真 client 資產與逐版封包逆向），不在本專案
範圍；若未來要接真 client，應另立專案評估，不在現有
協定層疊床架屋。

### 4. 資料庫抽象（src/common/sql.cpp、char/login 分離）

Hercules 形狀：login/char/map 三 process（另有 api
server），char server 持有角色資料、map 以 inter-server
封包（intif/chrif）存取；持久化以 MySQL 為主，sql.cpp
提供查詢/跳脫/結果集抽象，db2sql 插件把 .conf 資料轉
SQL。

我們的對應：單 process 三 listener（login/char/map）+
可選多 process 分圖（coordinator + map node，warp token
移交、journal 單一寫者）；持久化以 journal + 增量
snapshot（崩潰回復已驗證）+ save_object 為主，**不用
SQL**。帳號/角色/社交/交易/城戰各自 daemon 權威寫入，
形狀上對應 Hercules 的 char 權威 + inter-server 路由
（node_d topic 已預留 social/woe 同步，見缺口）。

借：單一寫者原則、權威分離、崩潰回復（journal 形狀
借自 DGD 評估，見 MMORPG.md）；db2sql 的「資料格式轉換
工具」形狀由 tools/rathena_import.py 承擔（匯入檢查）。
不借：MySQL 依賴與 SQL 抽象層——Android 原生開 server
的目標下，嵌入式 journal 更合適；未來若需外部查詢，
以唯讀匯出（JSON/CSV）形狀提供，不進核心路徑。

### 5. battle config（conf/map/battle.conf + battle/*.conf）

Hercules 形狀：libconfig 分檔（exp/drops/guild/party/
skill/status…20 檔）@include 組合，數百個鍵（倍率
100=1 倍、稅萬分比、guild_castle_invite 等城戰開關），
@reloadbattleconf 熱重載。

我們的對應（已落地，段 2 + 本段）：`adm/battle_config.lpc`
一張 LPC 設定表，同形狀數值語意（倍率 100=1 倍、稅
萬分比），map_d/formula_d/item_d/trade_d/woe_d 真讀取；
`@battle key value` 執行期覆寫、`@reloadbattleconf` 清除
覆寫。本段新增 woe 段（woe_enabled/woe_day/
woe_start_hour/woe_duration_min/woe_emperium_guard/
woe_structure_hp_pct/woe_treasure_base/
woe_pvp_damage_pct），對應 Hercules battle/guild.conf 的
城戰開關形狀。

借：分段設定、倍率/稅率數值形狀、執行期覆寫與重載指令
形狀。未借：改檔熱重載（需檔案監看，現重啟生效，誠實
註明）；數百鍵全表（只加有結算路徑的鍵，不做空設定）。

### 6. atcommand（conf/atcommand.conf、conf/groups.conf）

Hercules 形狀：符號/別名/每指令權限 group，groups.conf
定義權限繼承（inherit）與指令清單，src/map/atcommand.cpp
約 1.2 萬行、數百指令（@item/@warp/@agitstart…）。

我們的對應（已落地）：符號 `@`、別名表、每指令最低
等級在 battle_config；帳號等級 = account 紀錄
group_level 優先、否則 gm_accounts。現有 13 指令：
help/where/time/who/woe（0）、heal（10）、item/zeny/warp/
levelup/jobchange（50）、battle/reloadbattleconf（99）；
@woe 內部再分權（status/warp/treasure 一般玩家，
start/stop 需 99），形狀比照 @agitstart 的 GM 限定。

借：符號/別名/分級形狀。未借：group 繼承模型（等級
門檻已足夠骨架，營運需求出現再加）；數百指令全表
（隨系統落地逐批加，不做空殼）。

### 7. instance / quest（src/map/instance.cpp、quest.cpp）

Hercules 形狀：instance 以 instance_db 定義、script 指令
instance_create/enter/destroy 等管理副本生命週期與
instance 變數；quest 以 quest_db（.conf）定義目標/獎勵，
questlog 封包同步 client。

我們的對應（已落地）：instance_d 副本骨架（定義 LPC
設定、實例地圖註冊、成員 warp、超時清理、instance 變數
同步，七個 script 指令）；quest_d 任務系統（quest_db
YAML 匯入全量 4,821、目標計數/Drops/獎勵、封包同步）。
形狀與 Hercules/rAthena 一致，差異在資料格式（見下節）
與 NPC 複製進實例未做（誠實缺口）。

### 8. db 格式差異（.conf vs YAML/CSV）

Hercules 形狀：多數 db 改 libconfig `.conf`
（db/re/item_db.conf、mob_db.conf、skill_db.conf、
skill_tree.conf、quest_db.conf、castle_db.conf、
item_db2.conf 等），少數仍 CSV txt（guild_skill_tree.txt、
exp_guild.txt、job_db2.txt）；pre-re/re 雙模式目錄；
欄位名與 rAthena YAML 大致同形（Id/AegisName/Name/Type…），
但型別寫法不同（bool、巢狀 group、字串串接），且有
Hercules 專屬寫法（Type:"IT_WEAPON"、Atk/Loc/Job、
SpriteName/Lv/Mode/Drops map、SkillType/Requirements、
Script: <" ... "> 角括號 raw 字串）。

我們的對應（已落地，全量實測）：driver 通用
`mmorpg_parse_libconfig` efun + resource_d
`parse_libconfig/parse_conf_db/parse_libconfig_file`
（@include 跟隨、重複鍵 collect）+ item_d/mob_d/
skill_d/quest_d 的 `load_conf`（LPC `translate_conf`
欄位對映後餵與 YAML 相同的 normalize()，雙路徑並存、
同 id 後載覆寫）。`tools/hercules_import.py` 指向使用者
自己的 Hercules 樹全量量化（不複製內容進 repo）。

**全量量化（2026-12-23，reference 樹，re 模式）**：
db/*.conf + db/re/*.conf 共 **49/49 檔解析成功**
（failures=0，含 mob_skill_db/enchant_db/constants 等
非主要 db；解析段約 2.7s），主要 db 載入與抽查
47 項全過，總牆鐘 8.9s：

| db | 筆數（rows/indexed） | 說明 |
|---|---:|---|
| item_db.conf | 13,182 / 13,182 | Script 6,322、Job 2,065、Loc 5,578、Trade 2,699、Type 明示 8,302（餘預設 Etc） |
| mob_db.conf | 1,759 / 1,759 | Drops 1,307、MvpDrops 101、Mode 1,721 |
| skill_db.conf | 1,170 / 1,170 | SkillType 1,031、Requirements 918、SplashRange 294、CoolDown 241 |
| skill_tree.conf | 128 職 / 1,001 條目 | inherit 解析、NV_TRICKDEAD Exclude |
| job_db.conf | 128 職 | **僅解析量化，未載入 job_d** |
| quest_db.conf | 3,086 / 3,086 | MobId/ItemId 解析成 aegis（先載 item/mob） |
| castle_db.conf | 34 | **僅解析量化，未載入 woe_d**（城戰段處理） |

pre-re 模式同工具實測：48/48 檔解析、item 7,311 /
mob 1,007 / skill 1,168 / tree 1,000 條目 / quest
3,086，failures=0（5.6s；抽查值依 mode 不同）。
筆數少於 rAthena 全量（item 29,356 等）是兩邊 db
完整度差異，非解析遺失——rows 與 indexed 相等。

欄位對映覆蓋（原始列頂層欄位普查）：item 29/32
（未對映 DropAnnounce/KeepAfterUse/OnRentalEndScript）、
mob 28/28（ViewRange->SkillRange 近似）、skill 19/29
（未對映 AfterCastWalkDelay/CastDefRate/CastTimeOptions/
DamageType/Hit/SkillDelayOptions/SkillInfo/
SkillInstances/StatusChange/Unit；Requirements 子集：
SPCost/HPCost/Items/Ammo/WeaponTypes/State 有，
% 消耗/ZenyCost/SpiritSphereCost 無）、quest 5/5。
近似處：Upper 三轉遮罩併入 Normal/Upper/Baby、
SkillData1/2 -> Duration1/2、quest Drops 無持有上限
以 Count 9999 近似、Items 的 Any（任一即可）丟棄。

全量解析抓到並修的通用形狀（driver，不特判欄位名）：
角括號 raw 字串 `<" ... ">`（內含裸引號、至 `">` 結束）、
`*1:` 目標鍵、底線數字 `1_000`、數字開頭鍵名
（1HSwords）、引號鍵名、重複鍵 collect（Drops 同物品
兩機率）、清單分號分隔、值後緊貼 `//` 註解、BOM。

## 已落地清單（Hercules 借鑒）

| 借鑒 | 落地位置 | 批次 |
|---|---|---|
| battle config 倍率/稅率形狀 + 執行期覆寫 | adm/battle_config.lpc、@battle/@reloadbattleconf | 段 2 |
| atcommand 符號/別名/分級 | battle_config + map_d on_atcommand（13 指令） | 段 2、本段 @woe |
| libconfig .conf 通用解析 | driver efun + resource_d parse_conf_db | 段 2 |
| .conf 全量匯入 + 欄位對映 | tools/hercules_import.py、item/mob/skill/quest load_conf、skill_tree load_tree_conf | 雙相容段 1 |
| script 高頻指令缺口 | script_d known_commands 119 | 段 2 |
| 城戰開關/排程設定形狀（battle/guild.conf） | battle_config woe 段 + woe_d | 本段 |
| @agitstart 形狀（GM 開關攻城） | @woe start/stop/schedule | 本段 |
| guild_skill_tree 形狀（GD_ id/MaxLv/前置） | social_d guild_skill_tree（繁中名自寫） | 本段 |
| castle 歸屬/經濟/防禦/寶箱形狀 | woe_d castles（castle_db 形狀） | 本段 |
| instance/quest 生命週期形狀 | instance_d / quest_d | 段 2 前 |

## Hercules 資源換過來能吃多少（相容結論）

| 資源 | 能吃程度 | 說明 |
|---|---|---|
| db/*.conf（item/mob/skill/skill_tree/quest） | **全量載入、結算子集** | 49/49 檔解析、主要 db 全量進同一 normalize（量化見第 8 節），結算覆蓋同 rAthena YAML（見 COMPAT 各表）。job_db/castle_db 僅解析未載入 |
| db/*.conf 其餘（mob_skill/enchant/achievement 等） | **解析可、未載入** | 49 檔全解析成功，但無對應 daemon 欄位對映（mob 技能/附魔/成就系統未建模） |
| db/*.txt CSV（guild_skill_tree 等） | **形狀已對照、未寫匯入器** | guild_skill_tree 形狀已手工對映 social_d 表；通用 CSV db 匯入（mmorpg_parse_table 已有）未接 Hercules 欄位對映 |
| npc/ script 樹 | **語法子集可跑、覆蓋率未量** | 與 rAthena 同語法；119/約 600 指令，未知指令明列不靜默。Hercules npc 樹含大量自有內容（GPL），只作相容形狀參考，不複製進 mudlib |
| conf/ 設定（battle/atcommand/groups） | **形狀借鑒、格式可讀未對映** | libconfig 解析器可讀其檔案（含 @include 跟隨），但數百鍵對映未做（多數無結算路徑）；我們的設定是 LPC 表 |
| 地圖（map_cache/GAT） | **未吃** | 現骨架文字格子；GAT 形狀已在 d/README 預留 mmorpg_map_load grid 格式，未實作匯入 |
| client 封包 | **不相容** | 自有協定，見第 3 節 |

結論：Hercules 資源復用已從「解析可」變成數字——
db .conf 是與 rAthena YAML 並存的第二輸入形狀，全量
載入 failures=0；剩下的是系統面缺口（job/castle 載入、
mob_skill/enchant 等無對應系統、npc 樹覆蓋率），不是
格式面缺口。

## 下一批建議（依收益排序）

1. **script 城戰指令**：agitstart/agitend/getcastledata/
   setcastledata 形狀接 woe_d，讓 rAthena/Hercules 城戰
   NPC script 可跑；守護者召喚（guardian）形狀。
2. **城門擋路與城堡投資**：結構物存活時地形阻擋
   （driver 空間索引加動態阻擋形狀）、經濟/防禦投資
   NPC 與寶箱產出連動。
3. **同盟與公會倉庫**：guild alliance 判定進 PvP、
   公會倉庫（storage 形狀複用）、公會經驗繳納比例
   （battle_config 鍵 + gain_exp 分流）。
4. **battle_config 熱重載**：檔案監看或 @reloadbattleconf
   真讀檔（設定改 LPC 檔後免重啟）。
5. **node 同步**：social/woe 狀態經 node_d topic 同步到
   map node（回覆通道 + sync 廣播），多 process 城戰
   權威一致。
