# rAthena 相容審計

審計基準：commit `cd60e82` 之後對齊批第 2 段的
`mudlib/adm/daemons/script_d.lpc`
（`known_commands`、指令 handler、常數表、變數同步）、
`item_d.lpc`、`skill_d.lpc`、`mob_d.lpc`、`quest_d.lpc` 的欄位
對映（normalize），以及 player 物件介面（`std/char.lpc`、
`feature/*.lpc`）。本文件與同批補上的高頻 npc 指令一起落地；
標「本批新增／修正」者為第 2 段之前不存在或為 stub 的行為
（第 1 段為 commit `807cf8e` 的審計與首批 9 指令）。

全量匯入數字引用既有文件 `MMORPG.md` 的實測（reference 樹、
Renewal 模式、Footer Imports 遞迴），不在本批重測：

| db | 全量筆數 | 來源 |
|---|---:|---|
| item_db（usable + equip + etc） | 29,356 | MMORPG.md「真 rAthena db 全量匯入實測」 |
| mob_db | 2,675 | 同上 |
| skill_db | 1,635 | 同上 |
| skill_tree（entries / jobs） | 1,424 / 175 | MMORPG.md「技能樹匯入與配點」 |
| quest_db | 4,821 | MMORPG.md「任務系統」 |

判讀原則：欄位「支援」= normalize 後保留且有結算或查詢路徑；
「部分」= 保留但結算為子集／近似／只供顯示；「未支援」=
normalize 時丟棄，匯入不報錯、執行期也無效果——這是最危險的
一類（靜默），優先序一節據此排序。npc 指令未知者則相反：
載入時 log 未支援清單、執行期明確 error，不靜默吞掉。

## 總覽

- npc 指令：`known_commands` 現況共 185 個，全部有 handler
  （歷史數字：對齊批第 2 段 96 個、instance 七指令後 103
  個、城戰段 135 個、轉生段 137 個；本批家庭/寵物/通用
  高頻 +48 至 185，見文末段。下述 96/103 為當時數字）。本批新增 33 個真 handler：`deltimer`、
  `checkweight2`、`getequipid`、`getequipname`、
  `getequipisequiped`、`isequipped`、`getareausers`、
  `getmapusers`、`monster`、`killmonster`、`killmonsterall`、
  `countmonster`、`enablenpc`、`disablenpc`、`hidenpc`、
  `doevent`、`donpcevent`、`getvariableofnpc`、
  `setvariableofnpc`、`attachrid`、`detachrid`、`classchange`、
  `getmonsterinfo`、`mapannounce`、`areaannounce`、`showscript`、
  `progressbar`、`atcommand`（少數子指令）、`getitemlist`、
  `explode`、`sc_start2`、`sc_start4`、`rentitem`。96 個之中
  仍有視覺 no-op 與固定回傳 stub，見指令表「部分」列，不得
  以 96/96 誤讀為全相容。
- **引擎變數參照（本批落地）**：script 引擎 handler API 新增
  refs metadata——每個指令呼叫把「哪些參數寫成變數／索引
  變數」以第 5 參數傳給 LPC handler，handler 以
  `([ "value": v, "refs": ([ 參數序: 新值 ]) ])` 回答，引擎
  寫回呼叫者變數（型別 coercion 同賦值、陣列自動擴充、寫入
  非變數參數明確 error）。機制通用、driver 不含任何指令名；
  `getmapxy .@map$,.@x,.@y;` 真形、`explode .@a$,...`、
  `getvariableofnpc .var,...` 皆以此實作。
- bonus：名稱表 75 個（本批 +10 表外高頻；前版文件誤記 68，
  實數 65）。先前「只收集未結算」的
  bAddEff/bAddEff2/bAddEffWhenHit、bHPDrainRate/bSPDrainRate、
  bAddMonsterDropItem/Group、bComaClass、bIgnoreMdefRaceRate、
  bSkillCastRate/bSkillDelay、bAutoSpellOnSkill 本批全部接線
  結算（戰鬥/掉落/技能路徑）；表外名稱仍明確 error。
- 狀態效果（SC）：對映表 39 個（本批 +10 負面/隱匿類），
  表外明確 error。mob 亦有狀態紀錄（硬控停手、SC_POISON
  週期掉血）。
- db 欄位：item MagicAttack/Refineable/View/AliasName/
  WeaponLevel/ArmorLevel/Flags/Delay/Stack/Trade 保留並部分
  結算；skill 逐級數值（SpCost/Cast/Cooldown/Splash/Duration/
  Range/HitCount 依等級取）與 Requires
  HpCost/ItemCost/Ammo/Equipment/State 檢查扣除、Element
  屬性倍率結算；mob MvpExp/RaceGroups/DamageTakenRate 保留
  結算。詳見各表。

## db 欄位覆蓋

### item_db（item_d）

| 欄位 | 狀態 | 說明 |
|---|---|---|
| Id / AegisName / Name | 支援 | 雙索引（id、aegis） |
| Type / SubType | 部分 | slot 推導 fallback、`getiteminfo` type 碼 |
| Buy / Sell | 支援 | 缺值依 rAthena 預設互推（Sell=Buy/2、Buy=Sell*2） |
| Weight | 支援 | 本批起 `checkweight` 與 Weight/MaxWeight 變數真實使用 |
| Attack / Defense | 支援 | 裝備聚合進戰鬥數值 |
| Range | 部分 | 保留並可由 `getiteminfo` 查；武器射程結算未用此欄位 |
| Slots | 支援 | 卡片鑲嵌洞數（item_d insert_card/remove_card，封包 0x00b7/0x00b9）；卡片 EquipScript bonus 彙總、卸卡費用/成功率 LPC 設定 |
| Locations | 部分 | 一物一 slot、優先序取一（無雙持／盾牌配對規則）；`getiteminfo` 回 bitmask |
| Script | 部分 | 使用時執行，指令子集見指令表 |
| EquipScript / UnEquipScript | 部分 | bonus 收集＋副作用執行，bonus 子集見下 |
| MagicAttack | 支援 | 本批新增：進裝備聚合 magic_attack，魔法技能傷害結算；`getiteminfo` ITEMINFO_MAGICATK 可查 |
| Jobs / Classes / Gender | 支援 | normalize 保留並在 equip 路徑檢查拒絕（Jobs mapping/list/string、All/職業名/id，parent 鏈二轉可裝一轉裝備；Classes Normal/Upper/Baby 由職業 class_type 推導（進階系 Upper/養子系 Baby，char_class 隨 set_job 同步）；Gender 角色預設 male、舊存檔相容）。已穿但條件不再符合者加成歸零、不自動卸裝 |
| EquipLevelMin / EquipLevelMax | 支援 | base level 門檻，0/缺 = 該側不限 |
| Refineable / View / AliasName | 部分 | 本批保留：Refineable 缺值依 Weapon/Armor 預設、`getiteminfo` 可查；精煉系統已實作（見「精煉/卡片/組隊/公會/倉庫」段）；View 保留可查（無外觀 sprite）；AliasName 建別名索引可解析（如 Knife_） |
| Flags / Delay / Stack / Trade | 部分 | 本批原形保留；結算子集：Trade.NoSell 商店出售拒絕、Stack.Amount 購買堆疊上限、Delay.Duration 使用冷卻、Flags.NoConsume 使用不消耗。其餘子鍵（NoDrop/NoTrade/NoCart 等）只供查詢 |
| 舊 txt CSV 格式 | 部分 | 只讀前 11 欄（至 Slots），script 欄不執行 |

### mob_db（mob_d）

| 欄位 | 狀態 | 說明 |
|---|---|---|
| Id / AegisName / Name | 支援 | 雙索引 |
| Level / Hp / Sp / BaseExp / JobExp | 支援 | |
| Attack / Attack2 / Defense / MagicDefense | 支援 | Attack2 保留，結算以 Attack 為主 |
| Str / Agi / Vit / Int / Dex / Luk | 部分 | 保留；戰鬥公式未逐項使用六圍 |
| Size / Race / Element / ElementLevel | 支援 | bonus 條件選擇器（bAddRace 等）以此比對 |
| WalkSpeed | 部分 | 保留；移動節奏為骨架設定 |
| AttackRange / SkillRange / ChaseRange / AttackDelay | 支援 | 主動怪 AI 設定來源 |
| Ai / Modes | 部分 | Ai 型別 bit 表解碼＋Modes 覆寫為 flag；行為結算為 guard/chase 子集 |
| Class | 支援 | Normal/Boss/Guardian，供 bAddClass 等比對 |
| Drops[{Item, Rate}] | 部分 | Rate 萬分比擲骰；StealProtected、RandomOptionGroup 子欄位保留查詢未結算 |
| MvpDrops[{Item, Rate}] | 部分 | 同上保留；MVP 判定與發放為子集 |
| MvpExp | 支援 | 本批新增：Class Boss 或 Modes mvp 時額外 base exp 給擊殺者，MvpDrops 併入掉落擲骰 |
| RaceGroups | 支援 | 本批新增：bonus 種族條件（bAddRace/bExpAddRace 等）除 Race 外亦比對群組名 |
| DamageTakenRate | 支援 | 本批新增：受傷倍率百分比（缺值 100），普攻/技能/反傷結算皆乘 |
| JapaneseName / AttackMotion / DamageMotion | 部分 | 保留查詢；無動作時間模型 |

### skill_db（skill_d）

| 欄位 | 狀態 | 說明 |
|---|---|---|
| Id / Name / Description / MaxLevel | 支援 | Name 為 aegis 名（如 SM_BASH） |
| Type | 部分 | 保留；Magic 走魔攻池結算，其餘物理；效果分類以 TargetType 與 LPC 對映表為準 |
| TargetType | 支援 | Attack/Support/Ground/Self/Trap 分類；Trap 為地面區定身結算（HT_ANKLESNARE） |
| Range | 支援 | 逐級值依施放等級取；-1（武器射程）對映為近戰射程設定值 |
| CastTime / FixedCastTime | 支援 | 本批逐級：兩者相加依等級取，再套 bCastRate/bSkillCastRate |
| Cooldown / AfterCastActDelay | 支援 | 本批逐級：取大依等級取，再套 bDelayRate/bSkillDelay |
| SplashArea | 支援 | 本批逐級 Area 依等級取，作濺射半徑（目標分類亦依等級） |
| Duration1 / Duration2 | 部分 | 本批逐級保留；Duration1 地面/狀態持續依等級取，Duration2 只保留 |
| Requires.SpCost | 支援 | 本批逐級依等級取，套 bUseSPrate/bSkillUseSP |
| Requires.HpCost | 支援 | 本批新增：逐級，施放前檢查（HP 須大於消耗）並扣除 |
| Requires.ItemCost | 支援 | 本批新增：逐項檢查持有並扣除（Level 門檻形狀支援） |
| Requires.Ammo/AmmoTypes | 支援 | 本批新增：Ammo 欄裝備檢查、類型比對、扣除數量 |
| Requires.Equipment | 支援 | 本批新增：右手武器 SubType 比對 |
| Requires.State | 部分 | 本批新增：Hiding/Cloaking/Riding/Falcon/Cart/Wug/Dragon 對映 option 位元或同名 SC；未知狀態拒絕施放 |
| Element | 支援 | 10 屬性 x 4 級完整表在 formula_d（rAthena 形狀近似，見 docs/FORMULAS.md）；普攻武器屬性（bAtkEle）與技能屬性共用，負值吸收夾 0 |
| HitCount | 支援 | 本批新增：逐級段數逐段結算（負值取絕對值），上限 20 段 |
| Knockback / CastCancel | 部分 | 保留查詢；擊退與詠唱打斷未建模 |
| 技能效果本身 | 部分 | LPC 對映表（damage/heal/ground/status）＋未對映 Attack 預設 damage、Ground 預設 ground，其餘拒絕施放 |

逐級欄位正規化為 dense 清單（未定義等級沿用前一級、首級
未定義沿用第一個定義值）；scalar 欄位保留第 1 級值供既有
讀者，施放結算一律走逐級查詢。

### skill_tree（skill_d）

| 欄位 | 狀態 | 說明 |
|---|---|---|
| Job / Inherit | 支援 | 繼承遞迴解析，自身條目覆蓋繼承 |
| Tree[].Name / MaxLevel | 支援 | MaxLevel 0 移除條目（rAthena 語意） |
| Tree[].Exclude | 支援 | Exclude 條目不被繼承 |
| Tree[].BaseLevel / JobLevel | 支援 | 配點 gate 檢查 |
| Tree[].Requires[{Name, Level}] | 支援 | 前置技能等級檢查 |

skill_tree 是五個 db 中覆蓋最完整者；缺口在周邊：職業 id 到
樹名的對映、技能點取得（升級配點）不在 skill_d 內。

### quest_db（quest_d）

| 欄位 | 狀態 | 說明 |
|---|---|---|
| Id / Title | 支援 | |
| TimeLimit | 支援 | 逾時任務自動失效，checkquest 回 -1 |
| Targets[{Mob, Count}] | 支援 | 擊殺計數、封頂；Count 0 跳過（rAthena 語意） |
| Targets[{Race, Size, Element, MinLevel, MaxLevel, Location}] | 支援 | 無 Mob 時以過濾條件比對 |
| Drops[{Mob, Item, Count, Rate}] | 支援 | 擊殺擲骰、Count 為持有上限 |
| Rewards{BaseExp, JobExp, Zeny, Items} | 部分 | 非 rAthena 欄位，是本專案 LPC 擴充，只供任務列表顯示；獎勵發放仍由 npc script 做，同 rAthena |

## npc 指令覆蓋

`known_commands` 現況 185 個（下表為對齊批第 2 段 96 個
時的分組，後續 instance/組隊公會/城戰/家庭寵物等新增
見各段與文末）。未列出的指令（傭兵/元素等）載入時 log、
執行期 error。

| 分組 | 指令 | 狀態與落差 |
|---|---|---|
| 對話 | mes next close close2 menu select input end | 支援；close/close2 行為相同；事件 context（OnInit/OnTimer）中等待類為 no-op |
| 物品 | getitem delitem countitem getitemname | 支援；getitem 不查負重（查負重是 script 的 checkweight 職責，同 rAthena） |
| 負重 | checkweight checkweight2 | checkweight 真實負重判斷（背包總重＋新增 ≤ MaxWeight 20000＋有效 STR×300，新堆疊需空格）；checkweight2 本批新增多件組形（item,amount 成對） |
| 移動／存檔點 | warp savepoint | warp 支援；savepoint 本批新增，寫入角色 respawn 點並持久化 |
| 回復 | heal itemheal percentheal | 支援（hp,sp 雙參數）；itemheal 套 bAddItemHealRate |
| 職業／經驗／技能 | jobchange getexp getskilllv skill | jobchange/getexp 支援；getskilllv、skill 本批新增（id 或 aegis 名；skill 等級 clamp 至 MaxLevel、0 為移除、暫時 flag 明確 error）；getexp 不觸發升級結算 |
| 查詢 | strcharinfo getcharid readparam getiteminfo getmapxy getnpcinfo getequipid getequipname getequipisequiped isequipped getmonsterinfo getmapusers getareausers countmonster getitemlist explode | strcharinfo 只支援 0/3、getcharid 只支援 0/3；getmapxy 變數參照真形支援（見下）；裝備查詢以 EQI_* 常數指定欄位；getitemlist 填 @inventorylist_*；explode 參照陣列 |
| 廣播 | announce dispbottom npctalk mapannounce areaannounce showscript | 部分：送聊天封包／地圖／區域廣播；announce 的 bc_* 範圍參數被忽略；showscript 以聊天封包呈現（無頭上文字） |
| 視覺 | emotion cutin specialeffect specialeffect2 skilleffect progressbar | 特效 no-op 回 0；progressbar 視覺 no-op 但語意等待（對話 suspend、事件 no-op） |
| 狀態效果 | sc_start sc_start2 sc_start4 sc_end | 部分：39 個 SC 對映 flat 加成＋到期記錄；sc_start2/4 的 val2..val4 保留、rate 萬分比成功率；近似而非 rAthena 公式；表外 error |
| 選項位元 | setoption checkoption | 本批新增、部分：bit 存 char-temp 狀態並可讀回；無推車／獵鷹／騎乘機制與 client 封包；bit 值為本 daemon 內部常數（OPTION_CART 等命名常數是契約，rAthena 原始 bit 值不是） |
| 計時 | sleep sleep2 addtimer deltimer initnpctimer startnpctimer stopnpctimer | sleep/sleep2 對話中 suspend 喚醒、事件中 no-op；addtimer 本批實作：`addtimer ms,"Label"` 或 `"Npc::Label"`，排程時驗證 label 存在（未知即 error），到期以排程者玩家 context 跑 label；deltimer 本批新增（label/Npc::Label/id 移除待觸發） |
| 任務 | setquest checkquest completequest erasequest changequest questprogress questgoal | 支援；checkquest 的 PLAYTIME/HUNTING mode 參數接受但回綜合狀態；questprogress/questgoal 為本專案擴充 |
| 裝備 bonus | bonus bonus2 bonus3 bonus4 bonus5 | 部分，見 bonus 一節；只能宣告在 EquipScript |
| 精煉查詢 | getrefine getequiprefinerycnt getequipweaponlv getequiparmorlv | 支援：回穿著實例真實精煉值與 WeaponLevel/ArmorLevel（未裝備回 0） |
| 隨機 | rand | 支援（一參數與區間兩形） |
| 召喚／清除 | monster killmonster killmonsterall | 本批新增：monster 召喚（event label 擊殺觸發、數量上限 100）、killmonster 依 event 清除、killmonsterall 全清，皆無獎勵；未載入地圖仍登記可 count/kill |
| NPC 狀態／事件 | enablenpc disablenpc hidenpc doevent donpcevent getvariableofnpc setvariableofnpc | 本批新增：disabled 不可對話/不觸發、hidden 不可對話但事件照跑；doevent 帶玩家、donpcevent 無玩家；跨 NPC `.` 變數讀寫 |
| 玩家切換／職業 | attachrid detachrid classchange | 本批新增、部分：attachrid 切至線上玩家（離線回 0）、detachrid 還原；classchange 同 jobchange（無 sprite-only class，形狀近似）且檢查 job 合法 |
| 物品進階 | rentitem | 本批新增、部分：給物品到期 call_out 回收（玩家物件存活期間；produce 未做，明確 error） |
| GM 指令 | atcommand | 本批新增、部分：支援 @heal/@where/@warp/@item/@jobchange/@zeny，其餘明確 error 列支援清單 |

### 本批新增指令的語意細節

- `readparam(參數)`：參數可為 bonus 名常數（`bStr`、`bAtk`
  等）、`bBaseLevel`/`bJobLevel`/`bClass`/`bBaseClass`/
  `bZeny`/`bWeight`/`bMaxWeight`/`bSkillPoint` 常數，或字串
  名（`"Str"`、`"BaseLevel"`）。六圍回有效值（基礎＋裝備
  bonus）；atk/def 為基礎＋聚合；matk/hit/flee/critical 為
  骨架近似（基礎屬性折算＋聚合）；未知參數 error。第二參數
  指定他人 char_id 明確 error（未支援跨角色查詢）。
- `getiteminfo(物品, type)`：ITEMINFO_* 常數 0 買價、1 賣價、
  2 類型碼、3 maxcharges(0)、4 sex（0 不限/1 男/2 女）、
  5 裝備位置 bitmask、6 重量、7 攻擊、8 防禦、9 射程、
  10 洞數、11 view、12 equip_level_min、13 weapon_level、
  14 equip_level_max、15 magic_attack、16 armor_level、
  17 refineable。未知物品回 -1（rAthena 形）；其餘 type
  明確 error，不猜值。物品可用 id 或 aegis/alias 名。
- `getmapxy`：rAthena 變數參照形 `getmapxy .@map$, .@x, .@y;`
  （可加第 4 參數 BL_PC/BL_NPC）本批以引擎 refs 機制支援
  真形寫回；前三參數非變數時明確 error。函式形擴充保留：
  `getmapxy()`/`getmapxy(field)`/`getmapxy(type,field)`。
  玩家座標取空間索引 entity 位置，未放置時回呼叫端提供的
  x/y 或 0；NPC 座標取 npc_d 放置資料。
- `explode .@parts$, "a:b", ":"` 參照陣列寫回、回段數；
  `getitemlist` 填 `@inventorylist_id/idx/amount/equip/
  refine/identify/attribute/card1..4/expire/bound`（實例真值，裝備逐件一列）、回堆疊數。
- 裝備查詢欄位以 `EQI_*`、怪物欄位以 `MOB_*`、物品欄位以
  `ITEMINFO_*` 命名常數指定；編號為本 daemon 內部常數
  （同 OPTION_* 慣例），rAthena 原始編號不是契約。
- `monster "map",x,y,"name",mob_id,amount{,"Npc::Label"}`：
  回最後一隻 entity_id；event label 於擊殺時以擊殺者 context
  觸發；script 召喚怪不重生。`attachrid` 切換後對話 conn
  不變、指令作用於被 attach 玩家，`detachrid` 還原。
- `getnpcinfo(type{,"NpcName"})`：type 以 `NPC_NAME`/
  `NPC_MAP`/`NPC_X`/`NPC_Y`/`NPC_DIR`/`NPC_CLASS` 常數
  指定，資料來自 npc_d 放置表；item/equip script 回其合成
  名（`item:<aegis>`）與玩家地圖、座標 0。未知 NPC／type
  error。
- `skill`/`getskilllv` 的技能參照可用 id 或 aegis 名；
  `getskilllv` 未學或不在 skill_db 皆回 0（同 rAthena，
  無法區分兩者）。

### script 變數同步

每段 script 執行前後與 player 物件同步（sync_in/sync_out）：

| 變數 | 讀 | 寫 | 說明 |
|---|---|---|---|
| Zeny / Hp / Sp / Class | 支援 | 支援 | 寫回 player 並持久化 |
| MaxHp / MaxSp / BaseExp / JobExp / Str..Luk | 支援 | 不支援 | 衍生值，寫入下一段被覆寫 |
| BaseLevel | 支援 | 不支援 | player 無 level setter（本批前已如此） |
| JobLevel | 支援 | 不支援 | 同步角色真值 job_level（std/char）；script 寫入下一段被真值覆蓋。二轉轉職官靠它把關（JobLevel 40） |
| BaseClass | 本批新增 | 不支援 | 由 Class 推導（二轉→一轉對映表為 LPC 設定）；jobchange 時同步更新 |
| SkillPoint | 本批新增 | 不支援 | 讀 player 技能點；player 無任意設定介面 |
| Weight / MaxWeight | 本批新增 | 不支援 | 依背包與負重公式計算 |
| StatusPoint | 未支援 | 未支援 | 無來源，未設定時讀為 0 |

變數作用域（`.@` frame、`.` per-NPC、`@` char-temp、裸名
char 永久、`#`/`##` account、`$@`/`$` 全域、`'` instance）
由引擎 prefixes 對映到 LPC 儲存，instance 作用域目前只是
per-dialogue 暫存，無 instance 系統。

常數表：Job_* 涵蓋一般一/二轉、三轉、四轉、轉生進階系
（4001..4021）、養子系（4023..4043）與擴充職業（槍手 24/
忍者 25/跆拳道系 4046..4048/影狼 4211/朧 4212/叛亂者
4215）；超級初心者/召喚師/擴充四轉常數未定義，script 讀到
未定義裸名為 0——這是靜默落差，轉職類 script 需特別注意。
Upper 變數（0 一般/1 進階/2 養子）與 eaclass() 位元遮罩
（EAJL_UPPER/2_1/2_2/BABY/THIRD）已同步。bc_*、EAJL_*、
PLAYTIME/HUNTING、EQI_*/MOB_*/ITEMINFO_*、
RC_*/Ele_*/Size_*/Class_*/Eff_* 選擇器
與 SC_*/b* 名稱皆有對映。

## bonus 覆蓋

EquipScript 以 bonus/bonus2..bonus5 宣告，script_d 收集、
item_d 聚合。名稱表 75 個（參數個數依 bonus 種類而異，
handler 只檢查上限不強制等值，如 bonus3 bAddEff 兩參數、
bonus3 bAutoSpell 三參數皆可）：

- flat 聚合（38）：既有 36 個（六圍、bAtk/bMatk/bDef/bMdef
  及 Rate、bMaxHP/SP 及 rate、bHit/bFlee/bCritical/bAspd/
  bSpeedRate/bCastRate/bDelayRate/bUseSPrate/regen/heal/
  long/short/crit atk rate 等）＋本批 bDoubleRate（雙擊
  機率百分比，普攻追加同額傷害）、bShortWeaponDamageReturn
  （近戰反傷百分比）。bCastRate/bDelayRate/bUseSPrate 本批
  接線施放結算（先前只聚合）。
- 條件聚合（bonus2 形）：既有 bSkillAtk、add/sub
  race/ele/size/class、bMagicAddRace/bMagicAddEle、
  bExpAddRace/bDropAddRace、bAddItemHealRate、
  bIgnoreDefRaceRate；本批新增/接線 bIgnoreMdefRaceRate、
  bIgnoreDefClassRate、bIgnoreMdefClassRate（無視防禦折減
  mob def/mdef）、bSkillCastRate/bSkillDelay（該技能詠唱
  百分比/冷卻毫秒增減）、bCritAddRace、bHPGainValue/
  bSPGainValue（擊殺回復）、bComaClass（機率千分比使相符
  階級 hp 降至 1）、屬性別名 bAtkEle/bDefEle/bMagicAtkEle
  歸入既有條件池。種族條件含 RaceGroups 群組比對，選擇器
  可用 RC_* 常數或字串名。
- 機率/掉落 entry 結算（本批接線）：bAddEff（命中對目標
  施加 SC，bonus4 可帶持續毫秒）、bAddEff2（對自身）、
  bAddEffWhenHit（受擊對攻擊者）、bHPDrainRate/
  bSPDrainRate（bonus2 機率千分比,吸取傷害百分比）、
  bAddMonsterDropItem（bonus3 物品,機率萬分比；bonus4 加
  種族選擇器）、bAddMonsterDropItemGroup（群組表為 item_d
  LPC 設定 IG_Recover/IG_Potion/IG_Food/IG_Ore）、
  bAutoSpell（普攻 proc）、bAutoSpellWhenHit（受擊 proc，
  本批接線）、bAutoSpellOnSkill（bonus4 觸發技能,施放技能,
  等級,機率千分比；防遞迴 guard）、bSkillHeal/bSkillUseSP。
  機率擲骰走 map_d 確定性 combat_seed 序列。
- 表外名稱明確 error 並 rollback 裝備，不靜默忽略——真
  item_db 全量裝備時這類裝備會裝不上，需逐批擴表。

SC 對映 39 個（SC_BLESSING、SC_ANGELUS、SC_FOOD_*、負面
SC_POISON/SC_STUN/SC_FREEZE/SC_SLEEP/SC_STONE/SC_BLEEDING/
SC_BURNING/SC_CONFUSION/SC_HIDING/SC_CLOAKING/SC_COMA 等）：
val1 乘上 LPC 設定倍率折成 flat 加成或只記錄到期，
val2..val4 原樣保留。mob 狀態結算：硬控（STUN/SLEEP/
FREEZE/STONE）停手、SC_POISON 每 2 秒扣 max_hp 1% 不致死；
玩家負面 SC 多為記錄形狀。增益技能走 status kind 真結算；
與 rAthena 精確效果（ASPD、移速、防擊退）為近似對映。

## 第 3 段：內容 + 公式（普隆德拉周邊）

- 地圖：prontera + prt_fild08/00/01/05/06 + prt_maze01
  共 7 圖（d/ 扁平一圖一目錄，格子由
  `tools/gen_field_maps.py` 固定 seed 生成，非 GAT 複製）；
  warp 網互通含回城、每圖入口守衛繁中 NPC、spawn 分佈；
  map_d 註冊表 + node `NEOLITH_NODE_MAPS` 子集分圖相容。
- 魔物 sample 7 -> 23（普隆德拉生態：波利/瘋兔/綠棉蟲/
  盜蟲/蒼蠅/大嘴鳥/搖滾蝗蟲/蘑菇/毒魔菇/馬林等，繁中名
  + AegisName、屬性/種族/體型/掉落表形狀對齊，數值骨架
  近似）；物品 sample 41 -> 56（掉落雜物/屬性箭矢/陷阱）。
- 商店分工：武器（Weapon Dealer）/防具（防具商人）/道具
  （Tool Dealer + 雜貨商人）/箭矢（箭矢商人），價格 -1 =
  item_db Buy 形狀；MC_DISCOUNT 低買 / MC_OVERCHARGE 高賣
  在 map_d 結算（formula_d 表）。
- 技能 sample 29 -> 45（各職核心：狂擊/霸體、火冰雷箭/
  念力連擊、二連矢/箭雨/定位陷阱、低買高賣/手推車、
  治癒/加速/天使之賜福/天使之護、連續攻擊/隱匿/解毒、
  急救術），狀態/範圍/多段接既有引擎；被動快速回復/
  露天商店只入樹形狀未建模（見 FORMULAS.md）。
- 公式：`formula_d` 集中屬性 10x4、武器體型、命中/迴避/
  暴擊、硬防+軟防/魔防、種族/屬性 bonus 整合，普攻與
  技能共用，確定性 seed 可測；詳見 `docs/FORMULAS.md`。
- SC 對映表 39 -> 41（SC_PUSHCART/SC_ANKLESNARE）；
  bAtkEle/bDefEle/bMagicAtkEle 改真屬性聚合（原別名入
  條件池的 bonus2 形狀仍保留）。
- npc 載入冪等：resource_d load_all 先 reset npc 表再載入
  （直接連續 load_npc 多檔仍 append）。

## 已知缺口優先序

1. **真 npc 樹解析／指令覆蓋率未量**：reference clone 無
   `npc/` 目錄，現有數字皆手寫樣本。拿到真樹後以
   `tools/npc_script_parse.py` 量測，依未支援指令頻率排序
   補齊，比猜測高頻更可靠。引擎變數參照已落地，
   getpartymember 等同類指令可用同一 refs 機制補。
2. **精煉／卡片**：逐件實例模型與 +11..+20 已落地（見
   「逐件裝備實例」段）；缺口為過精煉隨機加成、卡片組合
   （item_combos）、防具精煉 DEF 非線性公式、附魔生成
   （options 形狀與結算已備，生成規則未做）。item_db 全量
   裝備的可用性受 bonus 表外名稱 error 影響（見上）。
   裝備限制已支援，Classes 的 Upper/Baby 已有對應職業
   （轉生/養子系，見文末段）。
3. **職業常數與升級結算**：三轉/四轉/轉生/養子/擴充職業
   常數與職業鏈已落地（見文末段）；getexp 不升級、SkillPoint 不可寫、
   StatusPoint 無來源。2-2 系與其餘三轉試煉待補。
4. **option 機制**：setoption/checkoption 只有狀態位元，
   推車／獵鷹／騎乘與 client 同步未做（Requires.State 已
   以位元檢查）。produce 未做（無 produce_db，明確 error）。
5. **mob/item 進階欄位結算子集**：動作時間、掉落子欄位
   （偷竊保護、隨機選項）、Trade/Stack/Flags 其餘子鍵、
   skill Knockback/CastCancel/Duration2 只保留未結算。
6. **instance**：骨架已落地（見段 2/段 3 節）；缺口為
   NPC 不複製進實例、冷卻、跨 process 實例。組隊/公會/
   倉庫骨架已落地（見下段）；缺口為公會技能/倉庫/城戰、
   組隊物品分享與隊伍聊天封包、跨 process 回覆通道與
   social_sync 廣播（topic 已預留）。

## 逐件裝備實例（新段 1）

- **實例模型**（feature/inventory + item_d 規則）：Weapon/
  Armor 每件獨立實例 `([uid, item_id, aegis, refine 0..20,
  cards, options ({id,value,param}), broken, bound
  none/account/char, bound_account, bound_char, expire])`；
  消耗品/卡片/彈藥/一般物品維持堆疊。uid 序號存 account_d
  journal meta（`next_item_uid`）不重用；map node 以 handoff
  預留 uid 區塊本地分配。背包/倉庫（`storage_items`）/地面
  掉落/商店買賣/script getitem·getitem2（綁定獎勵）/穿脫/
  精煉/鑲卡卸卡全走實例，封包尾端 optional uid 擴充（舊
  client 相容）+ 實例清單封包 0x00c4/0x00c6。舊存檔
  （bag 計數、equipment slot->aegis、equip_state、倉庫計數）
  自動遷移不遺失；新存檔 equipment 存 slot->uid。
- **精煉 +11..+20**（refine_config LPC 設定）：成功率
  10% 遞減至 0.5%、濃縮 +30%、HD 失敗降級且下限 +10
  保護、一般礦高段失敗損壞（broken，修復後可用；+10 內
  失敗銷毀）、高段材料/費用倍率、+11 起加成雙倍結算。
- **綁定/交易檢查**：item_d `check_transfer` /
  `can_trade_instance`（bound char 拒交易/存倉/丟棄、bound
  account 同帳號可存倉、Trade No* 欄位、穿著/到期檢查），
  供交易段直接使用。options 結算表 option_config（id
  子集，未知 id 保留不結算）。
- 缺口：附魔/隨機選項生成規則、卡片組合、options 明細
  封包（清單僅件數）、uid 區塊耗盡時 time 高位 fallback
  跨 node 理論相撞、倉庫跨 process 回覆通道未接。

## 精煉 / 卡片 / 組隊 / 公會 / 倉庫（段 1）
- **精煉**（item_d `refine_config`，Renewal 形狀）：武器
  等級 1-5 安全值 7/6/5/4/3、防具 4/3；成功率表萬分比
  （+5 60%、+6/+7 40%、+8/+9 20%、+10 10% 骨架一表）；
  材料一般/濃縮（+30%）/HD（失敗降 1 級不破壞），一般與
  濃縮失敗破壞裝備（卡片一併消失），皆 LPC 設定；上限
  +20（+11.. 見「逐件裝備實例」段；BlacksmithBlessing
  未做）。
  加成進結算：武器 ATK 每級依等級 2/3/5/7/8（有
  MagicAttack 者同額 MATK）、防具 DEF 每級 +1（Renewal
  硬防非線性公式近似）。封包 0x00b5/0x00b6；鐵匠 NPC
  繁中對話（安全值/礦石說明、查目前精煉）。
- **卡片**（item_d `card_config`）：Type: Card 鑲入 Slots
  洞、消耗卡片、EquipScript bonus-only 收集併入欄位彙總
  （裝備/鑲卡/卸卡/登入 recalc 同路徑；卡片 script 副作用
  不執行）；卸卡費用 10000、成功率 90%、失敗卡消失裝備
  無損（LPC 設定）。封包 0x00b7-0x00ba；卡片師 NPC 繁中。
  未做：卡片組合 bonus、卡片洞位置限制（武器卡/防具卡
  分類，rAthena 以 Locations 形狀——目前任何卡可鑲任何洞）。
- **組隊**（social_d，持久化 `data/social.o`）：建立/邀請
  （隊長限定、60 秒過期）/接受/拒絕/離開（隊長移交）/
  解散、成員列表封包 0x00bd、經驗分享（同圖半徑 15 格
  線上成員均分、總量每多一人 +20%，LPC 設定；擊殺結算
  接線、各成員持久化並收 0x008b）。邀請為 session 狀態
  （重啟失效）。未做：物品分享、隊伍聊天、等級差限制。
- **公會**（social_d，同存檔）：建立需 Emperium x1（config
  可改/免）、名稱唯一；邀請/接受/離開/解散；職位骨架
  會長/副會長/幹部/成員含 invite/expel 權限、會長調整
  職位；成員列表封包 0x00c0。未做：會長移交（會長不可
  直接離會）、公會技能/經驗結算、公會倉庫、城戰、踢人
  （expel 權限欄位已預留、操作未接）。
- **倉庫**（account_d 帳號紀錄 `storage` 堆疊 +
  `storage_items` 實例，journal 持久化、同帳號共享）：
  開倉費 50/session、容量 600 格（堆疊種類+實例件數，
  LPC 設定）、存入/領出/列表封包 0x00c1-0x00c4、斷線
  關倉；裝備存倉保留 uid/精煉/卡片，綁定與 NoStorage
  已結算。卡普拉職員 NPC 繁中。未做：倉庫密碼。
- **跨 process**：coordinator 為權威寫者；node topic
  `social_party`/`social_guild`/`social_storage` 已註冊
  handler 形狀（coordinator 套用 op）、`social_sync`
  廣播預留。未接：map node client 封包轉送與回覆通道——
  多 process 時各 node social 狀態不互通、storage 在
  remote 模式回不可用（單 process 完整）。
- 內容：礦石 12 + Emperium 入 sample（物品 56->69）、
  鐵匠/卡普拉/卡片師 NPC（scripts 11->14）、礦石上架
  武器/防具店。自帶測試 2565 -> 2712 checks。

## 三轉職業 / 更多城鎮 / Renewal / instance（段 2）

- **三轉職業**（job_d）：二轉 2-2 系（十字軍/武僧/賢者/流氓/
  煉金術師/詩人/舞者，id 14..20）與三轉 13 職（盧恩騎士
  4054、術士 4055、遊俠 4056、大主教 4057、機械工匠 4058、
  十字切割者 4059、皇家禁衛 4066、元素使 4067、樂師 4068、
  舞孃 4069、修羅 4070、基因學者 4071、影武者 4072，跳過
  轉生 _T/騎乘形狀 id）常數、繁中名、上位鏈、HP/SP 成長與
  素質加成（骨架近似）。Renewal 上限逐職：三轉 BaseLv 175/
  JobLv 60/素質 130，一/二轉 99/50/99（LPC 設定，gain_exp/
  配點/存檔夾值皆逐職把關）。轉職條件 BaseLv 99+JobLv 50
  （can_change/third_job_requirements）；三轉轉職官 NPC 繁中
  流程：盧恩騎士（獸人獠牙 x10+誓言考驗）/大主教（四葉
  幸運草 x10+誓言考驗）完整試煉，其餘確認轉職。代表技能
  每職一招入 sample（RK_IGNITIONBREAK/AB_ADORAMUS/
  AB_HIGHNESSHEAL/WL_CRIMSONROCK/RA_ARROWSTORM 等 14 招，
  技能 45->59）走既有 damage/heal/ground/status 結算；技能
  樹三轉繼承二轉（條目 45->59、樹 13->33 職）。缺口：2-2
  系轉職 NPC 流程與專屬技能、其餘三轉試煉、盧恩/魔導機甲/
  精靈等專屬機制、轉生/養子職業、175 後四轉（現行 rAthena
  三轉上限 200/四轉 275，本骨架依 175/60 形狀設定）。
- **城鎮**：依斯魯得（izlude）+東原野 prt_fild07、吉芬
  （geffen）+西原野 gef_fild00，骨架地形固定 seed 生成
  （tools/gen_field_maps.py，非 GAT 複製）；warp 網接
  prt_fild08/prt_fild00 回普隆德拉（warps 14->22）；繁中
  嚮導/守衛 NPC、每城兩家商店（shops 5->9）、原野 spawn
  （spawns 32->42）。缺口：城內建築/室內圖、競技場、法師
  塔等專屬內容未做。
- **Renewal 玩法**（formula_d，詳見 docs/FORMULAS.md）：
  等級差經驗/掉落修正表（LPC 設定，map_d grant_rewards
  接線；MVP 經驗/掉落與裝備額外掉落不套修正）；status
  ATK/MATK、軟防 DEF/MDEF、硬防減傷倍率形狀函式，readparam
  bAtk/bMatk/bDef/bMdef 以此查詢（戰鬥池仍骨架線性扣除，
  量級理由見 FORMULAS 誠實註記）；武器等級精煉加成段 1
  已接線（refine_bonus 進 query_equip_bonus，本段確認）；
  影子裝備六欄位（Shadow_Weapon/Shield/Armor/Shoes/
  Garment/Right/Left_Accessory）與一般裝備同時穿、加成
  同池、EQI_SHADOW_* 常數、sample 影子鎧甲（物品 69->70）。
  缺口：影子裝備精煉/套裝 bonus、裝備等級（ArmorLevel 2
  的精煉/加成差異僅安全值表）、Renewal 硬防百分比減傷
  未進戰鬥池。
- **instance 副本骨架**（instance_d 新 daemon）：定義 LPC
  設定（封印試煉場，模板 prt_maze01、時限 3600s、閒置
  300s）；建立（同擁有者/同隊伍唯一）/進入（擁有者或同
  隊伍、等級門檻）/重置（變數清除、怪重生、時限重計）/
  銷毀（成員送回、清怪、註銷實例地圖）/超時與閒置清理
  （call_out + sweep 確定性掃描）。實例地圖為模板格子+
  spawn 的獨立複本（map_d register/unregister_instance_map）。
  script 指令 instance_create/enter/destroy/reset/id/
  has_instance/warpall（known_commands 96->103）；'var
  instance 作用域接實例變數（segment 進出同步、成員共用）。
  範例副本守衛 NPC 繁中全流程。缺口：NPC 不複製進實例、
  冷卻時間、單人可建立（rAthena 多要求組隊）、銷毀限隊長
  未細分、node 分圖實例只在建立 process。
- 自帶測試 2712 -> 3045 checks（26 檔，新增
  mmorpg_instance）。

## 追最新版批收尾（段 3，2026-12-23）

- **e2e 擴充**（`tools/mmorpg_e2e.py`，連跑兩次全過）：
  Knight 精煉短劍 +1..+3（武器等級 1 安全值 +7 內、成功率
  10000 確定性路徑，ATK 25->31 進結算）、波利卡片鑲入
  （LUK+2；卡片三張上架雜貨商人——此前卡片在世界中無取得
  來源，demo 形狀，魔物卡片掉落列待補）、倉庫存取與同帳號
  共享（Knight 存入紅色藥水、Hero 開倉領出）、Hero+Mage
  雙 client 組隊（建立/邀請通知/接受/列表）打波利經驗分享
  （等級差修正 95% 後總量 +20% 均分，各 base 85/job 22）、
  吉芬 warp 往返（prontera->prt_fild00->geffen->prt_fild00
  ->prontera + 吉芬商店查詢）、副本守衛建立並進入封印試煉場
  （實例地圖 inst1_*、重啟後落點 fallback prontera——instance
  不跨重啟，誠實形狀）、三轉盧恩騎士試煉全流程（種子帳號
  `rune`/RuneHope：騎士 99/50 + 獸人獠牙 x10，測試輔助，
  見 account_d seed 註明；轉職後 job 4054 持久化驗證）。
  段 2 Renewal 等級差修正使舊 e2e 期望過時（經驗 150->142、
  死亡損失 6->5、prt_fild08 warp 表新增 izlude），本段一併
  校正；確定性 `drop_seed` 改 5 使兩次波利擊殺在掉落修正
  （Jellopy 7000->5600）下仍掉 Jellopy。`social.o` 納入 e2e
  存檔隔離。
- **全量驗證（2026-12-23 實測）**：自帶測試 3045/3045
  （26 檔）；FluffOS testsuite 同基線——efuns 508/508 檔、
  12055 checks、唯一 failed check 為 sockets UDP 環境因素；
  operators 28/28（1220）、compiler 84/107（23 為 fail/
  預期失敗 fixture，4624 checks）、crasher 44/44（92）、
  std 27/27（743）、applies 2/2（102）。真 rAthena 全量匯入
  failures=0（item 29,356 / mob 2,675 / skill 1,635 /
  skill_tree 1,424 entries、175 jobs / quest 4,821，10.6s）。
  node 雙 process e2e 全過。單 process e2e 連跑兩次全過。
- **覆蓋率現況**：npc 指令 `known_commands` 103 個全有
  handler（段 2 instance 七指令 instance_create/enter/
  destroy/reset/id/has_instance/warpall 計入；仍含視覺 no-op
  與固定回傳 stub，不得以 103/103 誤讀全相容）。sample 內容
  （resource 載入 log）：物品 70、魔物 23、技能 59、任務 6、
  warp 22、商店 9、spawn 42、script NPC 20、技能樹 59 條目
  （33 職）；地圖 11 張（prontera + 周邊原野/迷宮 +
  izlude/prt_fild07 + geffen/gef_fild00，骨架地形非 GAT）；
  職業初心者/一轉六職/二轉 2-1+2-2 共 13 職/三轉 13 職。
  全量 db 匯入數字同上段（欄位覆蓋見各 db 節，結算子集）。

### 距 rAthena 最新版（Renewal 現行）剩餘缺口

1. **四轉與等級上限**：（段 3 收尾已落地形狀，見文末）
   三轉 200/70、四轉 275/70、13 四轉職業/代表技能/轉職
   官；特性素質結算、四轉試煉、擴充四轉未做。
2. **轉生/養子/擴充職業**：（收尾段已落地，見文末）轉生
   （Upper）/養子（Baby）職業鏈與跆拳道/拳聖/靈媒/忍者/
   影狼/朧/槍手/叛亂者；超級初心者/召喚師/擴充四轉、
   養子建立與養子三轉未做。
3. **城戰/競技場/PvP**：（段 3 收尾已落地骨架，見文末）
   WoE 佔領/寶箱/GvG PvP/公會技能形狀；競技場、BG、
   同盟、公會倉庫、踢人未做。
4. **玩家交易生態**：面對面交易/露天商店/郵件骨架已
   落地（見「交易/露天/郵件 + Hercules 借鑒」段）；拍賣、
   市場搜尋、離線擺攤、組隊物品分享/隊伍聊天封包未做。
5. **逐件裝備實例**：已落地（見「逐件裝備實例」段）；
   附魔生成、卡片組合（item_combos）、影子套裝 bonus
   仍未做。
6. **專屬機制**：盧恩石、魔導機甲、精靈、寵物、傭兵、
   推車/獵鷹/騎乘實體與 client 同步未做（option 僅狀態
   位元）；produce 無 produce_db。
7. **內容量與真樹**：真 npc 樹解析率未量（reference clone
   無 `npc/`）；技能全量 1,635 僅代表性 59 招進 sample 結算，
   其餘靠匯入形狀 + 通用引擎；地圖為骨架地形，非真 GAT/
   室內圖/副本內容；任務 sample 6 個。
8. **協定**：自有封包格式，非真 RO client 相容；跨 process
   social 回覆通道/social_sync 廣播未接（topic 已預留），
   instance 只在建立 process、NPC 不複製進實例。

## 交易/露天/郵件 + Hercules 借鑒（新段 2，2026-12-23）

Hercules（master tarball，只讀對照、只學形狀不複製程式碼/
內容，GPL 注意）對照發現與落地：

- **battle config**（Hercules `conf/map/battle.conf` 分檔
  @include + `battle/exp.conf` base_exp_rate 等形狀）：
  `adm/battle_config.lpc` 一張 LPC 設定表（倍率 100=1 倍、
  稅萬分比），`formula_d`/`map_d`/`item_d`/`trade_d` 真
  讀取——經驗（base/job/mvp）、掉落（總倍率+裝備/卡片
  分項）、精煉加成、死亡懲罰、交易/露天/郵件上限與稅。
  `@battle key value` 執行期覆寫、`@reloadbattleconf`
  清除覆寫（改檔熱重載未接，重啟生效，誠實註明）。
- **atcommand**（Hercules `conf/atcommand.conf` 符號/別名
  + `conf/groups.conf` 權限形狀）：符號 `@`、別名表、每
  指令最低等級在 battle_config；帳號等級 = account 紀錄
  `group_level` 欄位優先、否則 `gm_accounts`（demo hero
  99，正式營運請移除）。聊天封包觸發：@help/@where/@time/
  @who（0）、@heal（10）、@item/@zeny/@warp/@levelup/
  @jobchange（50）、@battle/@reloadbattleconf（99）。
  group 繼承（inherit）未建模，僅等級門檻。
- **db .conf（libconfig 形狀）**：driver 通用
  `mmorpg_parse_libconfig` efun（group/list/array/
  key:value 與 key=value、// /* */ # 註解、字串串接、
  @include 標記保留路徑不自動跟隨、錯誤帶行號）+
  `resource_d->parse_libconfig/parse_conf_db`；
  item_db2.conf 形狀樣本（自寫）解析測試通過，欄位名與
  rAthena YAML 同形可餵同一正規化（全量量化見文末
  「Hercules .conf 雙相容」段）。Hercules HPM plugin
  （src/plugins/HPMHooking）形狀評估：原生 hook 點註冊表
  與本專案「通用下沉 driver、遊戲邏輯 LPC」方向重疊，
  不另建 plugin ABI，LPC daemon 即擴充點（誠實取捨）。
- **npc script 指令差異**：Hercules doc/script_commands
  593 指令 vs 本專案 known_commands（對照時 104，現況
  185，含 Hercules 無的 instance 系列等），高頻缺口補
  gettime/gettimetick/getstrlen/substr/atoi/mesf/
  getequipcardcnt/getitemslots/getpartyname/
  getpartymember（回隊員數，陣列填充未建模）/openstorage/
  openmail/checkvending/checkcart/checkfalcon（後二者
  實體未建模回 0）。其餘指令（傭兵/元素/單位操作等；
  以 593 對照量級計約 408 個未覆蓋，兩邊指令集不完全
  重疊、非精確差集）未做，載入時 unsupported 明列不
  靜默；寵物/家庭指令已於本批補齊（見文末段）。

交易生態（`adm/daemons/trade_d.lpc`，封包 0x00c7-0x00d1）：

- **玩家交易**（0x00c7-0x00c9）：邀請/接受/拒絕、堆疊+
  裝備實例（uid/精煉保留）+zeny 託管、雙方確認鎖定、
  任一改動重置雙方確認（防詐）、鎖定後不可改、原子交換
  前全檢（check_transfer 綁定/Trade、負重、背包格、zeny
  上限，任一不過整筆不動）、取消/斷線全額退回。
- **露天商店**（0x00ca-0x00cd）：開攤/上架定價（實例逐件/
  堆疊整批）/攤位列表/瀏覽/購買（原子扣款移交、賣家
  得款扣 vending_tax 2%、售罄下架）/下架/收攤。線上
  限定的骨架：賣家斷線收攤退回；離線擺攤（autotrade）
  形狀未建模。
- **郵件**（0x00ce-0x00d1）：寄送實例/堆疊/zeny 附件
  （封包單一附件、多附件走 trade_d LPC API）、手續費、
  收件匣/讀信/領附件/退信、過期自動退回寄件者（退信
  再過期進待退回佇列）、NoMail/綁定檢查、未讀通知。
- **持久化**：郵件+待退回佇列存 `/data/trade.o`；託管
  快照每次異動落盤，process 重啟未完成交易/攤位託管
  轉待退回佇列、進圖自動領回不遺失。誠實缺口：託管
  快照與背包存檔非同一原子寫入（極小窗口 crash 理論
  可複製堆疊物品，實例 uid 衝突會重分配保唯一）；
  多 process 本機權威（node 路由未接，remote 不落盤）；
  拍賣/市場搜尋/買店（buying store）未做。
- **驗證**：自帶測試 3298/3298（29 檔，新增
  mmorpg_trade/mmorpg_hercules）；e2e 擴充雙玩家交易
  精煉實例、露天買賣、郵件寄領、@指令權限、@battle
  經驗 100 倍擊殺獎勵 14200（142x100）全通。

## 公會城戰 + 四轉/275（段 3 收尾，2026-12-23）

- **公會城戰骨架**（`adm/daemons/woe_d.lpc` + map_d 接線）：
  兩座城堡（普隆德拉城堡 prtg_cas01、吉芬城堡
  gefg_cas01，`d/` 骨架地形 100x100）、結構物 entity
  （城門/守護石一/二/華麗金屬，mob 形狀不可移動/攻擊）、
  攻城時段 LPC 設定（battle_config woe 段：週六 20:00
  起 120 分鐘預設，woe_day 7=每日；GM `@woe start/stop/
  schedule` 手動開關 + 全服繁中公告）、佔領判定（守護石
  未破時華麗金屬受保護 woe_emperium_guard、破華麗金屬
  者公會佔領、經濟/防禦重置、結構全回復）、寶箱產出
  （基礎 4 + 經濟/10，會長 `@woe treasure` 領取，內容表
  LPC 設定輪替）、守城復活（攻城期間自家城堡死亡城內
  復活）/守城傳送（`@woe warp`）、城戰 PvP 開關（城堡
  地圖 + 攻城期間 + 雙方公會不同才可 GvG 普攻，傷害
  woe_pvp_damage_pct 縮放；非攻城明確拒絕回覆）、繁中
  NPC（城堡管理員傳送/說明）與公告。持久化 `/data/woe.o`。
  誠實缺口：城門不擋路（地形缺口常開）、守護者召喚/
  城堡投資/同盟/公會倉庫未做、寶箱為領取形狀非地面
  entity、技能 PvP 未建模、node 分圖本機權威未同步。
- **公會技能/經驗形狀**（social_d）：guild_skill_tree
  14 招（GD_ id 10000 起、MaxLv/前置，繁中名自寫）、
  技能點 = 公會等級-1、會長配點、公會經驗/升級曲線
  （上限 50）。效果結算（GD_EXTENSION 人數等）與經驗
  繳納來源未接，誠實骨架。
- **四轉/275**（job_d）：13 四轉職業 id 對齊 rAthena
  4252..4264 形狀（龍騎士/機甲神匠/影子十字軍/大魔導師/
  樞機主教/風鷹射手/帝國禁衛/生化學者/深淵追獵者/
  元素大師/審判者/吟遊詩人/女吟遊詩人，繁中骨架譯名）、
  三轉上限對齊現行 rAthena 200/70、四轉 BaseLv 275/
  JobLv 70、素質上限 130、特性素質形狀（POW/STA/WIS/
  SPL/CON/CRT 上限 100、點數隨 JobLv，結算未接）、
  轉職條件檢查（check_fourth_job：三轉 200/70）+
  四轉轉職官 NPC（確認轉職，試煉未做）、代表技能樹
  （每職一招進 skill_db/skill_tree sample，aegis 形狀、
  Id 已真表校準（2026-12-26），結算走既有 damage/ground）。
  經驗曲線續至 275（骨架公式）。擴充四轉（天帝/靈魂
  Ascetic/不知火/夜巡者/超級初心者）未做。
- **Hercules 對照**：完整評估見 `docs/Hercules對照評估.md`
  （HPM 插件/腳本引擎/封包版本/db 抽象/battle config/
  atcommand/instance/quest 逐項借/不借、已落地清單、
  Hercules 資源相容結論、下一批建議）。本段落地其
  battle/guild.conf 城戰設定形狀、@agitstart 形狀
  （@woe start/stop）、guild_skill_tree/castle 資料形狀。
- **覆蓋率現況**：npc 指令 known_commands 119 全有
  handler；sample 內容（resource 載入 log）：物品 70、
  魔物 23、技能 72、任務 6、warp 26、商店 9、spawn 42、
  script NPC 22、技能樹 72 條目（46 職）；地圖 13 張
  （原 11 + 兩城堡）；職業初心者/一轉六職/二轉 13 職/
  三轉 13 職/四轉 13 職。城堡 2 座、公會技能 14 招。
- **驗證（2026-12-23 實測）**：自帶測試 3515/3515
  （30 檔，新增 mmorpg_woe）；FluffOS testsuite 同基線
  ——efuns 508/508 檔、12054 checks、唯一 failed check
  為 sockets UDP 環境因素；operators 28/28（1220）、
  compiler 84/107（23 為 fail/ 預期失敗 fixture，4624
  checks）、crasher 44/44（92）、std 27/27（743）、
  applies 2/2（102）。真 rAthena 全量匯入 failures=0
  （10.8s）。單 process e2e、node 雙 process e2e、
  crash（kill -9 + journal torn tail）e2e 全過。e2e 新增四轉
  龍騎士轉職（種子 dragon/DragonHope 200/70）與城戰
  全流程（建會材料郵寄、雙公會、非攻城 PvP 拒絕、
  @woe start 公告、GvG PvP 傷害、破守護石一/二、
  破華麗金屬佔領公告、@woe status 歸屬、寶箱領取、
  @woe stop）。

## Hercules .conf 雙相容全量匯入（2026-12-23）

rAthena YAML 之外，Hercules libconfig `.conf` 成為第二
輸入形狀，兩路徑並存、同 id 後載覆寫：resource_d
`parse_libconfig/parse_conf_db/parse_libconfig_file`
（@include 跟隨、重複鍵 collect）+ item_d/mob_d/
skill_d/quest_d `load_conf` 與 skill_d `load_tree_conf`
（各 daemon LPC `translate_conf` 把 Hercules 欄位翻成
rAthena 形狀——Type:"IT_WEAPON"->Weapon、Atk/Loc/Job、
SpriteName/Lv/Exp/Mode/Drops map、SkillType->TargetType、
Requirements/SPCost Lv group 逐級、CoolDown/SplashRange
改名、quest MobId/ItemId 解析——再餵同一 normalize()；
driver 只給通用解析，不含遊戲欄位名）。resource_d
`set_path("item_db_conf", ...)` 等五個路徑設定後
load_all 一併載入（預設 "" 停用，YAML sample 不變）。

量化工具 `tools/hercules_import.py`（參數指向使用者
自己的 Hercules 樹，預設 reference；overlay symlink
掛載、不複製內容）：逐檔解析 db/*.conf + db/<mode>/*.conf
計時計筆、主要 db 載入、47 項欄位抽查、failures 明列。
實測（reference 樹）：

| 項目 | re | pre-re |
|---|---:|---:|
| .conf 檔解析 | 49/49 | 48/48 |
| item_db 載入/indexed | 13,182/13,182 | 7,311/7,311 |
| mob_db | 1,759/1,759 | 1,007/1,007 |
| skill_db | 1,170/1,170 | 1,168/1,168 |
| skill_tree | 128 職/1,001 條目 | 128 職/1,000 條目 |
| quest_db | 3,086/3,086 | 3,086/3,086 |
| job_db / castle_db | 128 職 / 34（僅解析） | 同 |
| failures / 總牆鐘 | 0 / 8.9s | 0 / 5.6s |

抽查含兩邊值不同處（Hercules Red_Potion Buy 50、
Poring Hp 60/Exp 36、SM_BASH SP 逐級 8->15、
SM_MAGNUM SplashRange 2/CoolDown 2000、技能樹
Swordsman->Swordman 名對映與 NV_TRICKDEAD Exclude、
quest 1100 MobId 1178 解析 ZEROM）。欄位對映覆蓋：
item 29/32、mob 28/28、skill 19/29、quest 5/5
（未對映清單與近似處見 `docs/Hercules對照評估.md`
第 8 節）。全量解析修的通用形狀：角括號 raw 字串
`<" ... ">`、`*1:` 鍵、底線數字、數字開頭/引號鍵名、
重複鍵 collect、清單分號、緊貼註解、BOM——皆有自帶
測試（mmorpg_hercules，小樣本 data/*_conf_sample.conf）。

誠實缺口：job_db 未載入 job_d、castle_db 未載入
woe_d（僅解析量化）；其餘 .conf（mob_skill/enchant/
achievement 等）解析可但無對應系統對映；conf/ 設定鍵
未對映；npc 樹覆蓋率未量。rAthena 全量匯入同批重測
failures=0（9.8s），YAML 路徑不退步。

## 城戰深化 + 同盟/公會倉庫（2026-12-23）

- **城戰 script 指令**（script_d，known_commands 119->135
  全有 handler）：agitstart/agitend/agitstart2/agitend2/
  agitcheck/agitcheck2（woe_d manual/manual2 + 全服公告，
  已在該狀態回 0）、getcastledata/setcastledata（CD_*
  常數：1 歸屬/2 經濟/3 防禦/4-5 今日投資次數，6 稅率/
  7 金庫/8 佔領時刻/9 守護者強化/10 寶箱為本 mudlib
  擴充形狀；set 後 map_d refresh_castle 同步 entity/城門
  阻擋）、getcastlename、requestguildinfo（送公會資訊
  封包）、guildopenstorage、getguildname/getguildmaster/
  getguildmasterid、guardian（召喚守護者，位置/數值以
  woe_d 槽位設定為準）、getguardianinfo（0 存活/1 HP/
  2 上限/3 強化等級）。atcommand script 另接 @woe/@guild
  真路徑供城堡 NPC 選單。範例 NPC：城戰裁判（agitstart/
  end/check）、城堡管理員加城戰狀態（getcastledata）與
  城堡經營選單（投資/召喚/強化/修復/領金庫）。
- **守護者/城門/投資**（woe_d + map_d）：每城堡 4 槽位
  守護者 NPC（劍士/弓手/法師/騎士，LPC 設定位置/基礎
  HP/攻擊/防禦），歸屬會長召喚（需 GD_GUARDRESEARCH，
  battle_config woe_guardian_require_skill 可關；費用
  woe_guardian_cost）、強化等級 guardian_level（會長付費
  升級上限 10 + GD_GUARDUP，每級 HP/攻擊 +20%）、普攻/
  技能可擊破（同盟/守城方不可攻、被攻反擊 mob_counter；
  無主動索敵 AI，誠實缺口）、佔領清除。城門動態格子
  阻擋：gate_cells 以原生 mmorpg_map_set_blocked 套用，
  城門存活擋路、破門開放、修復/佔領回復再擋，佔領時
  非守城/同盟玩家傳送出城。城堡投資：商業/防禦（費用
  base+目前值*step、增益/上限/每日次數 battle_config
  woe_invest_*；防禦同步結構 HP 上限）、稅收（稅率上限
  woe_tax_max_pct，城鎮 tax_map 商店買入加稅入金庫、
  會長 @woe collect 領取）、寶箱產出表依經濟分級
  （econ>=10/50 加入更高階內容）、修復城門/守護石
  （非攻城、會長付費）。佔領給歸屬公會經驗
  woe_occupy_guild_exp（預設 3000，技能點來源）。
  @woe 子指令：guardian/upgrade/invest/tax/collect/repair。
- **同盟/敵對 + 公會倉庫 + 職位權限**（social_d）：同盟
  邀請/接受/拒絕/解除（會長限定、上限各 3、雙邊對稱
  記錄、解散清理）、敵對宣告/解除、互斥檢查；城戰友軍
  判定（同盟不可 PvP/攻城/打守護者，可守城復活/傳送）。
  公會倉庫存公會紀錄（social.o 持久化，堆疊+實例 uid/
  精煉保留、綁定物拒存、容量 600），職位權限位擴充
  notice/storage/storage_withdraw（成員可存不可領、
  副會長可領；舊存檔依序號補預設），公告（notice 權限）、
  踢除（expel 權限、不可踢會長/自己）、職位權限調整
  （會長）。封包：公會 op 9 踢除/10 同盟邀請/11 接受/
  12 解除/13 敵對/14 解除敵對/15 拒絕/16 公告/17 權限，
  公會資訊 0x00c0 尾端加公告+同盟/敵對名單；倉庫 op
  5-8 公會倉庫開/存/領/關（清單同 0x00c2/0x00c4）。
  @guild 子指令：notice/ally/allyaccept/allybreak/enemy/
  enemybreak/expel/perm/skill。
- **誠實缺口**：守護者無主動索敵（需原生 faction 過濾）、
  WoE2 城堡未建模（agitstart2 共用城堡）、寶箱領取形狀
  非地面 entity、城戰裁判範例 NPC 未做 GM 權限檢查、
  node 分圖 social/woe 本機權威未同步（同前）。
- **驗證**：自帶測試 3715/3715（30 檔，mmorpg_woe/
  mmorpg_social 擴充）；e2e 擴充 script agitstart 開城戰、
  城門阻擋移動->破門通過、守護者召喚 spawn、投資後寶箱、
  同盟 PvP 拒絕、公會倉庫成員領出拒絕->升副會長允許、
  踢除，全通。

## 轉生/養子/擴充職業（收尾段，2026-12-23）

- **職業表擴充**（job_d 46 -> 94 職）：轉生進階系 20 職
  （進階初心者 4001、進階一轉 4002..4007、進階二轉
  騎士領主 4008/神官 4009/超魔導師 4010/神工匠 4011/
  神射手 4012/十字刺客 4013/聖殿十字軍 4015/武術宗師
  4016/智者 4017/神行太保 4018/創造者 4019/搞笑藝人
  4020/冷豔舞姬 4021，跳過騎乘形狀 4014/4022；進階二轉
  JobLv 上限 70）、養子系 20 職（4023..4043，跳過騎乘
  4036/4044 與超級養子 4045；素質上限 80、HP/SP 成長約
  一般系 75%）、擴充職業 8 職（跆拳道 4046/拳聖 4047/
  靈媒 4048、忍者 25/影狼 4211/朧 4212、槍手 24/叛亂者
  4215；影狼/朧/叛亂者上限 175/60/125，其餘 99/50/99）。
  職業欄位新增 class_type（Normal/Upper/Baby）/expanded/
  base_job（對應一般職業，裝備 Jobs 比對與 BaseClass 推導
  用）；HP/SP 與素質加成為骨架近似（轉生 125%、養子 75%
  縮放一般系），待匯入 rAthena job 資料校準。
- **轉生流程**：一般二轉 BaseLv 99 + JobLv 50（job_d
  rebirth_requirements/check_rebirth）找轉生使者 NPC（繁中
  確認對話）轉生為進階初心者：BaseLv/JobLv 重置 1、經驗
  歸零、六圍重置本 mudlib 基準 10、素質點獎勵 52、技能
  重置預設組、轉生標記 rebirth_count/reborn_from 持久化
  （只能一次；舊存檔進階職業自動補標記）。之後轉職官轉
  進階一轉（JobLv 10）-> 進階二轉（JobLv 40，2-1/2-2 選單）
  -> 三轉（99/50，can_change/check_third_job 以 base_job
  對映）。script 新增 rebirth 指令（本專案擴充：rAthena 以
  jobchange+重置指令組合，本 mudlib 無重置指令故一次執行）、
  Upper 變數同步、eaclass() 位元遮罩、Job_* 常數補齊
  四轉/進階/養子/擴充（known_commands 135 -> 137）。
  誠實近似：轉生費用不收（rAthena 需 1,285,000 zeny 或
  任務道具）、素質重置基準與技能重置形狀同上、進階專屬
  技能未做（技能樹繼承一般系）。
- **養子**：職業形狀/素質上限 80（配點與存檔夾值把關）/
  char_class Baby 推導/轉職官養子一轉（JobLv 10）-> 養子
  二轉（JobLv 40，2-1 系選單）流程。缺口：結婚/領養建立
  流程、養子三轉、2-2 系養子二轉 NPC 選單未做（jobchange
  可達）。
- **擴充職業**：擴充職業導師 NPC（繁中）：初心者 JobLv 10
  轉跆拳道/忍者/槍手，跆拳道 JobLv 50 轉拳聖/靈媒，忍者
  99/50 轉影狼/朧，槍手 99/50 轉叛亂者（job_d
  expanded_job_requirements/check_expanded_job、can_change
  門檻同步）。代表技能每職一招入 sample（TK_STORMKICK
  旋風腿/SG_SUN_WARM 溫暖的太陽/SL_KAIZEL 凱易哲/
  NJ_HUUMA 風魔手裏劍投擲/KO_HUUMARANKA 風魔手裏劍-亂華/
  GS_TRIPLEACTION 三連射擊/RL_FIRE_RAIN 火雨，技能
  72 -> 79，Id 已真表校準（2026-12-26））走既有 damage/status/
  ground 結算；技能樹進階/養子繼承一般系、擴充繼承前置
  （樹 46 -> 94 職、條目 72 -> 80）。缺口：拳聖日月星、
  靈媒靈魂連結、忍術符咒、槍械彈藥種類等專屬機制未建模；
  超級初心者/召喚師/擴充四轉未做。
- **覆蓋率現況**：npc 指令 known_commands 137 全有 handler
  （含視覺 no-op 與固定回傳 stub，不得誤讀全相容）；sample
  內容（resource 載入 log）：物品 70、魔物 23、技能 79、
  任務 6、warp 26、商店 9、spawn 42、script NPC 25、技能
  樹 80 條目（94 職）；職業 94 職（一般 20 + 進階 20 +
  養子 20 + 擴充 8 + 三轉 13 + 四轉 13）。
- **驗證（2026-12-23 實測）**：自帶測試 4107/4107（30 檔，
  mmorpg_job/mmorpg_compat/mmorpg_skill_quest 擴充）；e2e
  新增轉生（種子 reborn/RebornHope 騎士 99/50 -> 進階初心
  者 Lv1 持久化 + 轉職官門檻拒絕）與擴充轉職（種子
  expanded：初心者 -> 跆拳道、忍者 99/50 -> 影狼，持久化
  驗證）全通；FluffOS testsuite 回歸同基線（未動 driver：
  operators 28/28（1220）、compiler 84/107（23 fail
  fixture，4624）、crasher 44/44（92）、std 27/27（743）、
  applies 2/2（102））；真 rAthena 全量匯入 failures=0
  （item 29,356 / mob 2,675 / skill 1,635 / skill_tree
  1,424 entries、175 jobs / quest 4,821，10.8s）；Hercules
  .conf 全量匯入 failures=0（9.1s）。
- **剩餘缺口（誠實清單）**：超級初心者/召喚師/擴充四轉、
  養子建立/養子三轉、進階專屬技能與轉生費用/任務、擴充
  專屬機制（日月星/靈魂連結/符咒/彈藥）、特性素質結算與
  四轉試煉、真 npc 樹解析率未量、專屬機制（盧恩/機甲/
  精靈/寵物/騎乘實體）、自有協定非真 client 相容。下一批
  建議：真 npc 樹量解析率依頻率補指令，或特性素質結算，
  或擴充專屬機制逐職落地——逐批等「繼續」。

## 特性素質 + 超級初心者/召喚師 + 結婚領養/寵物坐騎（本批，2026-12-23）

三段並行落地（A 特性/職業、B 家庭/寵物/封包/NPC、C
script 指令/測試/e2e/文件）；本段數字以 `known_commands`
實際計數為準，驗證數字待整合者全量跑後補（C 段未跑
完整 build，不宣稱未驗證結果）。

- **npc 指令 137 -> 185（+48 真 handler）**：家庭
  `getpartnerid/getchildid/getmotherid/getfatherid/
  ispartneron/marriage/divorce/adopt/warppartner`（9）；
  寵物/坐騎 `makepet/pet/petcapture/pethatch/petfeed/
  petreturn/mounttoggle/checkmount/setmount/hascashmount/
  setcashmount/getpetinfo`（12）；通用高頻 `getusers/
  getusersname/isloggedin/rid2name/charid2rid/jobname/
  checkcell/distance/getmapinfo/getsavepoint/getskilllist/
  clearitem/delitem2/countitem2/getinventorylist/
  checkequipedcard/getequipcardid/repairall/unequip/equip/
  nude/resetstatus/resetskill/statusup/statusup2/
  skillpointcount/getstatus`（27）。語意要點：
  `marriage "名"` 送求婚、`marriage("")` 接受求婚
  （social_d propose/accept，結婚司儀 NPC 形狀）、
  `adopt "名"` 領養並套養子職業、`warppartner` 帶座標
  傳伴侶/無參數傳自己到伴侶身邊；`makepet mob_id`
  給蛋即孵、`getpetinfo PET_*`（等級未建模回 0）；
  `setmount` 無參數切換/0/1 開關/"kind" 指定、
  商城坐騎對映獅鷲獸（griffon）；`distance` 為
  Chebyshev 格距、`checkcell` 只結算 walkable（其餘
  type 明確 error）、`getmapinfo MAPINFO_*`（人數/已知/
  載入/寬高/entity）、`delitem2/countitem2` 以
  identify/refine/attribute/card 條件比對實例（未鑑定/
  屬性狀態不存在，條件不符回 0 不假裝）、`statusup`
  花素質點、`statusup2 bPow` 花特性點、`getstatus
  SC{,flag}` 回有無/val1..4。`identify` 未做（實例無
  鑑定狀態，誠實缺口，不做假 stub）。
- **常數/變數**：`Job_Super_Novice` 23 /
  `Job_Super_Novice_E` 4190 / `Job_Baby_Super_Novice`
  4045 / `Job_Summoner` 4218 / `Job_Spirit_Handler`
  4308；特性 `bPow..bCrt/bTraitPoint/bStatusPoint`
  （readparam 支援，編號為 script_d 內部常數）；結婚
  技能 `WE_MALE/WE_FEMALE/WE_CALLPARTNER/WE_CALLBABY/
  WE_CALLPARENT/WE_BABY`（內部序號，待 skill_db 真表
  校準）；`PET_*`/`cell_*`/`MAPINFO_*` 欄位常數；
  script 變數同步新增 `Pow..Crt/TraitPoint/StatusPoint`
  （唯讀，配點走 statusup/statusup2/封包）。
- **特性素質**（job_d/char/formula_d）：POW/STA/WIS/
  SPL/CON/CRT 上限 100、成本扁平 1 點/級、點數來源
  四轉 JobLv（70 累計 70）+ BaseLv 201..275 每級 2
  （累計 150，滿級總池 220）；結算公式見
  `docs/FORMULAS.md` 特性段（文件化近似，非 rAthena
  逐值表）。封包 op1 配點、op2/12 狀態。
- **超級初心者/召喚師**（job_d/skill sample）：超級
  初心者 23（初心者 45/10、上限 99/99/99）、進階
  4190（99/99、上限 160/50/125）、養子 4045；召喚師
  4218（初心者 JobLv 10 骨架門檻、上限 200/60/125，
  真形狀喵族建角未建模）、靈魂使者 4308（召喚師
  200/60、上限 275/70/130 + 特性，id 已真表校準（2026-12-26））。
  代表技能入 sample（SN_*/SU_*/SH_*，Id 骨架序號）、
  技能樹繼承前置；超初一轉技能全學、喵族三系/靈魂
  符咒專屬機制未建模。導師 NPC 繁中對話轉職。
- **結婚領養**（social_d）：求婚邀請/接受/離婚/領養
  （已婚雙親、目標在線未婚無父母、養子職業變體
  把關）、家庭權威持久化、結婚技能授予形狀
  （WE_CALLPARTNER 等，效果結算未接）；司儀/領養
  登記員 NPC。封包 op3 求婚/op4 接受/op5 離婚/
  op6 領養。
- **寵物/坐騎**（pet_d）：定義表 6 種（波利/波波利/
  瘋兔/小雞/綠棉蟲/蒼蠅，蛋/馴服/食物/技能/加成
  形狀）、捕捉（消耗馴服道具、萬分比）/孵化/餵食
  （親密度 250 起、餵食 +20、上限 1000）/收回回蛋
  保留親密度/放生/改名、親密度 >= 750 常駐加成進
  戰鬥池、坐騎 4 種（大嘴鳥/飛龍/狼/獅鷲獸，速度
  % 狀態同步、移動節奏未建模）；寵物管理員 NPC。
  封包 op7 捕捉/op8 孵化/op9 餵食/op10 收回/
  op11 坐騎切換。寵物實體跟隨/AI/外觀、寵物技能
  結算未建模。
- **封包契約**：0x00d2（op B、target s24、arg I、
  arg2 I；op1 特性配點 arg0..5、2 狀態、3 求婚、
  4 接受、5 離婚、6 領養、7 捕捉、8 孵化、9 餵食、
  10 收回、11 坐騎、12 狀態）-> 0x00d3（ok/code/
  op/value/zeny）+ 0x00d4 狀態清單（count + records
  kind/value/name/text，kind 1..6 特性、7 特性點、
  8 伴侶、9 父母、10 子女、11 寵物、12 坐騎、
  13 飢餓；進圖同步推送）。
- **測試/e2e（整合驗證通過）**：自帶測試
  `mudlib/tests/mmorpg_family_pet.lpc`（特性配點/效果、
  超初/召喚師職業與技能樹、結婚領養、寵物孵化
  親密度、script 新指令）；e2e 擴充特性 POW 配點
  傷害上升、Hero+Mage 結婚、寵物孵化/餵食/坐騎、
  召喚師導師轉職（pet.o 納入存檔隔離、0x00d4 推送
  跳過/解析）。
- **誠實缺口**：真 npc 樹仍無（reference 無 `npc/`），
  指令覆蓋以 Hercules/rAthena 文件指令清單量級對照、
  非真樹頻率量測；結婚技能效果、寵物實體/技能、坐騎移動
  節奏、超初全技能/喵族三系、養子三轉、特性逐值
  表校準未做。下一批建議：真 npc 樹量解析率，或
  專屬機制逐職落地——逐批等「繼續」。
- **本批驗證數字**：自帶測試 4264/4264（31 檔全過、helpers 跳過 3）；mmorpg e2e 全通（特性 POW 傷害 43->99、結婚、寵物孵化/餵食/坐騎、召喚師轉職）；node 雙 process 與 crash 回復 e2e 全通；testsuite operators 28/28、std 27/27、applies 2/2、crasher 44/44；rAthena 全量 item 29356/mob 2675/skill 1635/quest 4821 failures=0；Hercules re 49 conf 全量 failures=0。

## 真 npc 樹量測批（2026-12-23，rAthena 官方 npc/）

量測對象：github.com/rathena/rathena shallow clone
（HEAD `1c33058`）`npc/` 全樹，工具
`tools/npc_script_parse.py <npc 路徑>`（擷取 script/function
區塊、引擎 `mmorpg_script_parse` 解析、未知指令以 body
出現頻率排序；外部內容不複製進 repo）。

- 檔案 1,138 個 .txt；script/function 區塊 **10,067**
  （擷取器修正單行 body 與 /* */ 註解區塊後）。
- 解析率：修正前 7,797/8,358（93.3%，擷取器低估區塊數）
  -> **10,064/10,067（99.97%）**。剩 3 個為官方樹本身
  語法筆誤（多餘 `)`、`for` 逗號、`:` 代 `;`），不為
  筆誤放寬文法。
- 引擎語法補齊（通用形狀）：callfunc/callsub 括號形、
  for 迴圈 set 形、巢狀 function 定義（callfunc 本地
  查找）、數字開頭變數/常數名、條件串接
  `if (a) && (b)`、動態 setarray/deletearray/cleararray/
  copyarray 起點、set getarg/getd/getvariableofnpc 左值、
  指令括號首參數與三元首參數、getd/setd 陣列名索引。
- 指令覆蓋：known_commands 185 -> **374**（+189，真樹
  頻率排序補 handler：instance_npcname/isbegin_quest/
  close3/questinfo/strnpcinfo/mobcount/getnpcid/
  playerattached/hide/cloak 族/areamonster/areawarp/
  mapwarp/waitingroom 族/字串陣列族/bg 族/聲望/傭兵
  形狀等；視覺/音效/UI 類為明確 no-op、狀態類真紀錄、
  查詢類真結算，逐項語意見 script_d 註解）。
- 含未知指令的 body：4,258 -> **289**；未知指令 distinct
  225 -> 150，最高頻為使用者自訂函式（unknown_d 54、
  f_infoboard 36、f_navi 35，定義在其他 npc 檔、跨檔
  callfunc 註冊後可用）與低頻系統指令（clan、item_reform、
  query_sql 等）。
- auriga 對照見 `docs/auriga對照評估.md`：借覆寫分層
  資源組織、封包表資料化形狀、361 指令清單；不借
  C11 單體/PACKETVER/CP932/Lua 內容語言。auriga db txt/
  conf 現可吃大半，缺口 CP932 轉碼、item script 大括號
  逗號、Lua db、duplicate header。

## 低頻指令深結算 + service_d 新系統（2026-12-23，段2/3）

新扁平 daemon `adm/daemons/service_d.lpc` 收低頻系統
（bank/cashshop/clan/bg/傭兵/item_reform/query_sql +
achievement/booking/searchstore/stylist/emotion_pack
骨架），持久化 `/data/service.o`，規則全在 LPC；
封包 `0x00d5 on_service` / `0x00d6` 結果 / `0x00d7`
清單（protocols.lpc LPC 設定、map_d 派發），script
指令由 script_d 轉接。結算原則同 trade_d：先全驗證
再扣款/移交，失敗整筆不動。

- **指令覆蓋**：known_commands 374 -> **394**（+20：
  clan_create/clan_join/clan_leave/getclanid/clan_info、
  item_reform、query_sql/escape_sql、cashshop、
  bank_deposit/bank_withdraw/bank_balance/getcashpoints、
  mercenary_delete、bg_finish/bg_claim_reward、booking、
  searchstore、stylist、emotion_pack）。既有形狀指令
  升級真結算：bg 族（預約/報名配平/計分/勝負/待領
  獎勵/逃兵紀錄）、傭兵族（召喚紀錄 entity_id/忠誠
  faith clamp/技能清單/到期）、achievement 族（進度/
  目標/完成）、openbank（回帳號共享餘額）、
  searchstores（查 trade_d 線上攤位真資料）、
  openstylist（回目前髮型，stylist 扣款真紀錄）。
  視覺/UI 類仍明確 no-op（refineui/enchantgradeui/
  openauction/open_quest_ui/readbook、emotion 動畫、
  銀行/stylist client UI）。
- **bank 真結算**：帳號共享餘額、持久化、存提餘額與
  zeny 上限檢查，失敗不扣款。**cashshop 真結算**：
  購買前全驗證（物品存在/目錄/點數/zeny/背包空間/
  負重）再扣點+zeny 發貨，任一失敗不扣款；目錄為
  LPC 設定（預設形狀 + register_cashshop_item 覆寫
  落盤），非 cashshop_db 匯入；點數來源（儲值）不在
  本批，grant_cash_points 為管理/script 入口。
- **clan**：建立/加入/資訊/離開真紀錄（會長離開即
  解散，轉讓未建模）；clan 技能/倉庫/聊天未建模。
  **bg**：隊伍/計分/勝負/獎勵真紀錄（獎勵待領入帳、
  離線不遺失）；戰場地圖實體、擊殺自動計分未建模，
  計分由 script bg_updatescore 驅動。**傭兵**：召喚
  紀錄/忠誠/技能形狀，無地圖實體 AI/跟隨/戰鬥。
  **item_reform**：材料+zeny 全驗證後改造，等級寫入
  裝備實例 options（id 9001，上限 10），失敗不扣
  材料/zeny；rAthena 改造表（材料配方）未匯入，
  配方由 script 參數給定。
- **query_sql 安全形狀**：不是真 SQL 引擎。只允許
  白名單表/欄位（bank/cash_points/clan/cashshop/
  bg_match/custom）的 `SELECT col FROM table WHERE
  col = ? [AND ...]`，值一律參數綁定；SQL 文字內
  字串字面值/`;`/註解/OR/UNION/JOIN/INSERT 等拼接
  注入形狀一律拒絕，綁定值含注入字串只當值比對
  （零列）。資料源為 service_d journal store 形狀
  （即時列 + sql_insert_row 自訂列）。escape_sql 為
  相容跳脫形狀，建議改綁定。
- **骨架誠實標示**：achievement 進度真紀錄（成就
  定義表/獎勵未建模）；booking 預約登記/查詢/取消
  （無配對引擎）；searchstore 查線上攤位（無 client
  搜尋 UI、離線攤位不在範圍）；stylist 外觀欄位+
  扣款真紀錄（無 client 同步）；emotion_pack 擁有/
  使用真紀錄（動畫視覺 no-op）。
- **本批驗證數字**：自帶測試 4477/4477（32 檔全過、
  helpers 跳過 3；新增 tests/mmorpg_service.lpc 164
  檢查：bank 存提不足拒絕/帳號共享、cashshop 全
  驗證失敗不扣款與成功扣款發貨、clan/bg/傭兵/
  item_reform 結算、query_sql 參數化拒絕注入形狀）。
  未動 driver（純 mudlib LPC）；testsuite 全批與 e2e
  擴充見下節（段3 收尾已重跑）。

## 段3 收尾：e2e 擴充 + 全回歸（2026-12-23）

- **e2e**（tools/mmorpg_e2e.py，連跑兩次全過；node 雙
  process / crash e2e 不退步）：bank 存提（存 10000、
  提 4000、超額提款 code3/超額存款 code2 拒絕且餘額
  不動）、cashshop（目錄 0x00d7、點數不足 code4 不扣
  款不扣 zeny、未知物品 code2、GM `@cashpoints 100`
  發點後紅藥水 x2 扣 20 點發貨入背包、蒼蠅翅膀 5 點
  +100 zeny 雙扣、仍買不起 Sword 失敗不扣點）、
  conf/import 覆寫分層（寫 battle_conf.txt
  base_exp_rate x1000 重啟打怪 reward=15000 + driver
  import 日誌套用 1 項；刪檔重啟無 import 日誌回
  預設；既有差分檔備份還原不污染工作樹）。service.o
  納入 e2e 存檔隔離。`@cashpoints` 為本段新增 GM
  指令（等級 50，rAthena 形狀，grant_cash_points
  入口；儲值來源仍不在範圍）。
- **全回歸數字**：自帶 4477/4477（32 檔，helpers
  跳過 3）；FluffOS testsuite（tools 版 config）efuns
  508/508 檔、12055 檢查、唯一失敗 sockets.lpc UDP
  1 檢查（雲端 VM 禁 UDP 環境因素）；operators 28/28
  （1220 檢查）、compiler 84/107（23 error 全為
  fail/ 預期失敗 fixture，4624 檢查）、crasher 44/44
  （92）、std 27/27（743）、applies 2/2（102）。
- **真樹量測**：npc script 解析率 10064/10067 =
  99.97%（3 body：expected ';' 形狀；未知指令
  distinct 150，多為跨檔自訂函式）；rAthena 全量
  匯入 failures=0（item 29356 / mob 2675 / skill
  1635 / skill_tree 1424 entries 175 jobs / quest
  4821）；Hercules 全量匯入 failures=0（49 conf
  檔，mode=re）。
- **五平台重打包**：Android arm64/x64 APK、Linux
  arm64/x64、Windows arm64/x64 + 源碼 zip +
  SHA256SUMS（產物目錄見交付回報；linux-x64 實跑
  驗證、其餘架構驗證，APK debug 簽名）。

## 內容線深化批（2026-12-23 晚）

- **結婚技能真結算**：WE_MALE/WE_FEMALE（SP 轉移伴侶
  10%）、WE_CALLPARTNER/WE_CALLBABY/WE_CALLPARENT
  （召喚在線家人至身邊），effect "family"、social_d
  關係權威；無關係/全離線明確拒絕。e2e 驗
  WE_CALLPARTNER moved=1。
- **寵物實體**：啟用中寵物在主人身邊生成 entity
  （800001 區段、AOI spawn/move/despawn、mob class
  呈現），tick 跟隨（pet_d follow_step：相鄰 stay、
  中距步進 2 格、>12 格 teleport、飢餓減速、不可走
  格退鄰格）；技能 proc 真結算（波利拾取掉落率、
  皮克啄擊追加傷害不致死、波波利解毒、瘋兔/綠棉蟲
  flee/defense status）。寵物不可被攻擊/不擋路、
  AI 走位避障未建模（誠實缺口）。
- **坐騎移動節奏**：基礎 150ms/格、騎乘依 speed_pct
  縮短（大嘴鳥 25% -> 120ms），mount_move_plan 結算、
  狀態 kind15 同步；demo 協定移動仍即時形狀，節奏
  供 client/排程讀取（未強制伺服器限速，誠實形狀）。
- **喵族（Doram）**：建角種族（create_char_race、
  race 欄位持久化、舊存檔依職業推導）、召喚師三系
  （海/陸/空）技能分類與同系門檻加成表、SU_ 代表
  技能 +8（真 id 已校準（2026-12-26））；靈魂使者
  SH_ +2、skill id override 校準形狀（真 skill_db
  匯入以真 id 為準）。
- **特性逐值表**：formula_d trait_table 0..100 逐值
  查表形狀（trait_value_at 單值查詢），數值公式生成
  近似、真表校準只換生成來源。**養子三轉** 13 職
  （4096..4108 骨架區段，職業總數 99 -> 112），
  養子二轉 99/50 轉職、素質上限 80、成長 75%。
- **離線擺攤/拍賣真結算**：autotrade 離線攤斷線
  保留、賣家離線可購買（得款扣稅進待退回）；拍賣
  上架託管+上架費、出價託管退前手、最低加價、
  一口價成交、到期結算/退物、NoAuction 把關；
  封包 0x00d8-0x00da、露天 op8 切換離線。
- **www client 內容互動**：NPC 對話（mes/menu/input）、
  商店查詢/購買/出售、技能清單/施放、選目標/攻擊
  UI（繁中），www_e2e 擴充驗 Guide 對話、Tool Dealer
  購買、AL_HEAL 施放。
- **驗證**：自帶 4638/4638（34 檔）；mmorpg e2e
  （寵物實體 entity=800001、結婚技能、離線攤、
  拍賣上架/出價/一口價）與 www e2e 全通；
  testsuite/真 npc 解析率見交付回報。

## RO 主線深化批（2026-12-23 晚，TMW 只記著不動工）

- **骨架 id 真表校準**：SU_ 10 筆/SH_ 4 筆骨架登錄，skill_db
  匯入帶真 id 自動登記 override、衝突整列跳過並記錄、
  calibration_report 與持久形狀表；養子三轉 4096..4108＋
  靈魂使者 4308 採別名層（內部 canonical 不變、external_id
  對外），真表 id 待匯入自動對映（誠實保留）。
- **公式逐值深化**：特性 p_atk/s_matk/res/mres/aspd_pct/
  c_rate 鍵與里程碑、Renewal 硬/軟防結算形狀、hit/flee
  含 LUK 與完全迴避、ASPD 延遲/上限表；新形狀尚未接進
  map_d 戰鬥結算（現行池不變），calibrated:0 誠實標記。
- **城堡同盟深化**：協防快照凍結、解盟冷卻、佔領歸屬
  不共享、寶箱/稅收同盟份額分配、立場衝突顯示。
- **node 路由同步**：social/woe/家庭寵物 topic 路由表、
  envelope 序號去重、node 下線 outbox TTL 降級、presence
  路由；social sync 快照唯讀快取+序號防舊。
- **www 真資源渲染**：SPR/ACT 接 entity（8 方向/動作
  frame/腳底錨點，無資源退色塊，資源本機自備不上傳）。
- **ro 封包覆蓋**：現代 spawn 族 0x09ff/0x09fd/0x09fe
  依 packetver 門檻、技能/商店封包擴充、寵物受擊主人
  通知與技能目標合法性（自家只受支援、他人只受攻擊）。
- **真 npc 整樹 OnInit 量測**：1,138 檔全載入、script
  編譯 10,469/10,473、OnInit 1,485/1,530 ok（97.1%，
  45 error、0 suspended）、unsupported 289、開機約 37 秒；
  解析率 10,064/10,067 不退步。
- **驗證**：自帶 5006/5006（34 檔）；mmorpg/www/ro/node
  e2e 全通；testsuite operators 28/28、compiler 84/107
  （23 為 fail/ 預期 fixture）、crasher 44/44、std 27/27、
  applies 2/2（efuns 本批未重跑，未動 FluffOS efun 面）。

## 全對齊衝刺審計（2026-12-23 段C，工具現跑）

量測工具：`tools/compat_audit.py`（分母 = reference
rAthena 真樹/真表，預設
`~/workspace/projects/neolith-rescue/reference/rathena-official`，
`--ref`/`$RATHENA_DIR` 可覆寫；`--skip-parse` 只跑靜態、
`--json PATH` 出 JSON）與 `tools/npc_tree_load.py` 執行覆蓋
擴充（`--ontimer-all`、`--exec-sample N --seed S`）。
**下表為段C 現跑值，平行段（bonus/SC/指令補齊）進行中，
整合者須在補齊後重跑兩工具更新數字**；審計當下
known_commands=433（commit `ddc9809` 時 394）、
bonus_table=78、sc_table=70（flat 34 / 只記錄 36）。

判讀：bonus「認識」= bonus_table 有登錄（未登錄執行期明確
error）；「結算 proxy」= 認識且 item_d.lpc 有提及（grep
proxy，不保證真結算）。SC「flat 結算」= sc_table stat !=
"none"；只記錄者有到期/數值記錄、無 flat 加成。欄位對映
同為引號欄位名 grep proxy（提及 != 結算）。npc 指令頻率 =
含該指令的 body 數（引擎回 body 內 distinct 清單）。

| 項目 | 分子/分母 | 覆蓋率 |
|---|---:|---:|
| npc script 解析率（body） | 10064/10067 | 100.0% |
| npc 指令 distinct 覆蓋（known_commands） | 367/474 | 77.4% |
| npc 指令加權覆蓋（body 頻率） | 66055/66345 | 99.6% |
| item_db bonus distinct 認識（bonus_table） | 72/193 | 37.3% |
| item_db bonus 加權認識（出現次數） | 49338/60801 | 81.1% |
| item_db bonus distinct 結算 proxy（item_d 提及） | 72/193 | 37.3% |
| item_db bonus 加權結算 proxy | 49338/60801 | 81.1% |
| SC distinct 認識（sc_table） | 47/359 | 13.1% |
| SC 加權認識（npc+db 出現次數） | 733/1901 | 38.6% |
| SC distinct flat 結算（stat != none） | 25/359 | 7.0% |
| SC 加權 flat 結算 | 395/1901 | 20.8% |
| item_db 欄位 distinct 對映 grep | 31/32 | 96.9% |
| item_db 欄位加權對映 grep（列出現） | 260751/261454 | 99.7% |
| mob_db 欄位 distinct 對映 grep | 38/43 | 88.4% |
| mob_db 欄位加權對映 grep（列出現） | 77320/80166 | 96.4% |
| skill_db 欄位 distinct 對映 grep | 22/32 | 68.8% |
| skill_db 欄位加權對映 grep（列出現） | 19992/21837 | 91.6% |

分母明細：item_db 29,356 列（equip/usable/etc）、
mob_db 2,675、skill_db 1,635、npc script/function body
10,067（解析失敗 3，皆 `expected 'X', got 'X'` 形）。

### 執行覆蓋（真樹一遍，npc_tree_load --ontimer-all --exec-sample 500 --seed 42）

量測深化（2026-12-24）：`tools/npc_tree_load.py` 預設先預載
真 item/mob/skill/quest db（29,356/2,675/1,635/4,821 列，
同真開機順序）再載 npc 樹；抽樣主入口帶假玩家（每支 fresh
clone：Lv99/JobLv50 騎士、zeny 一千萬、空背包、站在該 NPC
地圖）；OnInit 改由工具逐 script 量測（無玩家，同開機語意，
能拿 error 分類；舊形狀 `--no-preload-db --no-fake-player`
重跑數字與深化前基線逐項相同，驗證等價）；觸及的 NPC 所在
圖以 prontera 格子形狀補載（非真 GAT）；overlay 的 `data/`
改複製不 symlink，量測 persist 不污染 repo 存檔；error 分類
並列原始/調整後 ok 率（調整後只排除無玩家/未匯入資料/
無連線/地圖未載入四類量測假象）。

開機：1,138 檔全載入、script 編譯 10,469/10,473、
unsupported_scripts=249、wall 64.0 秒（含預載與執行覆蓋；
OnTimer 有 rand 分支，逐跑 ±數個）。

| 入口 | 深化前 ok/總數 | 深化後 ok/總數 | ok 率 | error | 調整後 ok 率 |
|---|---:|---:|---:|---:|---:|
| OnInit | 1485/1530 | 1496/1530 | 97.1% -> 97.8% | 34 | 97.8%（假象 0） |
| OnTimer 全跑（961 script） | 3458/4060 | 3720/4060 | 85.2% -> 91.6% | 340 | 91.6%（假象 0） |
| 抽樣主入口（seed 42） | 382/500 | 413/500 | 76.4% -> 82.6% | 87 | 91.8%（413/450，排除無連線假象 50） |

（深化前為同日舊形狀重跑值，與段C 1485/3457/380 近同，
差異為平行批指令補齊。）suspended 三者皆 0（對話等待
no-op、抽樣未命中 sleep）。

error 分類（深化後）：

| 分類 | OnInit | OnTimer | 主入口 |
|---|---:|---:|---:|
| 未解析 NPC/event 參照 | 22 | 297 | 4 |
| 無連線假象（warp 結果封包 conn=0） | 0 | 0 | 50 |
| 自訂函式未解析 | 3 | 1 | 16 |
| 資料缺口（預載後仍未知 mob/item） | 0 | 15 | 5 |
| 執行上限（step limit） | 0 | 10 | 9 |
| 無玩家語意差異（OnInit/OnTimer） | 5 | 4 | 0 |
| 參數形狀未支援 | 4 | 5 | 2 |
| 真缺指令 | 0 | 3 | 0 |
| 其他真 error | 0 | 5 | 1 |

判讀：預載 db 消掉 OnTimer 的 unknown mob 274 -> 15
（剩者為真表無此 mob id 的自訂/活動怪）、OnInit unknown
mob 11 -> 0；假玩家消掉主入口 without-a-player 82 -> 0，
但執行更深反而暴露自訂函式未解析 15 -> 16、step limit
8 -> 9——調整後 ok 率 92.7%（舊形狀）-> 91.8% 不是退步，
是分母誠實化後量到更深路徑。主入口最大宗 error 現在是
warp 的 `no such connection: 0` 50：假玩家 conn=0、warp
結果封包無處送，真玩家不發生（惟 map_d 未 guard conn=0，
屬真 bug 嫌疑，待修）；修掉後主入口原始 ok 率應直接
跳到約 92.6%（463/500，假設其餘不變）。OnTimer/OnInit
最大宗皆未解析 NPC/event 參照（donpcevent 132、
enablenpc 87、disablenpc 67）：整樹已載入仍找不到，多為
實例/停用/跨檔命名形狀，是目前執行覆蓋的最大真缺口面。
主入口語意仍為自動推進對話（menu/select 固定選第 1 項、
等待 no-op），非真玩家 talk，分支覆蓋僅第一選項路徑。

### 缺口清單分類（依頻率）

- **npc 未知指令**：原 107 distinct / 290 body 頻率，其中
  自訂函式未解析 89 distinct / 266 頻率（`unknown_d` 54、
  `f_infoboard` 36、`f_navi` 35、`f_getpositionname` 13
  為頭部）。2026-12-24 段A 跨檔 function 解析落地後（見文末
  段A節）：全域已解析 22 distinct / 194 頻率、本地已解析
  71 distinct / 76 頻率（含 4 個與 known 同名的本地定義），
  自訂函式未解析 **0**；剩系統指令嫌疑 18 distinct / 24
  頻率（wedding/ignoretimeout/getvar/guardianinfo/
  guild_has_permission/item_enchant 各 2 等）。指令已解析
  覆蓋 distinct 456/474（96.2%）、加權 66321/66345
  （99.96%）；排除自訂函式後系統指令 distinct 363/381
  （95.3%）、加權 66051/66075（99.96%）。
- **bonus 未認識**：121 distinct / 11,463 次。特性系
  （bPAtk 1203、bSMatk 752、bPow 407、bSpl 306、bCon 281、
  bRes 217、bMRes 151、bCRate 125）、詠唱/延遲系
  （bVariableCastrate 1438、bDelayrate 1227、bFixedCast 501、
  bSkillCooldown 618）、不可破壞系（bUnbreakableWeapon 597
  等五件）、bMagicAddSize 487、bMagicAddClass 91、
  bResEff 379、bPerfectHitAddRate 193、bLongAtkDef 83。
  其中 32 名 item_d 已提及但 bonus_table 未登錄（半接線：
  handler 先 error、到不了聚合），登錄與否及結算真偽待
  平行段/整合者確認，重跑本工具即見覆蓋變化。
- **SC 未認識**：312 distinct / 1,168 次。頭部為技能專屬
  狀態（SC_FATALMENACE 113、SC_TRIANGLESHOT 107、
  SC_FEINTBOMB 36，多來自 db/re/mob_skill_db 與 npc）、
  SC_MONSTER_TRANSFORM 16、SC_ESCAPE 15、
  SC_AUTOSHADOWSPELL 14、SC_MAELSTROM/SC_DIMENSIONDOOR 13。
  flat 結算 distinct 僅 7.0%：認識多為只記錄形狀，
  真結算缺口大於登錄缺口。
- **db 欄位未對映**：skill 的 DamageFlags 1172、Unit 188、
  CopyFlags 162、GiveAp 144、ActiveInstance 89、
  CastTimeFlags/CastDelayFlags；mob 的 ClientAttackMotion
  2402（client 顯示用）、DamageTaken 218、Resistance/
  MagicResistance 各 110、GroupId 6；item 的 Gradable 703。

### 衝刺批整合後重跑（2026-12-23 晚）

- 指令 394 -> 433（系統類 39 真結算為主，骨架 5：
  getcharip/gethominfo/hommutate/morphembryo/
  setitemscript 觸發未接線）；未知 distinct 150 -> 107，
  剩餘多為 npc 樹自訂 function 跨檔呼叫。指令加權
  覆蓋 99.6%（66055/66345 body 頻率）。
- bonus_table 72 -> 111 名；item_db bonus 加權認識
  81.1% -> **97.5%**（59274/60801），distinct 54.4%
  （105/193）。新池：詠唱變動/固定拆分、p_atk/s_matk、
  res/mres、特性裝備點增量、unbreakable 六旗標、
  skill_cooldown、magic_add_size/class、res_eff 等；
  map_d 消費接線（cast/cooldown/res/perfect_hit/
  unbreakable 破壞路徑）為下一批，池與公式已就緒。
- sc_table 42 -> 70（食物/藥水/加速系 flat 真結算，
  EDP/UNLIMIT/EXPBOOST 等 none 只記錄）；SC 加權認識
  38.6%，distinct 13.1%——SC 是目前最大缺口面
  （多為技能專屬狀態，需逐技能結算而非擴表）。
- auriga item txt 11/21/22 欄全對映（Job/Upper/Loc
  遮罩解碼、ATK:MATK、Gender），CP932 未轉碼。
- 真樹執行覆蓋：OnInit 1485/1530（97.1%）、OnTimer
  全跑 3457/4060（85.1%，error 多為未匯入 mob_db 的
  monster 與無玩家語意）、抽樣主入口 380/500（76%，
  error 多為 without-a-player 假象）。
- 自帶測試 5315/5315（36 檔）。

## SC 深化 + bonus 池接線批（2026-12-23 深夜）

- sc_table 70 -> **193（flat 95 / 只記錄 98）**：頻次 >=3 的
  SC 全入表，語意對照 rAthena status.yml/battle 分類註明。
  審計（compat_audit.py --skip-parse 重跑）：SC 加權認識
  38.6% -> **85.7%**（1630/1901）、distinct 13.1% ->
  47.4%（170/359）；flat 加權 20.8% -> **37.0%**
  （703/1901）、flat distinct 86/359。未認識剩 189 種、
  總頻率 271（最高頻僅 2 次，長尾）。技能標記類
  （FATALMENACE/TRIANGLESHOT 等）以 none 記錄不灌水 flat。
- map_d 消費新 bonus 池：詠唱 variable/fixed 拆段套
  cast_rate/variable/fixed/skill_* 池 + formula_d
  apply_cast_bonus（skill_d def 尚無拆分欄位時總和全視
  變動段，固定池待拆分欄位自動接上，誠實保留）；
  冷卻套 skill_cooldown；受擊 RES/MRES 遞減折減 +
  long_atk_def 遠程減傷（mob 攻玩家/PvP 已接，MRES
  呼叫路徑待 mob 魔法技能建模）；c_rate 暴擊、
  perfect_hit_add_rate 必中接普攻/物理技能。
- account_d store 懶重開（mmorpg_reset 後 persist 不整批
  失敗，測試順序韌性）。
- 自帶測試 5944/5944（39 檔）；mmorpg/www e2e 全通。

## 對齊尾巴清掃批（2026-12-24）

審計重跑（compat_audit.py，真樹/真表分母）：

| 項目 | 前 | 後 |
|---|---:|---:|
| SC 加權認識 | 85.7%（1630/1901） | **91.5%**（1739/1901） |
| SC 加權 flat 結算 | 37.0%（703/1901） | **47.0%**（893/1901） |
| bonus distinct 認識 | 105/193 | **192/193**（剩 `bonus` 字面誤報 1 次） |
| bonus 加權認識/結算 proxy | 97.5% | **~100%**（60800/60801） |
| item/mob/skill 欄位加權 | 99.7/96.4/91.6% | **100/100/100%** |
| 指令加權覆蓋 | 99.6% | 99.6%（未知 107 全為自訂函式/嫌疑分類，見執行覆蓋段） |
| OnInit/OnTimer/主入口 | 97.1/85.1/76.0% | **97.8/91.6/82.6%**（主入口調整後 91.8%） |

- SC 新池：exp/job_exp/drop/heal/use_sp/long_atk/crit_atk/
  regen/cast/delay/perfect_hit 進 status_bonus_keys 與裝備
  同池，map_d 經驗/掉落/普攻遠近戰消費；sc_table 第 4 欄
  fixed 支援 val1=0 固定加成（INFINITY_DRINK 等）；
  sc_table 193 -> **249（flat 152）**。剩 flat 缺口主為技能
  標記/硬控/變身類（map_d 另行結算或誠實只記錄）。
- bonus 尾巴 87 名全登錄（bonus_table 111 -> 198），
  flat/cond/entry 三路分流；drain/loss/gain 條件池、
  Race2/階級增傷池（群組對映未建模誠實保留）、特殊形狀
  entry 桶不假造效果。
- skill 欄位十欄全接（DamageFlags 結算形狀/Unit 記錄查詢/
  CopyFlags 閘門/GiveAp AP 池/ActiveInstance 上限/
  CastTime/DelayFlags/AfterCastWalkDelay/NoNearNPC/
  CastDefenseReduction）；mob 五欄全接（DamageTaken 已接通、
  Resistance map_d 普攻/技能路徑已呼叫）；item Gradable
  保留查詢。記錄+查詢與真結算的誠實區分見 skill_d/mob_d 註解。
- warp/send_core 無連線（conn=0）guard，量測假玩家不再
  因結果封包 error。
- 自帶測試 6231/6231（40 檔）；testsuite 同基線
  （operators 28/28、compiler 84/107 為 fail/ 預期 fixture、
  crasher 44/44、std 27/27、applies 2/2；efuns 未重跑，
  未動 efun 面）。

## SC 硬控/標記真結算 + instance 真流程批（段B，2026-12-24）

審計重跑（compat_audit.py --skip-parse；審計改分 flat 數值池 /
閘門池 / 真結算合計，避免硬控灌 flat%）：

| 項目 | 前 | 後 |
|---|---:|---:|
| SC 加權認識 | 91.5%（1739/1901） | 91.5%（1739/1901） |
| SC 加權 flat 結算（數值池） | 47.0%（893/1901） | **57.8%**（1099/1901） |
| SC 加權閘門結算（行動/標記池） | 0% | **11.8%**（225/1901） |
| SC 加權真結算（flat+閘門） | 47.0% | **69.6%**（1324/1901） |
| SC distinct 真結算 | 38.7%（139/359） | **53.8%**（193/359） |

- sc_table 249（flat 173 / 閘門 41 / 只記錄 35）。硬控
  （STUN/FREEZE/SLEEP/STONE/COMA/MANHOLE）/沉默/定身/混亂/
  隱匿/偵破/變身/生命保險/抗性/裝備保護/武器完美/武器與
  防具屬性進閘門池，map_d 行動閘門消費：移動/普攻/施法
  （含詠唱中斷 code 8）/用道具/拾取、mob 索敵與攻擊、
  受擊解除睡眠冰凍石化隱匿、spawn opt1/opt2/option 與
  變身 class 覆寫、死亡經驗保險。盲/詛咒/中毒/出血/燃燒/
  UNLIMIT/TELEKINESIS 等 flat 減益與加成、毒/出血/燃燒
  週期掉血（玩家+mob）、lifepotion/manapotion val2 回復、
  REFRESH 解除+免疫、COMMONSC_RESIST 抗性擲骰、
  transform/awake 指令真結算。只記錄剩視覺標記與 Shadow
  Chaser 技能名假陽性（FATALMENACE/TRIANGLESHOT 等出現在
  item_db bSkillAtk 而非 status.yml，誠實不灌結算）。
- instance 真流程：建立時隊伍綁定快照（退隊仍可進、
  新入隊不可進）、人數上限、狀態機 open/completed/
  destroyed、完成獎勵結算（exp/job_exp/zeny/物品發在場
  成員、冪等防重發）、完成後冷卻（同擁有者/隊伍 code 4
  擋重建）、離開副本、剩餘時間、封包 0x00db（查詢/離開/
  銷毀）/0x00dc（instance info 通知成員）。誠實保留：
  NPC 不複製進實例、冷卻只存記憶體、ro 模式 memorial
  封包未對映真 client、單人可建立。

## npc 跨檔自訂函式解析批（段A，2026-12-24）

機制：npc_d 標記 function script（`function<TAB>script<TAB>Name`
與 `-<TAB>function<TAB>Name` 兩形，is_function）；script_d
compile_all 先清引擎全域函式註冊表、編譯時以 `function:1`
註冊（停用者不註冊、同名後載覆蓋並計數），OnInit 迴圈前
註冊完成，跨檔呼叫與載入順序無關。引擎解析序：同 body
本地 `function Name` 定義 > 全域註冊表 > LPC handler，
名稱不分大小寫；直接呼叫三形（`F_Navi("...")` 運算式、
`F_InfoBoard;` 裸名、`unknown_d 1,2;` 指令形）與 callfunc
皆推 VM frame，對話 suspend/getarg（含 `getarg(n,default)`）/
回傳值穿越邊界。進入全域函式時 `.` 變數切到函式自己的
NPC store（make_context call_stores），本地 function/callsub
繼承呼叫者 store；`is_function` 查註冊表與本地定義。
新 efun：mmorpg_script_register_function/clear_functions/
functions/current，compile 選項 `function`，parse/compile
info 加 `functions`（本地定義清單）。

量測（compat_audit.py 真樹分母，前後同工具）：

| 項目 | 前 | 後 |
|---|---:|---:|
| 未知指令 distinct / body 頻率 | 107 / 290 | **18 / 24**（全為系統嫌疑） |
| 自訂函式未解析 distinct / 頻率 | 89 / 266 | **0 / 0** |
| 全域已解析 distinct / 頻率 | 0 / 0 | 22 / 194 |
| 本地已解析 distinct / 頻率 | 0 / 0 | 71 / 76 |
| 指令 distinct 已解析 | 367/474（77.4%，僅 known） | **456/474（96.2%）** |
| 指令加權已解析 | 66055/66345（99.6%） | **66321/66345（99.96%）** |

（本地 71 distinct 含 4 個與 known_commands 同名的本地定義
check_riding/is_baby/is_first_cls/smonster，故 known 列分母
由 474 變 403：本地解析的 body 頻率改計本地類。系統指令
覆蓋排除自訂函式後 distinct 363/381、加權 66051/66075，
與前 367/385、66055/66079 同率。）

整樹執行（npc_tree_load.py --ontimer-all --exec-sample 500，
預載 db+假玩家）：functions=195、registered_functions=195、
unsupported_scripts 249 -> **23**；自訂函式未解析 error
OnInit 3 -> 0、OnTimer 1 -> 0、主入口 16 -> 0；ok
OnInit 1496 -> 1499/1530、OnTimer 3720 -> 3721/4060、
主入口 413 -> 473/500（含 warp 無連線 guard 已修的 50，
非本批單獨貢獻；執行更深使 step limit 9 -> 13）。
誠實保留：handler 的 NPC 身分（strnpcinfo/getnpcinfo/mes
封包 npc 名）仍為呼叫者 NPC，未切到函式名；getvariableofnpc
對 function 物件仍可查（rAthena 不可）；函式參數傳值
（陣列為引用），refs 寫回僅 handler 指令；重複函式定義
後載覆蓋不報錯（真樹 195 個無重複）。

## ro 背包/倉庫/交易/公會真封包形狀（任務段 A，2026-12-24）

packetver_d 新增四族代表封包（公開形狀撰寫、近似處註明，
不複製第三方整包封包表；driver 通用不動，只改 LPC 設定與
map_d 接線，結算全走既有 social_d/trade_d）：

- **背包/裝備清單**：經典 `0x00a3/0x00a4`、`>= 20180704`
  （與 wide_item_id 同門檻）現代 `0x0b09/0x0b0a`，紀錄
  item_id 寬度依門檻（一般窄 10/寬 12、裝備窄 26/寬 28
  bytes，含 refine/cards/expire/bound）。進圖 + load-end
  送清單，index 2 起與既有使用/穿脫快照同序；`0x00af`
  移除通知、`0x00b0` 補 zeny（var 20）同步。以 aegis
  種類為一格（同種裝備合併、index 位移為誠實骨架），
  現代隨機選項/階級尾端未建模。
- **倉庫**：`0x00a5/0x00a6` 清單（index 1 起）、`0x00f2`
  容量、`0x00f3/0x00f4` 存入、`0x00f5/0x00f6` 取出、
  `0x00f7/0x00f8` 關閉，接 social_d 帳號倉庫/公會倉庫
  結算（同族封包、session 路由）；開倉經 NPC script 或
  新增 `@storage [guild]`。現代倉庫 cmd 未查證可信，
  維持經典族；失敗以聊天回報 + 重送清單（近似）。
- **交易**：`0x00e4-0x00f0` 邀請/接受/加物品/zeny
  （index 0）/鎖定/最終確認/取消，接 trade_d escrow
  （雙方鎖定原子交換、清單/zeny 同步）；ack 結果碼與
  `0x00ed` 語意近似，託管移除（undo）未做。
- **公會**：`0x0165` 建立/`0x0168` 邀請/`0x016b` 加入/
  `0x016c` 所屬（進圖推送）/`0x014d` 選單→`0x01b6`
  基本資訊、`0x0154` 成員列表/`0x016d` 異動通知/
  `0x016e/0x016f` 公告/`0x0172/0x0173` 離開/
  `0x017e/0x017f` 聊天，接 social_d；同盟/敵對/職位/
  技能封包未對齊，離線成員欄位填 0。

驗證：自帶測試 6487 -> **6563/6563**（mmorpg_packetver
新增四族 encode/decode 長度與 handler 形狀檢查 + 經典
門檻窄紀錄）；`tools/ro_client_e2e.py` 擴充進圖清單、
倉庫存取、雙 client 交易、公會全流程，全通；
`tools/mmorpg_e2e.py` 不退步（E2E OK）。順修實例
refine 缺鍵時 encode missing field（map_d 6 處同形）。
誠實保留：未真 RO client 實機；露天/郵件/拍賣/寵物/
城戰 ro 真封包仍未對齊（demo 完整）。

## instance NPC 複製 + 冷卻持久化 + boss 偵破隱匿（任務段 B，2026-12-24）

- **instance NPC 複製**：定義新增 `no_npc`（對齊
  instance_db NoNpc，opts 可覆寫）。`no_npc=0` 建立時把
  模板地圖 script NPC + shop 複製進實例地圖：clone 名
  `"<instance_id>@<原名>"`（與 script `instance_npcname`
  同形狀，donpcevent/getvariableofnpc 以此對映），存
  npc_d 獨立 instance 表（不進主表計數，compile_all/
  OnPCLogin 不掃 clone；resource 重載時 live clone 重新
  註冊）。clone 與原 NPC 共用 compiled script id，但
  `.` 變數作用域獨立、`'var` 走該實例作用域（player-less
  OnInit/OnTimer/donpcevent 亦然），OnInit 在實例內重跑；
  銷毀清理 compiled/labels/`.` 變數/timer（persist 不
  殘留 script_d.o，開機亦清 clone 名殘留），重置清理後
  重新複製。enablenpc/hidenpc/movenpc/OnTouch/shop 查詢
  皆認 clone。範例：封印試煉場模板 prt_maze01 迷宮守衛
  加 OnInit（`.ready`/`'guard_ready`）與「完成試煉」選項，
  新增 script 指令 `instance_complete`（known_commands
  433 -> 434）。誠實保留：warp 不複製（出口走
  leave_instance）；同模板同名 NPC clone 名衝突後者覆蓋；
  ro 模式 clone 無 entity/NAID 呈現（demo 對話以 clone
  名，真 client memorial 仍未對映）；單人可建立未改。
- **冷卻持久化**：cooldowns + next_id 落 journal store
  （`mmorpg_store_*`，`/data/instance.journal/.snapshot`，
  比照 account_d：journal 權威 + `/data/instance.o`
  相容檢視、舊 .o 遷移），完成起冷卻即落盤、重啟不
  清除、id 不重用；過期條目開機/查詢/sweep 清理
  （記憶體 + journal delete）。新增 `clear_cooldown`
  管理 API。實例本身仍不跨重啟；map node role 不落盤
  （coordinator 權威路由未接，誠實形狀）。
- **boss 偵破隱匿**：map_d LPC 設定 `boss_detect_pct`/
  `detector_detect_pct`（預設皆 100）+ `race_detect_pct`
  種族表（預設空），判定形狀：Modes `detector`
  （MD_DETECTOR）、boss 級（Class Boss 或 Modes
  boss/mvp）、種族三者取大，機率 <100 每次索敵/攻擊
  檢查擲骰（proc_roll 確定性序列）。接線：AI acquire
  索敵（未偵破清 native behavior 目標停止追蹤）、
  mob_ai_attack（索敵後隱匿亦脫離）、mob_attack_player
  攻擊閘門、mob_counter 候選選擇、assist 加入仇恨
  （被打本體 damage aggro 不受限）。一般怪對隱匿仍
  無效（索敵/攻擊皆擋）。範例 boss 黃金蟲 1086
  （Class Boss + Detector，手寫範例數值）入
  mob_db_sample（23 -> 24 列）。
- 驗證：自帶測試 6563 -> **6631/6631**（mmorpg_instance
  clone 對話/作用域/重置銷毀/no_npc、冷卻 daemon 重載
  重啟形狀/過期清理、boss 攻擊真結算；sc_expand 偵破
  機率/種族設定與索敵；mmorpg_formula 黃金蟲列）；
  `tools/mmorpg_e2e.py` 擴充實例內 clone 守衛對話完成
  試煉 + 冷卻跨重啟擋建立（instance 資料檔隔離），
  E2E OK；`tools/ro_client_e2e.py` 不退步（exit 0）。
  未改 C#（driver 通用，機制全在 LPC）；未打包。

## SC 剩餘 + 公式逐值 + www 完整化 + 真樹覆蓋（任務段 C，2026-12-24）

審計重跑（compat_audit.py --skip-parse，真樹/真表分母）：

| 項目 | 前 | 後 |
|---|---:|---:|
| SC 加權認識 | 91.5%（1739/1901） | 91.5%（1739/1901） |
| SC 加權 flat 結算 | 57.8%（1099/1901） | **58.2%**（1106/1901） |
| SC 加權閘門結算 | 11.8%（225/1901） | **13.0%**（247/1901） |
| SC 加權真結算 | 69.6%（1324/1901） | **71.2%**（1353/1901） |
| SC distinct 真結算 | 193/359 | **201/359** |
| sc_table 只記錄 | 35 | **26** |

- **SC 只記錄 35 項清掃**：可真結算 9 項補齊——
  SC_EDP（renewal 武器/裝備 ATK 率 250+30×等級%，即
  attack_rate +150+30×等級）、SC_DPOISON（def/def2
  ×75/100 → defense_rate -25，週期掉血既有）、
  SC_LHZ_DUN_N1..4 + SC_GLASTHEIM_HIDDEN（條件型
  race2_damage/race2_sub 閘門池，item_d 依 mob
  RaceGroups 群組消費 val1 增傷/val2 減傷；連帶
  bAddRace2/bMagicAddRace2/bSubRace2 bonus 條件池
  接入物理/魔法/受傷結算，RC2_ 前綴選擇器亦比對）、
  SC_DEADLYINFECT（spread_debuff 閘門，map_d 每 2 秒
  把負面 SC 傳給同圖 3 格內玩家/魔物，REFRESH 免疫/
  抗性閘門同路徑）、SC_MTF_MLEATKED（autocast_endure
  閘門，受擊以 val2 千分比機率 autocast SM_ENDURE）。
  剩 26 項誠實只記錄：視覺標記（HAT_EFFECT/MOONSTAR/
  STRANGELIGHTS 等）、Shadow Chaser 技能名假陽性
  （FATALMENACE/TRIANGLESHOT/ESCAPE 等出現在 item_db
  bSkillAtk 而非 status.yml）、SC_PUSHCART（推車本體
  走 OPTION_CART，移動速度結算未建模）、SC_ITEMSCRIPT/
  SC_BOSSMAPINFO/SC_HALLUCINATION（標記/視覺）。
  審計工具順修 stat 名 regex（race2_* 含數字曾漏計）。
- **公式逐值**（formula_d，詳見 FORMULAS.md）：屬性表
  逐值對齊 db/re/attr_fix.yml 400 格（舊骨架 117 格
  不符，如無打靈1 0→90、火打水1 50→90、聖打不死1
  150→125；renewal 表無負值吸收格）；變動詠唱素質
  縮短接線（1-sqrt((2×DEX+INT)/530)，map_d
  effective_cast_ms 套變動段，固定段不受影響）；
  ASPD renewal 形狀函式（sqrt(DEX²/5+AGI²/2)×0.25
  +196-武器延遲，上限 193/養子 190；逐職逐武器延遲
  表未匯入，job_d aspd() 骨架公式不變，誠實標記）；
  經驗/掉落等級差表經對照 level_penalty.yml 已逐值
  一致（測試斷言鎖定）；硬防倍率 (4000+DEF)/
  (4000+10×DEF) 經對照 battle.cpp 一致。
- **www 完整化**：倉庫（個人/公會開倉、存入、領出
  含實例 uid、關倉，0x00c1-0x00c4）、公會（建立/
  邀請/接受/拒絕/離開/解散/列表/成員/公告/同盟敵對
  顯示 0x00be-0x00c0 + 新增 demo 公會聊天 op18 廣播
  0x008d）、交易（邀請/接受/拒絕/放物品/zeny/鎖定/
  取消/狀態 0x00c7-0x00c9）、郵件（寄送含附件與
  zeny/收件匣/讀信/領附件/退信 0x00ce-0x00d1）、
  拍賣（列表/上架/出價/一口價/取消 0x00d8-0x00da）
  UI 全接 demo 封包，繁中介面。
- **真樹主入口/OnTimer 覆蓋**（npc_tree_load.py
  --ontimer-all --exec-sample 500，同工具前後對照）：
  OnInit 1499→**1520/1530（99.3%）**、OnTimer
  3719→**4013/4060（98.8%）**、主入口抽樣
  473→**476/500（95.2%）**。主因：enablenpc/
  disablenpc/donpcevent unknown NPC/event 對齊
  rAthena 語意（SCRIPT_CMD_FAILURE 只警告、script
  續跑，donpcevent 回 0），原我方中斷 script 為過嚴；
  另補 defpattern/activatepset/deactivatepset/
  deletepset（聊天 pattern set，map_d on_chat 以
  regexp 比對命中跑 label）、wedding（特效視覺形狀）、
  setvariableofnpc 參數序兩形（set getvariableofnpc
  編譯形）、killmonster "All"、setelementofarray
  非陣列起步。known_commands 434→439。剩餘錯誤主為
  step limit（13/10，迴圈嫌疑）、monster unknown mob
  （16，資料缺口）、setvariableofnpc 殘餘形狀、
  guardian castle template（5）、callshop/delitem
  資料缺口——誠實保留未灌。
- 驗證：自帶測試 **6680/6680**（42 檔，新增
  sc_record35）；mmorpg/www/ro e2e 全通（mmorpg e2e
  怒爆傷害上界因屬性表逐值 50%→90% 調整斷言）。
  未改 C#、未打包。

## SC 只記錄 26 項真結算批（2026-12-26）

盤點 sc_table stat="none" 26 項（對照 rAthena
db/re/status.yml + src/map/status.cpp/battle.cpp/
skill.cpp 消費端，只讀未複製）：

- **真結算 6 項**：SC_PUSHCART（官方移速懲罰
  +(50-5×MC_PUSHCART 等級)% 移動延遲，skill_d
  依等級給 speed_rate 負值、script 路徑 val1 為
  車型以 -25 近似）、SC_FEINTBOMB（_Feintbomb
  Invisible+NoPickItem，hide 閘門連帶擋拾取/
  用道具）、SC_AUTOSHADOWSPELL（MATK += val4
  =技能等級×5，apply_sc_values 特例；普攻自動
  施法觸發未建模）、SC_IGNORANCE（NoCast）、
  SC_SHADOWFORM（NoCast/NoAttack/NoConsumeItem
  閘門；傷害轉移給施法者未建模）、SC_BLOODYLUST
  （NoCast + 連動施加同到期 SC_BERSERK，官方
  UNT_BLOODYLUST 強制狂暴形狀；脫裝備閘門未建模）。
  閘門消費在 map_d player_sc_gate（新增 no_consume）。
- **誠實維持只記錄 20 項**：視覺/帽子特效 10
  （SC_HALLUCINATION 純畫面扭曲 + STRANGELIGHTS/
  DECORATION_OF_MUSIC/TIME_ACCESSORY/HAT_EFFECT/
  MOONSTAR/SUPER_STAR/LJOSALFAR/MAPLE_FALLS/
  MERMAID_LONGING 皆 BlEffect）、Shadow Chaser
  技能名假陽性 7（SC_FATALMENACE/TRIANGLESHOT/
  ESCAPE/MAELSTROM/DIMENSIONDOOR/STRIPACCESSARY/
  CHAOSPANIC，分母提及為 item_db bSkillAtk/
  getskilllv 而非 status 狀態，不灌結算）、
  標記/容器 3（SC_BOSSMAPINFO 無 boss 地圖資訊
  系統、SC_REPRODUCE 複寫標記、SC_ITEMSCRIPT
  物品 script 容器）。
- 連帶：sc_table 快取（熱路徑免重建 249 項
  mapping，sc_expand 評估預算）、debuff 判定
  mapping 快取、mmorpg_e2e items 斷言 88→89
  （寵物批孵化器後未同步，順修）。

審計重跑（compat_audit.py --skip-parse，真樹/真表分母）：

| 項目 | 前 | 後 |
|---|---:|---:|
| SC 加權認識 | 91.5%（1739/1901） | 91.5%（1739/1901） |
| SC 加權 flat 結算 | 58.2%（1106/1901） | **58.9%**（1120/1901） |
| SC 加權閘門結算 | 13.0%（247/1901） | **16.1%**（306/1901） |
| SC 加權真結算 | 71.2%（1353/1901） | **75.0%**（1426/1901） |
| SC distinct 真結算 | 201/359 | **206/359** |
| sc_table 只記錄 | 26 | **20** |

- 驗證：build 無 error（既有 warning）；自帶測試
  6883 -> **6909/6909**（42 檔，sc_record35 新增
  六項結算/閘門斷言、mmorpg_formula 推車移速）；
  mmorpg_e2e 全通。FluffOS testsuite 未動 efun 面
  未重跑；未改 C#、未打包（內建 lib 同步留待
  打包批）。
