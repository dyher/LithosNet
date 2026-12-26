# TMW（The Mana World）對照評估

查證日：2026-12-23。主 repo：<https://github.com/themanaworld/tmwa>
（tmwAthena，GitHub 為鏡像，主站在 git.themanaworld.org），
組織下另有 tmwa-server-data、tmwa-client-data、evol-hercules 等。
只讀評估，未複製程式碼/內容進本 repo。

## 一句話結論

TMW 是高度可行的**第二個 lib 形狀**，比 rAthena 小一個量級：
它 2004 年從 eAthena fork（tmwAthena），我們已有的
Login/Char/Map、rAthena npc script 載入、舊 RO 封包形狀都能
重用；新工作只有三塊——tmwAthena 協定 profile、TMX/.wlk
地圖、舊式 txt db + client-data XML。

先校正前提：公開資料顯示不是「放棄 Hercules、回歸 TMW」
單線，而是**雙線並存、主線從未真的切換**。

## 架構演進

| 階段 | 內容 |
|---|---|
| 2004 eAthena → tmwAthena | 從 RO 模擬器 fork 改自訂內容 2D MMORPG；三程序 login/char/map（tmwa-login/char/map，另有 tmwa-admin），flatfile 存檔 |
| 2009 Mana 分家 → ManaServ | 通用 client+server 新設計，從未成為 TMW 主線，後由 Source of Tales 使用；Mana 2012 年 0.6.1 後休眠，TMW 靠 ManaPlus fork |
| 2016 起 Evol/Evol2 | Hercules+插件做 Evol2 協定；TMW 一度計畫移植主世界到 Hercules（rEvolt），主服標 deprecated 改名 Classic/Legacy |
| 2024-02 回歸主線 | 論壇投票移除 deprecation：Hercules 移植 lag、進度停滯，主服仍最活躍，焦點回 TMW 主服與 Moubootaur Legends |
| 現況 | 主服 = tmwAthena（server.themanaworld.org:6901）；Moubootaur = Evol2/Hercules beta；Source of Tales = ManaServ；Source of Mana = Godot 重做。組織 2024-08 改名 Manasource |

近期動態：Mana client 0.7（2025-08-21，13 年來首個大版本，
SDL2/C++17，同時支援 tmwAthena 與 ManaServ 協定）、0.8
（2026-08-27）；內容/server 持續更新；repo 鏡像更新至
2026-12-22 前後；play.themanaworld.org 是 Mana client 的
WebAssembly 版，經 WebSocket-to-TCP proxy 連 tmwAthena——
跟我們 www/ 免端頁遊路線同形，值得直接對照。

## 內容自訂形狀

- **npc script**：老 eAthena 方言，檔頭 **pipe 分隔**
  （`map,x,y,dir|script|Name|spriteID,{...}`），另有
  warp/shop/monster/mapflag/function；本體 mes/next/menu/
  close、label、callfunc/callsub、變數前綴與 rAthena 同源。
  命令集是 eAthena 時代子集，另有 TMW 專屬：quest log、
  getitemlink（對話內物品連結）、魔法學校（General/Life/
  War/Transmutation/Nature/Astral，聊天打 `#咒語` 施放、
  focus skill 只能專注一個）、**無職業、六圍自由配點**。
  規模：141 張地圖、NPC 總計 10,172（warps 848、shops 40、
  scripts 1,074、mobs 8,210）——script 量比 rAthena 整樹
  小一個量級。
- **db**：舊式逗號 txt（item_db 依部位拆檔約 1,085 件、
  mob_db 依等級拆、mob_skill_db、skill_db），欄位與老
  eAthena 同代，非 rAthena YAML。流程值得注意：物品先寫
  `world/map/db/item_db.conf`，跑 `tools/evolved.py` 生成
  各 server db——單一來源生成多目標，與我們資源復用思路同構。
  client 端 XML 全家桶（items/monsters/npcs/skills/
  effects/emotes/hair/attributes.xml + PNG sprite + dye 染色），
  server db 與 client XML 靠 ID 對齊。
- **地圖**：Tiled **.tmx**（32px tile、collision layer）；
  server 讀轉換出的 **.wlk walkmap**。地圖名如 `001-1.gat`
  是歷史遺留，內容不是 RO GAT。TMX collision 轉我們的
  格子地圖即可，比解析 GAT 簡單。
- **協定三套不要混**：(1) tmwAthena：TCP login 6901/
  char 6122/map 5122，封包 ID 沿用老 RO（0x0064/0x0065/
  0x0072 等）但欄位二十年已分岔，不等於任何 packetver；
  (2) Evol2：Hercules+插件，封包加 offset 擴充；
  (3) ManaServ：ENet reliable UDP、Lua scripting、共用
  XML、自訂訊息命名——完全另一條線。

## 改做 TMW lib 可行性

| 資源 | 形狀 | 工作量 |
|---|---|---|
| npc script（1,074 + warps/shops/mobs） | 近直接吃：加 pipe 檔頭解析、老命令子集對照、TMW 專屬命令 LPC 回呼 | S–M |
| item/mob/skill db（txt） | 小轉換器，或直接吃 item_db.conf 單一來源 | S |
| 地圖 TMX/.wlk（141 張） | 小轉換器：collision → 格子 | S |
| client-data（XML+PNG+dye） | 原樣當靜態資源供應，driver 不解析 | S |
| tmwAthena 協定 | 新 profile `NEOLITH_PROTOCOL=tmwa`：重用 framing 與三伺服器狀態機，封包表逐包對照；比對齊真 RO packetver 小（種類少、無加密混淆） | M |
| Evol2/Hercules 插件 | 暫緩：再對齊一套插件語意，收益低 | L |
| ManaServ | 不做：UDP+Lua+XML 全新棧，屬另一專案 | XL |

總量級 **S–M**。主要風險不在量，在協定欄位逐包核對與
魔法/quest 玩法語意的 LPC 實現。授權：tmwa-server-data
為 GPL-2.0，client-data 資產授權需逐項確認；做相容載入器
沒問題，整包內容再分發前要查授權（與 rAthena 資源同理）。

## 借鑒 / 不借

借鑒：無職業+魔法學校+focus skill 玩法形狀（driver 通用性
第二驗證場景，證明 LPC 內容層不綁 RO 職業樹）；
item_db.conf 單一來源生成多目標 db；TMX/Tiled 地圖管線
（通用 tilemap 載入 efun 形狀）；quest log、對話物品連結、
任務指示器 QoL；WASM client + WebSocket proxy 免端路線；
client/server 共用 XML 與 dye 染色資源組織。

不借：flatfile 存檔與 tmwa-admin 維護（已有 journal+
snapshot）；pipe 檔頭/老 txt 當我們自己的內容格式（只做
相容載入，lib 內部維持 ES2 扁平+LPC）；Evol2 packet
offset 式擴充（插件綁死 Hercules）；ManaServ UDP/Lua 全棧
（不引入第二腳本語言）；「主服標 deprecated 等移植」的
遷移策略——TMW 用十年證明大爆炸移植會停滯，逐批對齊+
資源復用橋才是對的節奏，TMW lib 也應照此。

## 誠實保留

evol-hercules 插件完整清單未逐項查；tmwAthena 與 RO 封包
逐包欄位差異未統計（M 量級為估計，動工前需逐包對表）；
evolved namespace 是否仍維護說法不一；ManaServ 本體
2025–2026 活躍度未查證；client-data 各資產授權未逐項查；
repo 更新日期來自 GitHub 鏡像，未查主站 commit log。
