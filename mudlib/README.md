# mudlib 總覽 — ES2 扁平佈局

一棵 mudlib、兩個 config，共用同一份內容，只差啟動方式：

| config | 用途 | 入口 |
|---|---|---|
| `config.mmorpg` | MMORPG server（Login/Char/Map 三伺服器、二進位協定＋www 頁遊） | `adm/obj/master.lpc` → `adm/boot.lpc` |
| `config.neolith` | 經典 telnet demo＋自帶測試 | `adm/obj/master_demo.lpc` |

第一次開服看 repo 根目錄 `docs/第一次開服.md`；桌面/Android 指定
mudlib 與 config 的方式看 `docs/GUI與Android開服.md`。

## 結構圖

```
mudlib/
  config.mmorpg       MMORPG config（login 16900 / char 16121 / map 15121）
  config.neolith      telnet demo / 測試 config
  adm/                管理層：daemon、master、協定表、開機
    daemons/          *_d.lpc 系統 daemon（一系統一檔）
    obj/              master（MMORPG）/ master_demo（telnet）/ test_harness
    boot.lpc          開機：註冊協定、匯入資源、起三伺服器
    protocols.lpc     封包表與協定定義（demo 協定＋ro 協定形狀）
    battle_config.lpc 戰鬥/經濟倍率預設值（差分見 conf/）
    simul_efun.lpc    全域 simul_efun
    import_check.lpc / hercules_import_check.lpc  全量匯入檢查（tools 驅動）
  cmds/               封包指令對照表（ES2 cmds/ 的對應說明，無程式檔）
  clone/              可 clone 藍圖：player / mob / item / user
  conf/               運維差分與覆寫分層（改數值不動主檔）
  d/                  區域/地圖（一圖一目錄，格子檔＋README）
  data/               範例資料庫（rAthena/Hercules 形狀）＋執行期存檔
  examples/           新手 NPC 範例庫（不自動載入，複製改名即用）
  feature/            可繼承行為模組（combat / inventory / skill / quest）
  include/            標頭檔（globals.h 自動載入、mmorpg.h、tests.h）
  log/                driver log 輸出（不進版控）
  std/                基礎類別（char / mob / item / room / test_assert）
  tests/              自帶測試（--test tests；lib/ 輔助、import_fixtures/ 匯入樣本）
  bench/              效能基準 LPC（tools/bench 驅動）
  www/                HTML5 頁遊客戶端（driver 內嵌 HTTP 提供）
```

## 想改什麼，去哪

| 想改 | 位置 |
|---|---|
| 玩法規則（戰鬥、技能、任務、交易…） | `adm/daemons/` 對應 daemon、`feature/` |
| 封包格式 / 協定 | `adm/protocols.lpc`（driver 只做通用引擎） |
| 倍率、稅率等旋鈕 | `conf/import/` 差分（見 `conf/README.md`） |
| 物品/怪物/技能/任務資料 | `data/` 範例，或掛真 rAthena/Hercules 樹匯入 |
| 地圖與出生點 | `d/<map>/`＋`adm/daemons/map_d.lpc` 註冊 |
| NPC 對話/商店/傳送 | `data/npc_sample.txt` 形狀，或 `examples/` 複製改 |
| 頁遊介面 | `www/index.html` |

原則：driver 保持通用、不寫死單一遊戲；遊戲差異用 LPC 設定與
回呼表達。內容與註解繁體中文，識別字英文，rAthena 原文欄位
保留相容、顯示層繁中。

## 啟動與測試

```bash
# MMORPG server（repo 根目錄，已編好 driver dll）
dotnet neolith-sharp.dll -f mudlib/config.mmorpg
# 示範帳號 hero/secret、mage/secret；瀏覽器開 http://127.0.0.1:18080/ 玩 www 版

# 自帶測試
dotnet neolith-sharp.dll --test tests

# 端到端（登入→選角→進圖→戰鬥/商店/任務…，含重啟持久化）
python3 tools/mmorpg_e2e.py
python3 tools/www_e2e.py
```

資源復用：`adm/daemons/resource_d.lpc` 透過 driver 通用解析器
載入 item/mob/skill/quest 資料庫與 npc script，欄位對映是
`item_d`/`mob_d`/`skill_d`/`quest_d`/`npc_d` 的 LPC 設定。
預設讀 `data/` 的小範例；掛真 rAthena 樹用
`tools/rathena_import.py` 驗證全量匯入（不複製內容進 repo）。
