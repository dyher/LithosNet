# data/ — 遊戲資料與存檔

兩類東西分清楚：

1. **範例資料庫（進版控）**：`*_sample.yml/txt`（rAthena 形狀）、
   `*_conf_sample.conf`（Hercules 形狀）、`npc_sample.txt`、
   `script_samples/`。預設載入 YAML 範例；掛真 rAthena/Hercules
   樹全量匯入見 `tools/rathena_import.py` / `tools/hercules_import.py`，
   覆寫分層（pre/主檔/addon）見 `conf/README.md`。
2. **執行期存檔（不進版控）**：`accounts.o/.journal/.snapshot`、
   `script_d.o`、`social.o`、`trade.o` 等，開機自動產生；
   Android 更新 mudlib 時保留。刪掉等於重置世界（示範帳號會重生）。

改資料不要改範例主檔來長期用：自訂層放 addon 差分（conf/ 說明）。
