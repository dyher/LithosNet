# adm/ — 管理層

- `daemons/`：系統 daemon（`*_d.lpc` 單例，一系統一檔），見該目錄 README。
- `obj/`：master 物件（MMORPG / telnet demo）與測試 harness。
- `boot.lpc`：開機流程——註冊協定、匯入資源、依節點角色起
  Login/Char/Map 監聽（多 process 分圖形狀見檔頭註解）。
- `protocols.lpc`：全部封包表與協定定義，driver 通用引擎讀表執行；
  改封包格式改這裡，不要改 driver。
- `battle_config.lpc`：戰鬥/經濟倍率預設值；運維差分放 `conf/import/`。
- `simul_efun.lpc`：全域 simul_efun。
- `import_check.lpc` / `hercules_import_check.lpc`：全量匯入檢查入口，
  由 `tools/rathena_import.py` / `tools/hercules_import.py` 驅動，
  平常開機不載入。

新增系統：`daemons/` 加一個 daemon，必要時在 `boot.lpc` 註冊、
在 `protocols.lpc` 加封包表列。
