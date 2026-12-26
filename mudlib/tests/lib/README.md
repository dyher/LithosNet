# tests/lib/ — 測試輔助 fixture

`base.lpc` / `child.lpc` / `dump.lpc` 是 inherit 與物件傾印測試的
輔助類別，沒有 `do_tests`，harness 會跳過（helper），不要在這裡
加測試案例，案例放 `tests/` 根目錄。
