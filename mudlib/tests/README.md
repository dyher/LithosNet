# tests/ — 自帶測試

repo 根目錄執行：`neolith-sharp --test tests`（用 `config.neolith`）。
每個 `*.lpc` 是一個測試檔（繼承 `/std/test_assert.lpc`）；
`lib/` 是 harness 輔助 fixture（harness 本體在 `/adm/obj/test_harness`），
`import_fixtures/` 是 YAML 匯入樣本。沒有 `do_tests` 的檔案
視為 helper 跳過並在摘要明列，不計入分母。

新增測試：複製一個既有測試檔改名，寫 `do_tests()` 用斷言巨集。
