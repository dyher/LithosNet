# AO 幻境奇緣 — NeolithSharp + LPC 重寫骨架

用 NeolithSharp driver（通用協定引擎）+ LPC 重寫 AO server，
取代原版四 exe（Auth/Login/Game/Patch）與 MSSQL。
協定依據反組譯還原的封包表（未抓包；萃取工具與原始
分析文件不在本 repo，資料 JSON 已隨附 `data/`）。
本目錄是 repo 內的範例 lib（`examples/ao-lib`），與主
mudlib（RO 形狀）共用同一 driver，換 config 即換遊戲。

## 現況（2026-12-26 怪物分佈真座標批）

- www client（`www/index.html` 單檔繁中）：瀏覽器登入→
  伺服器列表→角色列表/創角→canvas 地圖（視野跟隨、點格/
  方向鍵/WASD 移動、點怪攻擊、點 NPC 對話、聊天、背包/
  裝備/技能面板、HP/MP 條），JS 實作 AO 框架加密，經
  wsproxy 兩段（Login→Game）binary frame 承載協定串流。
  資產在 `www/assets/`（loginbg/七城地圖 map4/10/13/17/19/
  21/23 + map0/body_female1 等），地圖依 op224 map id 切換，
  缺失時顯示色塊不中斷。瀏覽器實測未做（見驗證節 WS e2e）。

- Login `:11031`：HELLO 版本檢查（≥2.2.3）、帳密驗證、
  伺服器列表 cmd16、密碼錯 cmd15、封號 cmd17/18、舊版 cmd23。
- Game `:2000`：主動 hello、握手、再驗帳密、角色列表
  cmd30（3×92B）、選角 cmd31→21、創角 cmd32、刪角 cmd34→38。
- 進圖（內層 opcode 已還原，封包表第 9 節）：選角後狀態 20
  送 cmd51 [210 addmain]，cmd43→211、cmd42 分頁→246/265/266，
  cmd44 LOADCOMPLETE 進世界送 AOI（依地圖：213 NPC 真座標
  enabled 304 筆 + 214 MonsterDistribute 真分佈 2074 隻 +
  212 同圖玩家，`data/world.json` 由
  萃取工具產生）；cmd50 解析聊天 100/移動
  101/攻擊 102/NPC 點擊 104/技能 112，廣播依地圖，離開 215。
  出生 map13 風之聖地 (121,180) 神官落點【推斷】（七城依職業
  出生證據強、精確座標未知）；換圖 op224（參數=新 map id
  【推斷 www 形狀】）回狀態 20 重走 cmd43/42/44，TELEPORT
  事件接換圖、同圖瞬移 223。真 client 未實測。
- NPC 商店對話：NPCServerData 事件鏈 100% 切分
  （`data/npc_data.json`，313 NPC/34 商店清單，萃取自原版 NPCServerData.dat），
  op104 點擊跑事件鏈（MESSAGE 304/STORE 290/SELECT 303/
  CHECK/GET/WANT/HEAL/TELEPORT），op105 選項（商店
  1買/2賣/5離開），op106 買（清單位置序、全有全無）、
  op107 賣（背包格），291/292 清單 20B 筆，結果走
  220 頻道5+251+266。www 有對話/商店 UI（買/賣按鈕、
  物品名 `www/assets/shop_items.json`）。新手金錢 1000
  【推斷種子】。旗標僅 session 內、銀行/公會事件未建模。
- 帳號/角色存 SQLite `data/ao.db`（首次開機種示範帳號
  `hero` / `secret`，含角色 Hero）。
- 框架混淆（反轉長度 + header seed + addkey 金鑰 LOGIN/AGLAIA）
  全在 `adm/protocols.lpc` 設定，driver 只加通用機制
  （`len_invert`/`seed_offset`/`cmd_in_payload`/`addkey`）。

## 啟動

```sh
cd examples/ao-lib
# 桌面打包版：../../neolith-sharp -f config.ao（依實際路徑）
dotnet <NeolithSharp>/neolith-sharp.dll -f config.ao
# [ao] login :11031 game :2000 (SQLite /data/ao.db)
# [ao] www http://127.0.0.1:18081/ (wsproxy :5998)
```

瀏覽器開 **http://127.0.0.1:18081/** 即可玩 www client
（預填 `hero` / `secret`）。www 靜態服務預設 `:18081`、
wsproxy 預設 `:5998`（client 連
`ws://<host>:5998/<目標host:port>`，白名單
127.0.0.1/localhost/`AO_PUBLIC_IP` × login/game 實際 port）。
區網開啟時設 `AO_PUBLIC_IP=<區網IP>` 並以該 IP 開頁，
否則 wsproxy 白名單不放行。改 www/ws port 時頁面可用
URL 參數對齊：`?ws=<ws port>&loginPort=<login port>`。

環境變數：`AO_LOGIN_PORT`/`AO_GAME_PORT` 改 port、
`AO_WWW_PORT` www port（預設 18081，`0` 停用）、
`AO_WS_PORT` wsproxy port（預設 5998，`0` 停用）、
`AO_PUBLIC_IP` 伺服器列表對外 IP（預設 127.0.0.1）、
`AO_AUTOREGISTER=1` 未知帳號自動註冊（測試便利，預設關）、
`AO_DROP_MULT` 掉落機率倍率（測試便利，預設 1）。

## 真 client 實測（未驗證）

1. client `IPData.ini`：LoginServer 的 `ServerPort` 改 **11031**
   （完整包原值 11030 是 Patch port，錯值）、`ServerIP` 改
   server 所在 IP；Patch 段可忽略（本骨架無 Patch server，
   client 若先連 Patch 更新需另行處理）。
2. 用 `hero` / `secret` 登入 → 選伺服器 → 角色列表 → 選角進圖。
3. 卡住時回報 client 畫面 + server log（`[ao-login]`/`[ao-game]`），
   伺服器列表 72B 與角色 92B 欄位佈局為推斷，實測後校準。

## 驗證

```sh
# 伺服器需 AO_AUTOREGISTER=1 AO_DROP_MULT=100 啟動（e2e 用新帳號）
python3 tools/ao_client_e2e.py   # 登入->map13真座標AOI->NPC/商店->
                                 # 诗人傳送換圖map10->打真分佈怪->背包/技能
python3 tools/ao_ws_e2e.py       # HTTP index/資產 + 經 wsproxy
                                 # 登入->選角->進圖->移動->聊天
                                 # [www][ws][login][game] port 可傳參
```

目錄：`adm/`（master/boot/protocols/daemons）、`cmds/`（預留）、
`data/`（SQLite）、`include/`、`clone/`、`tools/`（e2e）、
`www/`（www client + assets）。
