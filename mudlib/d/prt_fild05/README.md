# d/prt_fild05 — 普隆德拉東北原野（ES2 d/ 風格）

- `prt_fild05.txt` — 100x100 文字格子（`#` 阻擋），由
  `tools/gen_field_maps.py` 固定 seed 生成（骨架地形，
  非 rAthena GAT 複製），`mmorpg_map_load` 載入。
- 岩壁較多的原野：獸人戰士、搖滾蝗蟲、虎蠅、螞蟻（安德烈蟲）。南回 prt_fild01、東南往 prt_fild06。
- warp/spawn/守衛 NPC 為資料：見 `data/npc_sample.txt`
  對應段落；地圖註冊在 `adm/daemons/map_d.lpc`
  （map_files/map_spawn），node 分圖以
  `NEOLITH_NODE_MAPS` 子集載入相容。
