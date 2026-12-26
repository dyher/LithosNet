# d/prt_fild01 — 普隆德拉北原野（ES2 d/ 風格）

- `prt_fild01.txt` — 100x100 文字格子（`#` 阻擋），由
  `tools/gen_field_maps.py` 固定 seed 生成（骨架地形，
  非 rAthena GAT 複製），`mmorpg_map_load` 載入。
- 北門外原野：波利、小波利、搖滾蝗蟲、大嘴鳥、曼陀羅魔花。南回普隆德拉北門、北往迷宮森林入口（prt_maze01）、東北往 prt_fild05。
- warp/spawn/守衛 NPC 為資料：見 `data/npc_sample.txt`
  對應段落；地圖註冊在 `adm/daemons/map_d.lpc`
  （map_files/map_spawn），node 分圖以
  `NEOLITH_NODE_MAPS` 子集載入相容。
