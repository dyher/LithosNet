# adm/daemons/ — 系統 daemon

一系統一檔 `*_d.lpc` 單例，用 `load_object("/adm/daemons/<name>_d")` 載入。

| 類別 | daemon |
|---|---|
| 連線/帳號 | `login_d`、`char_d`、`account_d`（持久化 journal+snapshot 在 `data/`）、`node_d`（多 process 分圖）、`packetver_d` |
| 世界 | `map_d`（進圖、AOI、移動/聊天/戰鬥、傳送、商店交易）、`instance_d`、`woe_d`（城戰）、`scheduler_d` |
| 資料匯入 | `resource_d`（協調與路徑設定）、`item_d`、`mob_d`、`skill_d`、`quest_d`、`npc_d`、`script_d`（npc 對話與事件執行） |
| 玩法 | `formula_d`（公式集中）、`job_d`（職業）、`pet_d`、`social_d`（組隊/公會/倉庫）、`trade_d`（交易/露天/郵件/拍賣）、`service_d`（銀行/商城等低頻系統） |

封包處理函式（`on_*`）在 `login_d`/`char_d`/`map_d` 上，
由 `adm/protocols.lpc` 封包表以名字對應。資料 daemon 經
`resource_d` 以同一套 normalize 載入 rAthena YAML 與
Hercules `.conf` 資源。
