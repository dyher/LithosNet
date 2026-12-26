# NeolithSharp benchmarks

Run 2026-12-23 on x86_64 / Linux (4 cpus visible), .NET managed build, single run, JIT warmed inside the bench where noted.
Reproduce: `python3 tools/bench/run_bench.py --write` (bench source: `mudlib/bench/bench.lpc`).
These are order-of-magnitude figures for this driver only; no rAthena binary was measured on this machine.
`prev ns/op` / `delta` compare against the previous recorded run in this file (single-run, machine load variance included; small deltas are noise).

| benchmark | iterations | total ms | ns/op | ops/sec | prev ns/op | delta | note |
|---|---:|---:|---:|---:|---:|---:|---|
| proto_roundtrip_login56 | 20,000 | 251.1 | 12,557 | 79,639 | 12,180 | +3.1% | encode+feed+decode, 56B fixed packet |
| aoi_query_100 | 2,000 | 21.4 | 10,708 | 93,387 | 10,534 | +1.7% | radius 14, sorted by distance |
| aoi_query_1000 | 2,000 | 51.9 | 25,945 | 38,543 | 15,309 | +69.5% | radius 14, sorted by distance |
| aoi_broadcast_1000dense | 200 | 524.0 | 2,619,769 | 382 | 2,775,917 | -5.6% | aoi + encode per viewer (dense cluster, ~all 1000 in range) |
| aoi_broadcast_1000_encode_once | 200 | 268.3 | 1,341,437 | 745 | 1,240,476 | +8.1% | aoi + one shared encode for ~1000 viewers (identical crypto state) |
| proto_roundtrip_sealed56 | 20,000 | 353.7 | 17,686 | 56,541 | 10,803 | +63.7% | whole-packet xor (trial framing) encode+feed+decode, 56B |
| password_hash_pbkdf2_100k | 20 | 898.6 | 44,929,876 | 22 | 40,444,115 | +11.1% | PBKDF2-HMAC-SHA256 100k iterations, per login/hash |
| astar_100x100_wall | 200 | 631.7 | 3,158,558 | 317 | 3,212,711 | -1.7% | 8-dir, wall with gap at y>=90 |
| combat_batch_1000 | 200,000 | 640.5 | 3,202 | 312,272 | 2,801 | +14.3% | attacks settled (200 calls x 1000) |
| lpc_local_call | 200,000 | 403.0 | 2,015 | 496,296 | 2,015 | -0.0% | same-object function call |
| lpc_call_other | 100,000 | 309.6 | 3,096 | 323,010 | 2,123 | +45.8% | call_other to self |
| lpc_efun_call | 200,000 | 259.2 | 1,296 | 771,496 | 1,315 | -1.4% | sizeof() efun |
| npc_script_run | 2,000 | 641.0 | 320,496 | 3,120 | 249,837 | +28.3% | 100-iter loop + mes + getitem per run |
| mob_tick_1000_lpc | 20 | 138.9 | 6,943,506 | 144 | 5,942,552 | +16.8% | one tick = 1000 mobs patrol step in LPC |
| mob_tick_1000_native | 20 | 35.8 | 1,789,085 | 559 | 1,562,330 | +14.5% | one tick = 1000 wander behaviors advanced natively (events only) |
| store_put_journal | 5,000 | 78.9 | 15,789 | 63,334 | 10,319 | +53.0% | journal append per put, fsync=batch (no whole-file rewrite) |
| astar_200_worker_jobs | 200 | 765.8 | 3,829,136 | 261 | 2,453,059 | +56.1% | same A* as astar_100x100_wall, submitted to worker pool |
