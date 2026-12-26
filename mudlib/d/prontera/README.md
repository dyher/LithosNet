# d/prontera — Prontera area (ES2 d/ style)

- `prontera.txt` — demo map, text grid loaded via `mmorpg_map_load`
  (100x100, `#` blocked). A real rAthena map would come from a GAT file
  through `mmorpg_map_load` format `"grid"` with LPC-given layout
  (header_bytes/width_offset/height_offset/dim_type/cell_bytes/
  type_offset/blocked_values/flip_y); no driver change needed.
- NPCs, warps, shops and monster spawns for this area are data, not
  code: see `data/npc_sample.txt` (rAthena npc script format), loaded
  by `adm/daemons/npc_d.lpc`. The resident Poring spawn line and its
  mob_db row (Hp 55) drive the demo monster.
