# Fusion/Weiss 對照評估

評估日期：2026-12-23（唯讀查閱，未複製任何程式碼／內容進
NeolithSharp；只學形狀）
對象：https://github.com/Cypall/Fusion ，clone 於
`reference/Fusion`，HEAD `3556d17`（"update document"），
depth-1。Fusion 是 Weiss 血統的 Pascal/Delphi 7 RO 模擬器，
使用者另請 nanomuse 用 C# 復刻；本文件只評估對
NeolithSharp 的借鑒價值。

## 一句話結論

Fusion 的價值不在內容新舊（Delphi 7、Windows GUI、舊
PACKETVER、CP932 世代編碼都不借），而在**新手上手設計**：
一個 INI 檔裝全部開服旋鈕且預設值寫回自帶說明、unit 依
領域分資料夾一眼看懂、Scripts 分官方/自訂/實驗且自訂範例
依用途分類。它印證我們 ES2 扁平佈局的方向，並指出三個
可補的友善度缺口：範例庫、單檔設定索引、錯誤提示下一步。

## 1. 架構與物件模型

- 單一 GUI 程式（`weiss.dpr` -> `Application.CreateForm
  (TfrmMain)`），Login/Char/Map 三區在同一 process 內以
  unit 分：`ZONE/{Login,CharaSel,Game}.pas`。對照我們：
  driver + LPC 三 daemon，可同 process 也可多 process
  分圖——形狀相同、彈性更大，不需改。
- unit 依領域分資料夾：`CORE/`（Main/Common/Globals）、
  `ZONE/`、`DATABASE/`、`AI/`（MonsterAI/Path）、
  `FEATURES/`（Game_Master/Player_Skills/WeissINI/WAC/
  ISCS/JCon）、`SQL/`、`OLD/`（Script/Skills/
  PacketProcesses 等舊層明標 OLD）、`3RDPARTY/`。
  每 unit 是 Pascal `interface`/`implementation` 兩段：
  對外宣告與實作分離，新手先讀 interface 就懂邊界。
  對照我們：`adm/daemons/*_d.lpc` 一系統一 daemon +
  `feature/` mixin + `std/` 基底，領域分工已同形；
  差別是 LPC 沒有 interface 段，靠每目錄 README 與函式
  命名——可借「先讀宣告」的習慣：daemon 檔頭加公開
  API 索引註解（列下一批，逐檔補）。
- 資料層依 aggregate 拆檔：`DATABASE/REED_LOAD_*.pas` /
  `REED_SAVE_*.pas`（accounts/characters/pets/parties/
  guilds/castles 各一對）+ `PlayerData.pas`。對照我們：
  account_d/char_d/social_d/pet_d 各自持久化 + journal/
  snapshot，形狀同；REED 的「一 aggregate 一 load/save
  對」命名比我們更直白，文件敘述可借此詞彙。
- `OLD/` 明標歷史層、`ARCHIVED/` 放退役碼：不刪、不混。
  對照我們：repo 目前無歷史層目錄，舊形狀直接改掉；
  若未來留相容層，借此明標法，避免新手誤讀舊碼為現行。

## 2. 設定檔形狀（最值得借）

- 單一 `weiss.ini`：`[Server]`（IP/Name/三 port/經驗倍率/
  掉落/預設地圖與出生點/預設物品/死亡懲罰）、`[Fusion]`
  （PvP/最大人數/自動存檔/歡迎訊息/寵物捕捉率/刷怪率）、
  `[MySQL Server]`、`[Debug]`（ShowDebugErrors，註解明說
  給改 DB/Script 的人除錯用）。`WeissINI.pas` 把全部
  預設值**寫回** INI：新手開檔就看到每個旋鈕與現值，
  不必查文件；`Documents/config.txt` 再附一份帶箭頭
  註解的範例（「IP 調整在這裡」）。
- 對照我們：旋鈕散在 `config.mmorpg`（driver）、
  `adm/battle_config.lpc`（戰鬥/經濟）、`adm/protocols.lpc`
  （封包）、各 daemon 常數。分工對開發者正確，但新手
  「想改經驗倍率/出生點/預設物品」要先知道去哪找。
  借法（不搬家）：在 battle_config 檔頭加「新手旋鈕
  索引」——最常改的十個旋鈕、所在檔案、單位換算——
  本批已落地；長期可做一支工具把全部預設值 dump 成
  一份唯讀清單（Fusion 寫回 INI 的等價物），列下一批。

## 3. 新手上手設計

- `Scripts/` 分層：`Official Scripts/`、`Custom Scripts/`
  （再依用途分 `Item/`、`Map/`、`Player/`、
  `Recreation/`，檔名直接寫條件如 `Healer-free.txt`、
  `Healer-550z.txt`、`UltraWarper_100+300.txt`）、
  `Experimental/`、`Japanese Scripts/`、`Archive/`。
  新手找範例先選用途、看檔名就知代價，複製改名即用。
  `Database/` 同理分 Official/Japanese/Restructured。
- 對照我們：mudlib 內容是「正式內容」一棵樹，沒有
  範例庫；新手寫第一個 NPC 要從正式 NPC 反推。
  借法已落地：新增 `mudlib/examples/`（player/map/item
  分類、繁中註解的最小可複製範例，不自動載入），
  形狀學 Fusion、內容自寫。
- 文件：`Documents/` 有 compile_server.txt、config.txt、
  gm_command_en.txt、clientinfo.xml 範例——「照著做」
  文件與範例檔並排。對照我們 BUILD.md/COMPAT 已有，
  缺「第一次開服照著做」一頁：列下一批（APK/桌面
  首次開服、改倍率、加 NPC、匯入 rAthena 資源四步）。
- 錯誤訊息：Fusion 有 Debug 開關控制錯誤顯示（給改
  script 的人），但訊息本身是 Delphi 例外形狀，不借。
  借其意圖：script 未知指令錯誤本批加下一步提示
  （查覆蓋文件/自訂函式註冊方式），不只報錯名。

## 4. 不借清單

- Delphi 7/VCL GUI 單體、Windows DLL 相依（UnzDll/
  libmySQL 等）：與跨平台原生堅持衝突。
- 編譯期封包版本、舊客戶端形狀：我們協定層 LPC 設定。
- 全域變數集中（Globals/Common 大雜燴）：我們 daemon
  狀態封裝較好，不退回。
- MySQL/txt 雙存檔、INI 混 GUI 視窗座標（[Option]
  Left/Top/Width）：設定與呈現分離。
- 內容與腳本原文：授權與年代皆不複製，只學組織形狀。

## 5. 落地與下一批

本批已落地：
1. `mudlib/examples/` 範例庫（player/map/item 三類最小
   範例 + README，繁中，不自動載入）。
2. `adm/battle_config.lpc` 檔頭新手旋鈕索引。
3. script 未知指令錯誤加下一步提示。

下一批候選（等「繼續」）：
1. 全部預設值 dump 工具（一份唯讀旋鈕清單）。
2. daemon 檔頭公開 API 索引註解（interface 段等價物）。
3. 「第一次開服照著做」一頁文件。
4. nanomuse 的 C# Fusion 復刻若有 OOP 分層心得，
   回流對照本文件再借一輪。
