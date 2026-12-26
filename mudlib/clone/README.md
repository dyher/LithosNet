# clone/ — 可 clone 藍圖

`player.lpc`、`mob.lpc`、`item.lpc` 是 MMORPG 實體藍圖（繼承
`std/` 基礎類別），`user.lpc` 是 telnet demo 使用者。
以 `clone_object("/clone/player")` 建立實例。

分工：每實例的狀態放這裡；共用行為放 `std/` 與 `feature/`。
