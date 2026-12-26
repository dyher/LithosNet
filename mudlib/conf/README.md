# conf/ — 運維設定與覆寫分層

形狀借鑒 auriga 的覆寫分層（`db/pre` + 主檔 + `db/addon`、
`conf/import` 運維差分），只學形狀、內容自寫。原則：**改資料
不用動上游檔案**——預設值與主檔保持原樣，你的修改放差分層，
升級換主檔不衝突。

## 1. 戰鬥/經濟倍率：conf/import 差分

- 預設值：`adm/battle_config.lpc` 的 `config()`（經驗/掉落
  倍率、稅率、城戰…，100 = 1 倍）。
- 差分檔：`conf/import/battle_conf.txt`（**預設不存在**，
  不存在就完全用預設、不報錯）。
- 啟用：複製範例改名，再改數值、重啟：

  ```bash
  cp mudlib/conf/import/battle_conf_sample.txt \
     mudlib/conf/import/battle_conf.txt
  # 編輯 battle_conf.txt：base_exp_rate: 200  就是經驗 2 倍
  ```

- 形狀：`key: value` 一行一項，`//` 註解，只寫要改的旋鈕。
  未知 key / 非整數值會被忽略並在 log 印一行（防筆誤）。
- 優先序：`@battle` 執行期覆寫 > conf/import 差分 > 預設。
- 全部旋鈕與現值一覽：`python3 tools/dump_defaults.py`。

## 2. 資源 db：pre / 主檔 / addon 三層

每個資源 kind（`item_db`、`mob_db`、`skill_db`、`quest_db`、
`npc` 及各 `_conf`/`_txt` 變體）可設定三層路徑清單，
`resource_d->load_all()` 依 **pre → 主檔 → addon** 載入：
同 id 後層覆寫前層，addon 也可新增 id。

- **pre**：墊底層。主檔有同 id 時以主檔為準（auriga
  `db/pre/*_pre.txt` 形狀）。
- **主檔**：`resource_d` 的 `paths[kind]`，預設指向
  `data/*_sample.*`，或你掛載的 rAthena/Hercules/auriga 樹。
- **addon**：你的自訂層。改價、改掉落、加自訂物品都放這裡。

設定形狀（LPC，寫在你的啟動/管理程式裡呼叫）：

```c
object rd = load_object("/adm/daemons/resource_d");
rd->set_overlay("item_db", "pre",   "/data/item_db_pre_sample.yml");
rd->set_overlay("item_db", "addon", ({ "/data/item_db_addon_sample.yml" }));
rd->load_all();   // 之後 501 價格以 addon 為準、990001 新增
```

範例檔（預設不啟用）：`data/item_db_pre_sample.yml`、
`data/item_db_addon_sample.yml`。`query_overlay(kind)` 可查
三層現況，`clear_overlays()` 清除 pre/addon 回預設行為。

## 3. 其他旋鈕在哪

| 想改什麼 | 去哪 |
|---|---|
| 監聽 port（login 16900 / char 16121 / map 15121） | 環境變數 `NEOLITH_LOGIN_PORT` 等，見 `docs/第一次開服.md` |
| 封包/協定 | `adm/protocols.lpc` |
| 地圖/出生點 | `d/` 與 `adm/daemons/map_d.lpc` |
| NPC 範例 | `examples/`（複製改名即用） |
| 全部預設值一覽 | `python3 tools/dump_defaults.py` |
