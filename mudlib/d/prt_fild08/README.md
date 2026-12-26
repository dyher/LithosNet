# d/prt_fild08 — field south of Prontera (ES2 d/ style)

- `prt_fild08.txt` — demo field map, text grid loaded via
  `mmorpg_map_load` (100x100, `#` blocked: border, tree clusters, a
  pond). Reached through the `prt_south` warp in
  `data/npc_sample.txt` (prontera 50,8 -> prt_fild08 50,90); the
  `fild08_north` warp leads back. Walking onto a warp cell (or the
  warp-use packet) triggers the transfer in `adm/daemons/map_d.lpc`.
- Monster spawns for this area are data: see the prt_fild08 monster
  line in `data/npc_sample.txt` (Porings from mob_db).
