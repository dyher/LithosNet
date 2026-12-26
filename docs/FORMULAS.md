# 戰鬥與交易公式（rAthena 形狀對齊）

公式設定集中在 `mudlib/adm/daemons/formula_d.lpc`（LPC 資料），
`map_d` 的普攻、傷害技能、受擊、商店結算與 `skill_d` 的屬性
查詢共用同一套。driver 只提供通用 `mmorpg_combat_batch`
（variance/暴擊擲骰，seed 確定性：同 seed 同結果）。

**誠實註記**：形狀比照 rAthena（屬性表、體型表、hit/flee、
低買/高賣表），數值為本骨架量級近似，非 rAthena 逐值複刻。
硬防百分比減傷已進戰鬥池（`combat_atk_def`，battle_config
`renewal_hard_defense` 預設開，可切回線性扣除）；sample
量級下防禦效果較弱屬已知取捨。
換遊戲/校準真表時只換 `formula_d` 的數字，不動呼叫端。

## 屬性相剋（10 屬性 x 4 級）

攻擊屬性 x 防禦屬性 x 防禦方 `ElementLevel` 1..4 的百分比表
在 `formula_d` 的 `element_table`（LPC 資料，逐格列出）。
規律：相剋 >100 每級 +25（上限 200）、被剋 <100 每級 -25
（下限 0）、同屬性抗性隨等級加深、100/0 不隨等級變。
同屬性/被剋在 rAthena 的負值（吸收回復）夾到 0，不做屬性
吸收治療。

Lv1 摘要（列 = 攻擊，欄 = 防禦，單位 %）：

| 攻＼防 | 無 | 水 | 地 | 火 | 風 | 毒 | 聖 | 闇 | 靈 | 不死 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| 無 | 100 | 100 | 100 | 100 | 100 | 100 | 100 | 100 | 0 | 100 |
| 水 | 100 | 25 | 100 | 150 | 50 | 100 | 100 | 100 | 100 | 100 |
| 地 | 100 | 100 | 25 | 50 | 150 | 50 | 100 | 100 | 100 | 100 |
| 火 | 100 | 50 | 150 | 25 | 100 | 100 | 100 | 100 | 100 | 100 |
| 風 | 100 | 150 | 50 | 100 | 25 | 100 | 100 | 100 | 100 | 100 |
| 毒 | 100 | 100 | 125 | 100 | 100 | 0 | 50 | 50 | 50 | 25 |
| 聖 | 100 | 100 | 100 | 100 | 100 | 100 | 0 | 125 | 100 | 150 |
| 闇 | 100 | 100 | 100 | 100 | 100 | 100 | 125 | 0 | 100 | 0 |
| 靈 | 100 | 100 | 100 | 100 | 100 | 100 | 75 | 75 | 125 | 100 |
| 不死 | 100 | 100 | 100 | 100 | 100 | 50 | 0 | 100 | 100 | 0 |

例：火打地1 = 150%、火打地4 = 200%、火打水1 = 50%、
無打靈 = 0%、聖打不死1 = 150%。

攻擊屬性來源：技能 `Element` 優先；無屬性物理技能與普攻
繼承武器屬性（`bonus bAtkEle,Ele_Fire`，如火箭矢）；
魔法繼承 `bMagicAtkEle`。受擊時 mob 的 `Element` 對玩家
防具屬性（`bDefEle`，預設無屬性）結算。

## 武器體型修正

武器 `SubType` x 目標 `Size`（Small/Medium/Large）百分比表
在 `formula_d` 的 `size_table`：短劍 100/75/50、單手劍
75/100/75、雙手劍/槍 75/75/100、斧 50/75/100、釘錘
75/100/100、杖 100/100/100、弓 100/100/75、拳刃
100/75/50、拳套（Katar）75/100/75、書 100/100/50、
樂器/鞭 75/100/75。空手/未知 SubType = 100。
只套物理（普攻 + 物理技能），魔法不套。

## 命中 / 迴避 / 暴擊

- `hit = base level + DEX + flat hit 加成`
  （flat = 裝備/狀態聚合扣掉 DEX 折算部分；被動梟鷹之眼
  每級 +1、禿鷹之眼每級 +1 併入）
- `flee = base level + AGI + flat flee 加成`
- mob 同形狀：`hit = level + dex`、`flee = level + agi`
  （mob_db 六圍）
- 命中率 `% = clamp(80 + hit - flee, 5, 100)`
  （骨架近似上限 100：低階怪必中、教學流程穩定）
- 完全迴避 `bFlee2` 先擲，再擲命中率
- 暴擊率 `% = clamp(LUK/3 + flat 暴擊加成 - 目標 LUK/5, 0, 100)`
  （flat 含 `bCritical`、`bCritAddRace` 種族條件）
- 暴擊傷害 x1.4（renewal 形狀）；暴擊仍先過命中判定
  （rAthena 暴擊必中未建模）
- 擲骰走 `map_d` 的 `combat_seed` 確定性序列
  （`formula_d->roll_pct(rate, seed)`，同 seed 同結果）
- 魔法技能必中（不擲命中），物理技能逐段擲命中

## 防禦減傷 / 魔防

- 硬防：物理 `Defense`（mob_db / 裝備聚合）、魔法
  `MagicDefense`
- 軟防：物理 `VIT/2`、魔法 `INT/2`（玩家/mob 六圍）
- 硬防先經無視防禦% 折減（`bIgnoreDefRaceRate` 等彙總），
  再以 `(4000+DEF)/(4000+DEF*10)` 百分比倍率套攻擊池，
  軟防另行扣除（`formula_d->combat_atk_def`；旋鈕關閉時
  回線性硬防扣除）
- 傷害（variance/暴擊前）`= 5 + 攻擊池 x 硬防倍率 - 軟防`，
  攻擊池先乘條件加成（種族/屬性/體型/階級 bonus，如
  `bAddRace`/`bAddEle`/`bAddSize`）、體型修正、屬性倍率
- 受擊 `sub_*` 條件減傷（`bSubRace` 等）以百分比折減
  mob 攻擊池
- `formula_d->defense_reduction_pct` 提供減傷百分比
  顯示/測試查詢

## 商人技能與被動

- `MC_DISCOUNT` 低買：折扣表等級 1..10 =
  7/9/11/13/15/17/19/21/23/24%，買價
  `max(1, price x (100 - 折扣) / 100)`，商店查詢顯示
  折扣後價
- `MC_OVERCHARGE` 高賣：同表加成賣價
- `TF_DOUBLE` 連續攻擊：每級 +5% 雙擊機率（上限 50%），
  與 `bDoubleRate` 同池
- `AC_OWL` 梟鷹之眼 / `AC_VULTURE` 禿鷹之眼：併入 hit
  （見上）
- `SM_RECOVERY` 快速回復、`MC_VENDING` 露天商店：
  被動形狀已入技能樹，回復 tick / 擺攤系統未建模
  （誠實缺口，不假裝結算）

## 技能效果形狀（第 3 段補齊）

- 傷害：狂擊、怒爆（火）、火/冰/雷箭、念力連擊（靈、
  多段）、二連矢（多段 + 箭矢消耗）、箭雨（濺射）
- 狀態：霸體、加速術、天使之賜福、天使之護、心神凝聚、
  隱匿（flee 加成形狀；完整不可選取隱身未建模）、
  手推車使用（`SC_PUSHCART` + `OPTION_CART` 位元；
  推車倉庫未實作）
- 治療/解除：治癒術、急救術（固定小量 5 + 等級x2）、
  治療術、解毒
- 地面/陷阱：光之障壁、安全之牆、定位陷阱
  （`TargetType: Trap` 地面區，消耗陷阱道具，怪踩中
  `SC_ANKLESNARE` 定身停手，觸發一次後消失）

## Renewal 等級差修正與素質公式（段 2）

- 等級差經驗修正（`formula_d->exp_level_factor`，LPC 設定
  表）：差值 = 魔物等級 - 玩家等級。打高 3..15 級經驗
  105..140%（高 10 級最高 140%），高 16 級以上驟降 40%；
  低 6 級起 95% 遞減至低 31 級以上 10%。`map_d`
  grant_rewards 套 Base/Job 經驗；MVP 經驗不套（rAthena
  分表形狀）。
- 等級差掉落修正（`drop_level_factor`）：只遞減不加成，
  差 ±4 起 90%、±7 80%、±10 70%、±13 60%、±16 以上 50%。
  只套魔物本體掉落；MVP 掉落與裝備額外掉落不套。
- status ATK（近戰）= BaseLv/4 + STR + DEX/5 + LUK/3；遠程
  主副項 STR/DEX 互換。status MATK = BaseLv/4 + INT +
  DEX/5 + LUK/3。軟防 DEF = VIT/2 + AGI/5 + BaseLv/2，
  軟魔防 MDEF = INT/2 + VIT/5 + BaseLv/4。硬防減傷倍率
  = (4000+DEF)/(4000+DEF*10)（百分比）。
- 誠實註記：上述為 Renewal 形狀對齊（整數除法近似），
  readparam bAtk/bMatk/bDef/bMdef 以此查詢；硬防百分比
  減傷已進戰鬥池（普攻/技能/受擊/PvP 四站點）。
- 影子裝備：六欄位與一般裝備同時穿著，EquipScript bonus
  與裝備攻防同池彙總（item_d query_equip_bonus 逐欄位
  走訪）；影子精煉/套裝效果未建模。

## 特性素質 POW/STA/WIS/SPL/CON/CRT（本批）

資格：四轉/靈魂使者（或 BaseLv >= 200 的擴充職業）
才有特性池；每項上限 100，配點成本扁平 1 點/級。
點數來源（char reconcile 對帳，升級/轉職/載入補發、
不倒扣）：四轉 JobLv 每級 1 點（JobLv 70 累計 70）+
BaseLv 201..275 每級 2 點（275 累計 150）；滿級總池
220。`statusup2 bPow{,amount}`/封包 0x00d2 op1 配點，
`readparam(bPow..bCrt/bTraitPoint)` 查詢。

結算效果（`formula_d->trait_effects`，輸入先逐項
clamp 0..100，整數除法）：

| 特性 | 效果 |
|---|---|
| POW | 物理傷害 +POW/2 %、ATK 池 +POW |
| STA | 最大 HP +STA/2 %、DEF +STA/5、狀態抗性 +STA/4 % |
| WIS | 最大 SP +WIS/2 %、MDEF +WIS/5 |
| SPL | 魔法傷害 +SPL/2 %、MATK 池 +SPL、治療量 +SPL/4 % |
| CON | HIT +CON/2、FLEE +CON/4、詠唱縮短 CON/4 % |
| CRT | 暴擊率 +CRT/3、暴擊傷害 +CRT/2 % |

接線（map_d）：普攻/物理技能攻擊池乘 (100+phys%)%
且有效攻擊加 pow_atk；魔法傷害乘 (100+magic%)% 且
MATK 池加 spl_matk；HP/SP 上限、DEF/MDEF、HIT/FLEE、
暴擊率/暴擊傷害倍率、治療量、詠唱時間同池彙總
（寵物常駐加成亦併入同一攻擊/防禦池，見下）。

逐值表形狀（內容深化批）：`trait_table()` 回每項
特性 0..100 共 101 列結算值、`trait_value_at(trait,
points, key)` 單值查詢，`trait_effects` 改查表彙總；
滿值量級 POW attack_pct 50/pow_atk 100、SPL magic
50/spl_matk 100/heal 25、STA hp 50/def 20/resist 25、
WIS sp 50/mdef 20、CON hit 50/flee 25/cast 25、CRT
crit 33/critdmg 50。誠實註記：逐值表目前由公式生成
（線性近似），非 rAthena 真表（真表有分段與裝備/
技能特性加成 bPow 等 bonus 欄位）；真表校準時只換
trait_table 生成來源，呼叫端不變。

## 寵物親密度與坐騎（本批，pet_d）

- 親密度 0..1000：孵化初始 250、餵食 +20（消耗
  定義食物）、收回回蛋保留親密度再孵化；飢餓值
  0..100 初始 100（隨時間衰減/餵食回滿的節奏
  骨架）。親密度 >= 750 且寵物啟用時，定義表常駐
  加成（攻擊/防禦/暴擊等）併入戰鬥池；寵物技能
  （定義 skill 欄位）結算未建模。
- 捕捉：消耗馴服道具，成功率萬分比（定義 tame_rate
  骨架值，script petcapture 以亂數擲，封包 op7 同）。
- 坐騎速度 %：大嘴鳥 25、飛龍 30、狼 25、獅鷲獸
  35（狀態同步 0x00d4 kind12 與 OPTION_RIDING
  位元；移動節奏/速度結算未建模，誠實缺口）。

## 段C 逐值對齊（2026-12-24）

- 屬性表逐值對齊 rAthena `db/re/attr_fix.yml`
  （10×10×4=400 格；舊骨架近似表 117 格不符）。
  renewal 表值域 0..200 無負值吸收格；例：無打靈1
  90、火打水1 90/水3 70、聖打不死1 125/不死4 200、
  水打毒1 150、毒打地1 150。`element_factor_raw`
  回原表值，結算 `element_factor` 夾 0（防禦形狀）。
  上方 Lv1 摘要表為舊骨架值，以 formula_d 表為準。
- 變動詠唱素質縮短接線：剩餘率
  `1 - sqrt((DEX×2 + INT) / 530)`（vcast_stat_scale
  預設 530），`formula_d->variable_cast_stat_pct`
  （DEX/INT 10/10 → 76%、2×DEX+INT ≥ 530 瞬發）；
  map_d `effective_cast_ms` 套於變動段（裝備池結算
  後），固定段不受素質影響，特性 CON 縮短再套總和。
- ASPD renewal 形狀：`formula_d->aspd_renewal`
  = `sqrt(DEX²/5 + AGI²/2)×0.25 + 196
  + fixed_bonus×AGI/200 - min(weapon_delay,200)`
  （弓/樂器/鞭/槍械系 DEX²/7），上限 193（養子
  190）。逐職逐武器延遲真表已匯入 formula_d
  `aspd_delay_table`（112 職覆蓋 110，Baby_Novice/
  Baby_Super_Novice 回退近似列），job_d `aspd()`/
  `aspd_weapon()` 已接線（盾牌另加 Shield 值）。
- 經驗/掉落等級差表與 `level_penalty.yml` 逐值一致
  （對照確認，測試鎖定）；硬防倍率
  `(4000+DEF)/(4000+10×DEF)` 與 battle.cpp 一致。
