# d/prt_fild00 — 普隆德拉西原野（ES2 d/ 風格）

- `prt_fild00.txt` — 100x100 文字格子（`#` 阻擋），由
  `tools/gen_field_maps.py` 固定 seed 生成（骨架地形，
  非 rAthena GAT 複製），`mmorpg_map_load` 載入。
- 西門外原野：小雞、蒼蠅、綠棉蟲、瘋兔出沒。東側傳送點回普隆德拉西門，入口守衛可送回城。
- warp/spawn/守衛 NPC 為資料：見 `data/npc_sample.txt`
  對應段落；地圖註冊在 `adm/daemons/map_d.lpc`
  （map_files/map_spawn），node 分圖以
  `NEOLITH_NODE_MAPS` 子集載入相容。
