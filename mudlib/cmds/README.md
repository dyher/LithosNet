# cmds/ — 封包指令對照（ES2 cmds/ 的對應）

ES2 以文字指令分發（`cmds/std`、`cmds/usr`…）；本 server 是
封包驅動，對應的「指令表」是 `adm/protocols.lpc` 的封包表：
每個 client→server 指令對應某 daemon 上的處理函式
（ES2 `cmd_d` 的角色由 driver 通用協定引擎＋transport 分發擔任）。
所以本目錄只有這份對照說明、沒有程式檔，是刻意的。

| ES2 文字指令 | 這裡（map 連線） | 處理函式 |
|---|---|---|
| 移動 | 0x0085 移動請求 | `map_d->on_move` |
| 說話/聊天 | 0x008c 聊天 | `map_d->on_chat` |
| 攻擊 | 0x0089 攻擊 | `map_d->on_attack` |
| 商店清單 | 0x0090 商店查詢 | `map_d->on_shop_query` |
| 傳送清單 | 0x0092 傳送查詢 | `map_d->on_warp_query` |
| 買/賣 | 0x0096 / 0x0097 | `map_d->on_shop_buy/sell` |
| 跟 NPC 說話 | 0x0099 npc 對話 | `map_d->on_npc_talk` → `script_d` |
| 拾取 | 0x00a0 拾取 | `map_d->on_pickup` |
| 技能清單/施放 | 0x00a4 / 0x00a6 | `map_d->on_skill_list/cast` |
| 任務清單 | 0x00a9 任務查詢 | `map_d->on_quest_list` |
| 精煉 | 0x00b5 精煉 / 0x00b6 結果 | `map_d->on_refine` → `item_d` |
| 插卡 | 0x00b7 插入 / 0x00b9 卸下 | `map_d->on_card_insert/remove` → `item_d` |
| 組隊 | 0x00bb 組隊操作 / 0x00bd 名單 | `map_d->on_party` → `social_d` |
| 公會 | 0x00be 公會操作 / 0x00c0 名單 | `map_d->on_guild` → `social_d` |
| 倉庫 | 0x00c1 倉庫操作 / 0x00c2 清單 | `map_d->on_storage` → `social_d`/`account_d` |

Login/Char 連線同理：0x0064 登入、0x0065/0x0067/0x0068/0x0066
進角/創角/刪角/選角。新增「指令」＝ `adm/protocols.lpc`
加一列封包表 ＋ daemon 加一個處理函式。
