# feature/ — 可繼承行為模組

`std/` 基礎類別繼承的共用行為：`combat.lpc`（戰鬥）、
`inventory.lpc`（背包/裝備）、`skill.lpc`（技能）、`quest.lpc`（任務）。

新增行為：這裡加一個 feature，在對應的 `std/` 基礎類別繼承它；
只給單一實體用的邏輯不要放這裡，放 `clone/` 或 daemon。
