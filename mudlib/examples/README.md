# examples — 新手範例庫（不自動載入）

形狀借鑒 Fusion/Weiss 的 Custom Scripts 分類法（依用途分、
檔名寫明條件），內容自寫、繁中註解。這裡的檔案**不會**被
server 自動載入：複製到你的 npc 資料夾、改名改數值後，
用 npc script 載入路徑掛上即可（見 docs/COMPAT-rAthena.md）。

- `player/` 玩家服務：治療師（免費/收費兩形）
- `map/` 地圖服務：傳送員
- `item/` 物品服務：精煉師

寫第一個 NPC 的順序建議：先複製 player/healer-free.txt
改對話，再看 map/warper.txt 的選單與傳送，最後
item/refiner.txt 的裝備檢查與精煉呼叫。
