# d/ — 區域與地圖

一圖一目錄（ES2 d/ 風格），內含格子檔（`<map>.txt`，`#` 阻擋）
與繁中 README。`start.lpc` 是 telnet demo 起始房間。

普隆德拉周邊（第 3 段擴充）：

| 地圖 | 位置 | 連通 |
|---|---|---|
| `prontera` | 普隆德拉城 | 南 prt_fild08、北 prt_fild01、西 prt_fild00、東 prt_fild06 |
| `prt_fild08` | 南原野 | 北回 prontera |
| `prt_fild00` | 西原野 | 東回 prontera |
| `prt_fild01` | 北原野 | 南回 prontera、北 prt_maze01、東北 prt_fild05 |
| `prt_fild05` | 東北原野 | 南 prt_fild01、東南 prt_fild06 |
| `prt_fild06` | 東原野 | 西回 prontera、北 prt_fild05 |
| `prt_maze01` | 迷宮森林入口 | 南回 prt_fild01 |
| `izlude` | 依斯魯得 | 西 prt_fild08、東 prt_fild07 |
| `prt_fild07` | 依斯魯得東原野 | 西回 izlude |
| `geffen` | 吉芬 | 東 prt_fild00、西 gef_fild00 |
| `gef_fild00` | 吉芬西原野 | 東回 geffen |

新圖格子由 `tools/gen_field_maps.py` 固定 seed 生成（骨架地形，
非 rAthena GAT 複製）。註冊新地圖：在 `adm/daemons/map_d.lpc`
的 map_files/map_spawn 加一列，warp/spawn/守衛寫進
`data/npc_sample.txt`；node 分圖以 `NEOLITH_NODE_MAPS` 子集
載入，未載入地圖的 warp 走跨 process 路由。
