# adm/obj/ — master 物件

- `master.lpc`：MMORPG master（繼承 demo master，epilog 開機起三伺服器），
  `config.mmorpg` 選用。
- `master_demo.lpc`：經典 telnet demo master，`config.neolith` 選用。
- `test_harness.lpc`：自帶測試 harness（`--test tests` 驅動）。

哪個 master 載入由 driver config 決定，內容共用同一棵 mudlib。
