# std/ — 基礎類別

`char.lpc`（玩家基礎，繼承 feature 模組）、`mob.lpc`、`item.lpc`、
`room.lpc`，加 `test_assert.lpc`（自帶測試的斷言基礎）。

`clone/` 藍圖繼承這裡；共用實體行為放這裡或 `feature/`，
每實例狀態放 `clone/`。
