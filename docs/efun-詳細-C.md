# LithosNet efun 詳細（批次 C）

> 繁體中文。本批共 **121 支**：MMORPG 引擎 38、協定封包 12、傳輸/www 16、Socket 14、儲存 12、資源表 6、腳本橋 14、Worker 5、效能分析 3、健康探針 1。
> 簽名逐支對 `src/NeolithSharp/Efuns/` 對應原始碼校準（`MmorpgEfuns.cs`、`ProtocolEfuns.cs`、`TransportEfuns.cs`、`SocketEfuns.cs`、`StoreEfuns.cs`、`ResourceEfuns.cs`、`ScriptEfuns.cs`、`WorkerEfuns.cs`、`ProfilerEfuns.cs`、`HealthEfuns.cs`），行為以實作為準。
> 全量索引見 [efun索引.md](efun索引.md)（共 636 支）；高頻批見 [efun-高頻詳細.md](efun-高頻詳細.md)。
> 通則：座標是整數格；實體 id 是 LPC 自選的 int（driver 不擁有實體身分，LPC 物件自己維護 id→object 對照）。`buffer|string` 表示兩者皆可、內部取其位元組。選項 mapping 的未知鍵一律 throw（打錯字立刻爆，不靜默用預設值）；選項傳 `0`/省略等同不給。未註明回傳 0 的失敗多半 throw `LpcRuntimeException`，可用 `catch()` 包。

## MMORPG 引擎（38）

### mmorpg_reset
- 簽名：`int mmorpg_reset()`
- 參數：無。
- 回傳：`1`。
- 範例：`mmorpg_reset(); // 測試/重開世界前清空`
- 注意：清空全部地圖與 tick 註冊，並連帶清傳輸（listener/連線）、協定（proto/session）、Worker、儲存的開啟狀態。正式服慎用，等同把引擎層全部歸零。

### mmorpg_map_create
- 簽名：`int mmorpg_map_create(string name, int width, int height [, int cell])`
- 參數：`name` 地圖名；`width`/`height` 格數（須 >0，否則 throw）；`cell` 空間索引格邊長，預設 16（須 >0）。
- 回傳：新建回 `1`；同名地圖已存在回 `0` 且不覆蓋。
- 範例：`if (!mmorpg_map_create("prontera", 200, 200)) write("地圖已存在\n");`
- 注意：要整張換掉用 `mmorpg_map_load`；要刪用 `mmorpg_map_destroy`。`cell` 影響 AOI 查詢粒度，大地圖實體密時可調小。

### mmorpg_map_destroy
- 簽名：`int mmorpg_map_destroy(string name)`
- 參數：`name` 地圖名。
- 回傳：刪掉回 `1`，本來不存在回 `0`。
- 範例：`mmorpg_map_destroy("instance_42");`
- 注意：地圖上的實體與行為一併消失，LPC 端物件不會收到通知，自己先清。

### mmorpg_map_set_blocked
- 簽名：`int mmorpg_map_set_blocked(string map, int x, int y, int blocked)`
- 參數：`map` 地圖名（不存在 throw）；`x`/`y` 格座標；`blocked` 非 0 設阻擋、0 清除。
- 回傳：成功 `1`；座標超出地圖回 `0`。
- 範例：`mmorpg_map_set_blocked("prontera", 100, 100, 1); // 噴水池`
- 注意：阻擋影響尋路、視線、行為移動；已站在該格的實體不會被踢走。

### mmorpg_map_blocked
- 簽名：`int mmorpg_map_blocked(string map, int x, int y)`
- 參數：同上（地圖不存在 throw）。
- 回傳：阻擋或超出地圖回 `1`，可走回 `0`。
- 範例：`if (!mmorpg_map_blocked("prontera", nx, ny)) move_to(nx, ny);`
- 注意：界外視為阻擋，移動判定可直接用，不必先查邊界。

### mmorpg_entity_add
- 簽名：`int mmorpg_entity_add(string map, int id, int x, int y [, int kind])`
- 參數：`id` LPC 自選實體 id；`kind` 類別碼（預設 0，供範圍查詢/行為 AI 篩選，語意由 LPC 定）。
- 回傳：成功 `1`；座標界外回 `0`。
- 範例：`mmorpg_entity_add("prontera", mob_id, 50, 60, 2); // kind 2 = 怪物`
- 注意：同 id 已存在等同搬移+換 kind（舊格索引自動移除）；不檢查目標格是否阻擋。

### mmorpg_entity_remove
- 簽名：`int mmorpg_entity_remove(string map, int id)`
- 參數：地圖名與實體 id。
- 回傳：移除回 `1`，不存在回 `0`。
- 範例：`mmorpg_entity_remove("prontera", mob_id);`
- 注意：該實體的原生行為（behavior）一併移除。

### mmorpg_entity_move
- 簽名：`int mmorpg_entity_move(string map, int id, int x, int y)`
- 參數：目標格座標。
- 回傳：成功 `1`；實體不存在或目標界外回 `0`。
- 範例：`if (!mmorpg_entity_move(map, id, x + dx, y + dy)) return 0;`
- 注意：不做阻擋/距離檢查，合法性（速度、阻擋、傳送）由 LPC 判定；kind 保持不變。

### mmorpg_entity_pos
- 簽名：`mixed mmorpg_entity_pos(string map, int id)`
- 參數：地圖名與實體 id。
- 回傳：`({ x, y, kind })`；實體不存在回 `0`。
- 範例：`mixed p = mmorpg_entity_pos(map, id); if (p) write(p[0] + "," + p[1] + "\n");`
- 注意：回的是快照陣列，改它不影響 driver 內座標。

### mmorpg_entity_behavior
- 簽名：`int mmorpg_entity_behavior(string map, int id, mapping behavior)`；傳 `0` 或省略第三參數為清除。
- 參數：`behavior` 選項——`mode`：`"wander"`（預設）/`"path"`/`"expire"`/`"ai"`；`home_x`/`home_y`（預設目前座標）；`radius`（wander 不離家半徑，0=不限）；`step`（每步格數，預設 1）；`seed`（wander 亂數種子，0=由 id 推導，同種子同起點跨平台同巡邏路線）；`ttl_ms`（到期移除，任何 mode 都生效，`expire` mode 必填 >0）；`target_x`/`target_y`/`diag`（path mode，註冊時原生算路）；`interval_ms`（兩次推進最小間隔，0=每 tick）；AI 專用：`target_id`、`target_kind`（預設 1）、`sight_range`（預設 10）、`attack_range`（預設 1，Chebyshev 格）、`leash_radius`（預設 24）、`assist_radius`（預設 8）、`group`、`aggressive`、`assist`、`can_move`（預設 1）、`can_attack`（預設 1）、`no_random_walk`、`return_home`（預設 1）、`wander_interval_ms`（預設 2000）。
- 回傳：註冊/清除成功 `1`；實體不在地圖、path 不可達、或清除時本無行為回 `0`。未知 mode/鍵、負數範圍、`step<=0` throw。
- 範例：`mmorpg_entity_behavior(map, mob, ([ "mode": "ai", "aggressive": 1, "target_kind": 1, "sight_range": 8, "leash_radius": 20 ]));`
- 注意：行為只負責移動與回報事件（見 `mmorpg_entity_tick`），傷害/仇恨/獎勵留 LPC。重複註冊直接覆蓋舊行為。

### mmorpg_entity_behavior_target
- 簽名：`int mmorpg_entity_behavior_target(string map, int id [, int target_id])`
- 參數：`target_id` 強制目標（省略=0 清除），例如被打時把攻擊者設為目標。
- 回傳：成功 `1`；該實體無行為回 `0`。
- 範例：`mmorpg_entity_behavior_target(map, mob, attacker_id);`
- 注意：同時清 returning 狀態並讓行為下個 tick 立刻推進（不等 interval）。

### mmorpg_entity_behavior_info
- 簽名：`mixed mmorpg_entity_behavior_info(string map, int id)`
- 參數：地圖名與實體 id。
- 回傳：`([ "mode":, "target_id":, "returning": 0/1, "home_x":, "home_y":, "aggressive": 0/1, "assist": 0/1 ])`；無行為回 `0`。
- 範例：`mapping bi = mmorpg_entity_behavior_info(map, mob); if (bi && bi["target_id"]) ...`
- 注意：只給常用欄位快照，不是完整設定回讀。

### mmorpg_entity_behaviors
- 簽名：`mapping mmorpg_entity_behaviors(string map)`
- 參數：地圖名。
- 回傳：`([ 實體id: mode字串, ... ])`，依 id 排序；無行為回空 mapping。
- 範例：`write("行為數：" + sizeof(mmorpg_entity_behaviors(map)) + "\n");`
- 注意：GM 面板/除錯用；逐隻細節用 `mmorpg_entity_behavior_info`。

### mmorpg_entity_tick
- 簽名：`mapping *mmorpg_entity_tick(string map [, mapping options])`
- 參數：`options`——`max_events`（0=全部；達上限即停，後面 id 等下個 tick）、`now_ms`（覆寫時鐘，測試/模擬用）。
- 回傳：事件陣列（依 id 序推進到期行為一步）。每筆 `([ "id":, "type":, "x":, "y":, "old_x":, "old_y": ])`，`type` 為 `move`/`expire`/`arrive`/`acquire`/`in_range`/`lost`/`returned`；AI 事件另有 `"target"`，`lost` 另有 `"reason"`（`"gone"`/`"leash"`），協助攻擊的 `acquire` 另有 `"assist"`。
- 範例：`foreach (mapping ev in mmorpg_entity_tick(map)) if (ev["type"] == "move") broadcast_move(ev);`
- 注意：`expire` 的實體已被移除；`arrive` 的 path 行為自動註銷。通常由 tick 回呼每 100~500ms 呼叫一次，一次原生推進全圖，勿逐隻 heart_beat。

### mmorpg_entities_in_range
- 簽名：`int *mmorpg_entities_in_range(string map, int x, int y, int radius [, int kind])`
- 參數：中心格、半徑（歐氏距離，含邊界）；給 `kind` 只回該類別。
- 回傳：實體 id 陣列，依距離平方近到遠、同距依 id 排序。
- 範例：`int *near = mmorpg_entities_in_range(map, x, y, 12, 1); // 附近玩家`
- 注意：中心點不必有實體；半徑負數等同無結果。AOI 廣播優先用 `mmorpg_aoi`。

### mmorpg_aoi
- 簽名：`int *mmorpg_aoi(string map, int id, int radius)`
- 參數：以該實體目前座標為中心、半徑同上。
- 回傳：範圍內其他實體 id（不含自己，排序同上）；實體不存在回空陣列 `({})`。
- 範例：`foreach (int oid in mmorpg_aoi(map, me, 15)) send_to(oid, packet);`
- 注意：不篩 kind；要篩類別改用 `mmorpg_entities_in_range` 帶座標。

### mmorpg_aoi_diff
- 簽名：`mapping mmorpg_aoi_diff(int *old_ids, int *new_ids)`
- 參數：前後兩次 AOI id 陣列（非陣列視為空集合）。
- 回傳：`([ "enter": ({...}), "leave": ({...}), "stay": ({...}) ])`，各依 id 排序。
- 範例：`mapping d = mmorpg_aoi_diff(old_aoi, new_aoi); foreach (int id in d["enter"]) send_spawn(id);`
- 注意：純集合運算不查地圖；enter 發出生、leave 發消失、stay 只發移動，避免全量廣播。

### mmorpg_distance2
- 簽名：`int mmorpg_distance2(int x0, int y0, int x1, int y1)`
- 參數：兩點格座標。
- 回傳：距離平方 `(x0-x1)²+(y0-y1)²`。
- 範例：`if (mmorpg_distance2(x, y, tx, ty) <= 100) attack(); // 10 格內`
- 注意：比較距離用平方免開根號；需要實際距離再自己 `sqrt`。

### mmorpg_line_of_sight
- 簽名：`int mmorpg_line_of_sight(string map, int x0, int y0, int x1, int y1)`
- 參數：地圖與兩端格座標。
- 回傳：Bresenham 直線無阻擋格回 `1`，被擋回 `0`。
- 範例：`if (mmorpg_line_of_sight(map, x, y, tx, ty)) cast_spell();`
- 注意：起點格本身不算阻擋，終點格算；界外格不算阻擋（只查阻擋集合）。

### mmorpg_path
- 簽名：`mixed mmorpg_path(string map, int x0, int y0, int x1, int y1 [, int diag])`
- 參數：起訖格；`diag` 非 0 允許八方向（不切牆角），預設四方向。
- 回傳：`({ ({x,y}), ... })` 起點之後的每一步（含終點）；不可達、起訖界外或終點阻擋回 `0`；起訖同格回空陣列。
- 範例：`mixed path = mmorpg_path(map, x, y, tx, ty, 1); if (path) follow(path);`
- 注意：A* 原生計算；大範圍尋路怕卡主迴圈可改丟 Worker 的 `"path"` job（見 `mmorpg_job_submit`）。

### mmorpg_map_load
- 簽名：`mapping mmorpg_map_load(string name, buffer|string data [, mapping options])`
- 參數：`options`——`format`：`"text"`/`"binary"`/`"grid"`（省略自動偵測：`MMAP` 開頭為 binary，否則 text；grid 永不自動偵測）；`cell`（空間格邊長，預設沿用被換地圖的、否則 16）；`keep_entities`（非 0 保留界內舊實體，預設全清）；text 專用 `blocked_chars`（預設 `"#~"`）；binary/grid 專用 `blocked_values`（阻擋 byte 值陣列，binary 預設非 0 全阻擋、grid 預設 `({1})`）；grid 另收 `mmorpg_parse_grid` 的全部版面選項。
- 回傳：地圖資訊 mapping（同 `mmorpg_map_info`）。
- 範例：`mmorpg_map_load("prontera", read_file("/data/prontera.txt"));`
- 注意：text 一列一行、寬取最長列、短列補可走；binary 格式為 `"MMAP"+u16le寬+u16le高+寬*高 bytes`，長度須精確。載入失敗 throw 且舊地圖原樣保留。整張取代同名地圖（與 `mmorpg_map_create` 不同）。

### mmorpg_map_info
- 簽名：`mapping mmorpg_map_info(string map)`
- 參數：地圖名（不存在 throw）。
- 回傳：`([ "width":, "height":, "blocked": 阻擋格數, "entities": 實體數, "cell": ])`。
- 範例：`mapping mi = mmorpg_map_info(map); write(mi["width"] + "x" + mi["height"] + "\n");`
- 注意：只有計數，沒有阻擋格清單；要逐格查用 `mmorpg_map_blocked`。

### mmorpg_combat_batch
- 簽名：`mapping *mmorpg_combat_batch(mapping *attacks [, mapping formula])`
- 參數：每筆 attack——`attacker`/`target`（任意值原樣回傳，target 身分決定 hp 串接）、`atk`/`def`（預設 0）、`hp`（target 首次出現時讀，預設 0），多餘鍵忽略可夾自家 metadata。`formula`——`base`(0)、`atk_factor`(1.0)、`def_factor`(1.0)、`variance_pct`(0，傷害乘均勻隨機 `[1-pct/100, 1+pct/100]`)、`crit_chance`(0，百分比 0..100)、`crit_factor`(1.5)、`min_damage`(1)、`max_damage`(0=無上限)、`seed`(1)。
- 回傳：與輸入同序的結果陣列，每筆 `([ "attacker":, "target":, "damage":, "crit": 0/1, "target_hp_after":, "dead": 0/1 ])`；公式 `raw=(base+atk*atk_factor-def*def_factor)*variance*crit`，四捨五入（.5 遠離零）後 clamp。
- 範例：`mapping *r = mmorpg_combat_batch(({ ([ "attacker": 1, "target": 2, "atk": 50, "def": 10, "hp": 200 ]) }), ([ "variance_pct": 10, "crit_chance": 5 ]));`
- 注意：同 seed 同輸入跨平台同結果（本地 xorshift64*）；每筆固定抽兩次亂數，開關參數不洗牌後續結果。已死 target 繼續結算、hp 停在 0。參數越界 throw。

### mmorpg_tick_register
- 簽名：`int mmorpg_tick_register(string name, int interval_ms, object handler, string|function func [, int delay_ms])` 或 `int mmorpg_tick_register(string name, int interval_ms, function func [, int delay_ms])`
- 參數：`name` 唯一名（空字串 throw）；`interval_ms` 週期（須 >0）；`delay_ms` 首次延遲（預設等於 interval，0=下個 poll 立刻跑）。
- 回傳：`1`。同名重註冊直接取代、計數歸零。
- 範例：`mmorpg_tick_register("mob_ai", 500, this_object(), "ai_tick");`
- 注意：回呼形狀 `func(name, count)`，count 從 1 起（function pointer 的綁定參數在前）。由事件迴圈驅動、精度約一個迴圈迭代（閒置約 10~20ms 抖動），interval 小於約 50ms 無意義。錯過的週期跳過不補跑、不爆發追趕。handler 被 destruct 或函式消失時 poll 時靜默移除。

### mmorpg_tick_unregister
- 簽名：`int mmorpg_tick_unregister(string name)`
- 參數：tick 名。
- 回傳：移除回 `1`，不存在回 `0`。
- 範例：`mmorpg_tick_unregister("mob_ai");`
- 注意：回呼內可註銷自己。

### mmorpg_ticks
- 簽名：`mapping *mmorpg_ticks()`
- 參數：無。
- 回傳：依 name 排序的陣列，每筆 `([ "name":, "interval_ms":, "count": 已跑次數, "next_in_ms": 距下次毫秒, "object": handler, "function": 函式名或 function pointer ])`。
- 範例：`foreach (mapping t in mmorpg_ticks()) write(t["name"] + " x" + t["count"] + "\n");`
- 注意：GM 面板/除錯用。

### mmorpg_tick_poll
- 簽名：`int mmorpg_tick_poll()`
- 參數：無。
- 回傳：本次實際觸發的 tick 數。
- 範例：`int fired = mmorpg_tick_poll(); // 測試/自訂迴圈手動推進`
- 注意：事件迴圈每迭代已自動 poll，正常 lib 不必呼叫；重入呼叫回 `0`。到期 tick 依到期時間序各跑至多一次。

### mmorpg_pack
- 簽名：`buffer mmorpg_pack(string format, mixed value...)`
- 參數：`format` 可帶 endian 前綴 `<`（預設小端）或 `>`（大端），其後代碼：`b B h H i I q Q`（1/1/2/2/4/4/8/8 bytes，小寫有號、大寫無號）、`z`（NUL 結尾字串，值給 buffer|string）、`x`（補一個 0 byte，不吃參數）。
- 回傳：打包後的 buffer。
- 範例：`buffer b = mmorpg_pack("<HIz", 0x1234, 100000, "hero");`
- 注意：參數不足或代碼錯誤 throw；多給的參數忽略。一般協定請用 `mmorpg_proto_define`，這支是手刻小封包用。

### mmorpg_unpack
- 簽名：`mixed *mmorpg_unpack(string format, buffer|string data [, int offset])`
- 參數：`format` 同 `mmorpg_pack`（`x` 為跳過 1 byte）；`offset` 起始位置，預設 0。
- 回傳：依序解出的值陣列（整數為 int，`z` 為 string）。
- 範例：`mixed *v = mmorpg_unpack("<HI", data); int cmd = v[0];`
- 注意：資料太短或 `z` 無 NUL 結尾 throw；無號值以 LPC int（int64）回傳。

### mmorpg_xor
- 簽名：`buffer mmorpg_xor(buffer|string data, buffer|string key [, int offset])`
- 參數：`key` 循環 XOR 鑰匙（空鑰匙 throw）；`offset` 鑰匙相位起點，預設 0。
- 回傳：XOR 後的 buffer（同長度）。
- 範例：`buffer enc = mmorpg_xor(plain, "secret"); buffer dec = mmorpg_xor(enc, "secret");`
- 注意：加解密同一支；串流分段時用 offset 接續相位。只是混淆不是加密。

### mmorpg_crc32
- 簽名：`int mmorpg_crc32(buffer|string data)`
- 參數：要算的資料。
- 回傳：CRC-32（IEEE）無號值（0..4294967295）。
- 範例：`int crc = mmorpg_crc32(read_file("/data/table.bin"));`
- 注意：等同 `mmorpg_checksum(data, "crc32")`。

### mmorpg_checksum
- 簽名：`int mmorpg_checksum(buffer|string data [, string algo])`
- 參數：`algo`：`"crc32"`（預設）/`"adler32"`/`"fnv1a32"`，大小寫不拘；未知 throw。
- 回傳：32-bit 校驗值。
- 範例：`int h = mmorpg_checksum(payload, "fnv1a32");`
- 注意：校驗/雜湊分桶用，不可當密碼雜湊（用 `mmorpg_password_hash`）。

### mmorpg_frame
- 簽名：`buffer mmorpg_frame(int cmd, buffer|string payload)`
- 參數：`cmd` 指令碼；`payload` 內文。
- 回傳：`u16le cmd + u16le 總長（含 4 byte 檔頭）+ payload` 的 buffer。
- 範例：`buffer wire = mmorpg_frame(0x0064, mmorpg_pack("<I", account_id));`
- 注意：總長超過 65535 throw。便利 framing；正式協定用 `mmorpg_proto_define`（改版時協定形狀變更要註明、client 同步）。

### mmorpg_unframe
- 簽名：`mixed mmorpg_unframe(buffer|string data)`
- 參數：串流緩衝開頭資料。
- 回傳：`({ cmd, payload_buffer, rest_buffer })`；資料不足一包（少於 4 byte 或少於宣告總長）回 `0`。
- 範例：`mixed f = mmorpg_unframe(buf); if (f) { handle(f[0], f[1]); buf = f[2]; }`
- 注意：宣告總長 <4 throw（串流已錯位）；`rest` 是下一包的開頭，自己接回緩衝。

### mmorpg_password_hash
- 簽名：`string mmorpg_password_hash(buffer|string password [, mapping options])`
- 參數：`options`——`algo`：`"sha256"`（預設）/`"sha512"`/`"sha1"`（舊相容，不建議新建）；`iterations`（預設 100000，1..10000000）；`salt_bytes`（預設 16，8..64）；`key_bytes`（預設 32，16..64）；`salt`（固定鹽，測試/遷移用，正式勿給）。
- 回傳：自描述字串 `"$pbkdf2-sha256$i=100000$<base64鹽>$<base64雜湊>"`，每次新隨機鹽。
- 範例：`string stored = mmorpg_password_hash(input_password);`
- 注意：PBKDF2；參數寫在字串裡，日後可調高 iterations 不使舊雜湊失效。勿存明文或弱雜湊。

### mmorpg_password_verify
- 簽名：`int mmorpg_password_verify(buffer|string password, string stored)`
- 參數：輸入密碼與儲存字串。
- 回傳：吻合 `1`，否則 `0`（含 stored 不是本格式雜湊、例如舊明文時）。
- 範例：`if (!mmorpg_password_verify(input, stored)) write("密碼錯誤\n");`
- 注意：常數時間比對。舊明文遷移：先用 `mmorpg_password_info` 判斷是不是雜湊，不是才走舊比對並順手升級。

### mmorpg_password_info
- 簽名：`mixed mmorpg_password_info(string stored)`
- 參數：儲存字串。
- 回傳：`([ "algo":, "iterations": ])`；不是本格式雜湊回 `0`。
- 範例：`if (!mmorpg_password_info(stored)) upgrade_legacy_password();`
- 注意：可用 iterations 判斷是否該在下次登入時以更高參數重雜湊。

### mmorpg_env
- 簽名：`mixed mmorpg_env(string name [, mixed default])`
- 參數：環境變數名；`default` 未設定時的回傳值（省略回 `0`）。
- 回傳：環境變數字串，或 default。
- 範例：`string role = mmorpg_env("NODE_ROLE", "game"); int port = to_int(mmorpg_env("GAME_PORT", "6900"));`
- 注意：部署設定用（節點角色、port、peer 位址）；mudlib 是受信任程式碼，只讀 boot 程式點名的變數、不列舉。勿拿來放密碼再印進 log。

## 協定封包（12）

> 形狀：LPC 用 `mmorpg_proto_define` 宣告 header 版面、封包表、欄位 schema、加解密/壓縮/校驗管線；driver 原生跑熱路徑。session 是「串流緩衝＋雙向管線狀態＋LPC 自訂 state」。解出的封包 mapping 形狀：`([ "cmd":, "handler": 封包表宣告的 handler 名或 0, "payload": 解密後內文 buffer, "raw": 原始 wire buffer, "fields": 欄位 mapping 或 0 ])`；經傳輸層分發時再加 `"conn"`、`"listener"`、`"session"`、`"remote"`、`"transport"`。

### mmorpg_proto_define
- 簽名：`int mmorpg_proto_define(string name, mapping config)`
- 參數：`config` 主要鍵——`endian`：`"<"`（預設）/`">"`/`"big"`；`cmd_offset`(0)、`cmd_size`(2，限 1/2/4)；`len_offset`(-1=無長度欄)、`len_size`(2，限 1/2/4)、`len_bias`(0，總長=欄值+bias)；`header_size`（預設由 cmd/len/seed 欄推導）；`max_packet`(65536)、`max_buffer`(262144)、`max_packets_per_sec`(0=不限)；`unknown`：`"raw"`（預設，未知 cmd 照樣回封包、fields=0）/`"error"`/`"skip"`；`len_variable_only`（長度欄只在變長封包出現，定長包只有 cmd+body）；`prefix_bytes`(0..4096，串流開頭跳過的原始 byte 數)；`len_invert`（長度欄位元反轉）；`seed_offset`(-1)、`seed_invert`（header 內每包隨機種子 byte，餵管線）；`cmd_in_payload`（cmd 在解密後 payload 開頭，framing 只靠長度欄）；`scope`：`"payload"`（預設，header 明文）/`"packet"`（整包進管線）；packet scope 另有 `framing`：`"len_prefix"`（預設，明文長度前綴）/`"trial"`（試解密 header 讀 cmd/len，僅限等長步驟）、`frame_len_size`(2)、`frame_len_bias`(0)；`packets`：`([ cmd: 定長int 或 ([ "len": 定長或-1變長, "handler": 函式名, "fields": 欄位schema ]) ])`；`crypto`/`crypto_in`/`crypto_out`：步驟陣列（`crypto` 雙向共用，decode 反序執行）。
- 欄位 schema：每欄 `({ "名稱", "型別" })` 或 mapping `([ "name":, "type":, "optional": 0/1 ])`。型別：`b B h H i I q Q f d`（1/1/2/2/4/4/8/8/4/8 bytes，小寫有號）、`z`（NUL 結尾字串）、`x`/`xN`（跳過/補 N byte）、`sN`（定長字串）、`bytes`（吃完剩餘 payload）、`bytesN`（定長 buffer）、`pN`（N=1/2/4 長度前綴字串）、`pos3`（10-bit x＋10-bit y＋4-bit dir 打包座標）、`pos6`（起訖兩組 pos3）、`array`（重複記錄，mapping 形狀，見注意）。
- 管線步驟：`({ "xor", key })`、`({ "rc4", key })`、`({ "addkey", key })`（舊式加法串流，配合 seed byte）、`({ "des-ecb"|"3des-ecb"|"aes-ecb", key })`、`({ "des-cbc"|"3des-cbc"|"aes-cbc", key, iv })`、`({ "zlib" })`、`({ "gzip" })`、`({ "checksum", "crc32"|"adler32"|"fnv1a32"|"sum" [, size 1/2/4/8，預設4] })`、`({ "cmd_map", ([ 邏輯cmd: wire cmd ]) })`、`({ "cmd_xor_lcg", seed, mul, inc [, shift=16, mask=0x7FFF, pre_advance=0] })`（滾動鑰匙混淆 cmd）。
- 回傳：`1`；同名重定義直接取代。設定不合法 throw（訊息指明哪個鍵/組合）。
- 範例：`mmorpg_proto_define("game", ([ "cmd_size": 2, "len_offset": 2, "packets": ([ 0x0064: ([ "len": -1, "handler": "on_login", "fields": ({ ({ "account", "I" }), ({ "name", "z" }) }) ]) ]) ]));`
- 注意：`array` 欄位須用 mapping 形狀：`([ "name":, "type": "array", "fields": 記錄schema, "count_type": "B"|"H"|"I" 或 "count": 前面整數欄名, "max_count": 上限 ])`；兩者都不給表示記錄吃到 payload 結尾，且必須是最後一欄。變長封包必須有 `len_offset`。遊戲專屬常數（鑰匙、cmd 表）全是 LPC 設定，driver 不含遊戲邏輯。

### mmorpg_proto_remove
- 簽名：`int mmorpg_proto_remove(string name)`
- 參數：協定名。
- 回傳：移除回 `1`，不存在回 `0`。
- 範例：`mmorpg_proto_remove("game_old");`
- 注意：已用舊定義建立的 session/listener 不受影響（持有舊定義），新連線才查不到。

### mmorpg_proto_list
- 簽名：`string *mmorpg_proto_list()`
- 參數：無。
- 回傳：已定義協定名陣列，依字母排序。
- 範例：`write(implode(mmorpg_proto_list(), ", ") + "\n");`
- 注意：GM 面板/開機檢查用。

### mmorpg_proto_encode
- 簽名：`buffer mmorpg_proto_encode(string proto, int cmd, mixed body)`
- 參數：`body`——有欄位 schema 時給欄位 mapping；無 schema 時給 buffer|string 原始 payload。
- 回傳：完整 wire buffer（header＋管線處理後內文）。
- 範例：`buffer wire = mmorpg_proto_encode("game", 0x0064, ([ "account": 1001, "name": "hero" ]));`
- 注意：無狀態一次性編碼，每次全新管線狀態；有滾動鑰匙/串流加密的連線必須用 session 版，否則相位對不上。協定不存在 throw。

### mmorpg_proto_decode
- 簽名：`mixed mmorpg_proto_decode(string proto, buffer|string data)`
- 參數：一段可能含多包的資料。
- 回傳：`({ 封包mapping, 剩餘buffer })`；資料不足一包回 `0`。
- 範例：`mixed r = mmorpg_proto_decode("game", buf); if (r) { handle(r[0]); buf = r[1]; }`
- 注意：無狀態版（全新管線狀態），只解第一包；串流連線用 `mmorpg_session_feed`。未知 cmd 依 config 的 `unknown` 處置。

### mmorpg_session_create
- 簽名：`int mmorpg_session_create(string proto [, mixed state])`
- 參數：協定名；`state` LPC 自訂狀態初值（預設 0），之後以 `mmorpg_session_state` 讀寫。
- 回傳：session id（遞增 int）。
- 範例：`int sid = mmorpg_session_create("game", ([ "stage": "login" ]));`
- 注意：傳輸層連線會自動建 session，一般 lib 不必手建；手建適合測試與自訂傳輸。協定不存在 throw。

### mmorpg_session_close
- 簽名：`int mmorpg_session_close(int session)`
- 參數：session id。
- 回傳：關閉回 `1`，不存在回 `0`。
- 範例：`mmorpg_session_close(sid);`
- 注意：傳輸層斷線時自動關其 session；手動關傳輸層的 session 會讓該連線後續收發 throw，勿這樣做。

### mmorpg_session_feed
- 簽名：`mapping *mmorpg_session_feed(int session, buffer|string data)`
- 參數：新收到的串流片段（任意切割）。
- 回傳：本次湊齊解出的封包 mapping 陣列（可能空陣列）；不完整尾巴留在 session 緩衝。
- 範例：`foreach (mapping pkt in mmorpg_session_feed(sid, chunk)) dispatch(pkt);`
- 注意：緩衝超過 `max_buffer` 清空並 throw；超過 `max_packets_per_sec` throw；`unknown: "skip"` 的包不回傳。session 不存在 throw。

### mmorpg_session_encode
- 簽名：`buffer mmorpg_session_encode(int session, int cmd, mixed body)`
- 參數：同 `mmorpg_proto_encode` 的 cmd/body。
- 回傳：wire buffer，並推進該 session 的出向管線狀態（相位/LCG/RC4）。
- 範例：`buffer wire = mmorpg_session_encode(sid, 0x0065, ([ "result": 1 ]));`
- 注意：同一 session 的封包必須依序編碼送出，跳號或重送舊 wire 會讓 client 解密錯位。

### mmorpg_session_encode_broadcast
- 簽名：`mapping mmorpg_session_encode_broadcast(int *sessions, int cmd, mixed body)`
- 參數：session id 陣列與封包內容。
- 回傳：`([ "wires": 與輸入對齊的 buffer 陣列, "encodes": 實際編碼次數, "groups": 分組數 ])`。
- 範例：`mapping r = mmorpg_session_encode_broadcast(sids, 0x0078, body);`
- 注意：管線狀態相同者共用一次編碼（encode-once），每 session 狀態仍各推進一次；RC4/addkey 永不共用。重複 id 在 wires 出現多次但狀態只推進一次。任一 id 不存在或編碼失敗整批 throw、所有 session 不動。連線層廣播直接用 `mmorpg_broadcast`。

### mmorpg_session_state
- 簽名：`mixed mmorpg_session_state(int session [, mixed new_state])`
- 參數：給第二參數即寫入。
- 回傳：目前（或剛寫入的）state。
- 範例：`mmorpg_session_state(sid, ([ "stage": "char" ])); mapping st = mmorpg_session_state(sid);`
- 注意：傳輸層 handler 拿到封包的 `"session"` 後可用此存取每連線狀態；state 是任意 LPC 值，driver 不解讀。

### mmorpg_session_info
- 簽名：`mapping mmorpg_session_info(int session)`
- 參數：session id（不存在 throw）。
- 回傳：`([ "proto":, "state":, "buffered": 緩衝byte數, "packets_in":, "packets_out":, "bytes_in":, "bytes_out":, "last_activity_ms":, "idle_ms": ])`。
- 範例：`mapping si = mmorpg_session_info(sid); if (si["idle_ms"] > 60000) kick();`
- 注意：`last_activity_ms` 是 driver 單調時鐘（非 Unix 時間），只可算差值。

## 傳輸/www（16）

> 回呼形狀（handler 物件上，函式名可由 options 改）：`on_connect(conn_id, conn_info)` 回 `-1` 拒絕連線；封包先依封包表 `handler` 名分發、無此函式才落到 `on_packet(conn_id, packet)`；`on_disconnect(conn_id, reason)`；`on_error(conn_id, message)`。per-IP 限流 options（tcp/ws/http/wsproxy 通用，預設全關）：`ip_max_connections`（同 IP 同時連線上限）、`ip_connect_limit`＋`ip_connect_window_ms`（預設 60000，超限拒連）、`ip_packet_limit`＋`ip_packet_window_ms`（預設 1000，單連線封包上限）、`ip_rate_action`：`"drop"`（預設）/`"disconnect"`。

### mmorpg_listen
- 簽名：`int mmorpg_listen(int port, string proto, object handler [, mapping options])`
- 參數：`port` 0=系統挑空閒 port（查 `mmorpg_listener_info`）；`proto` 須先 `mmorpg_proto_define`；`options`——`address`(預設 `"0.0.0.0"`)、`on_connect`/`on_packet`/`on_disconnect`/`on_error`（函式名）、`idle_timeout_ms`(0=不限)、`max_connections`(0=不限)、`flush`：`"immediate"`（預設）/`"coalesce"`（同回合送出合併成一次 socket 寫）、`flush_bytes`(8192，合併緩衝達此量提前送)、`transport`：`"tcp"`（預設）/`"ws"`（WebSocket，binary frame 載協定串流），及 per-IP 限流鍵。
- 回傳：listener id；bind 失敗、協定不存在、handler 非物件 throw。
- 範例：`int lid = mmorpg_listen(6900, "game", this_object(), ([ "flush": "coalesce" ]));`
- 注意：每條連線自動建協定 session 並分發封包；事件迴圈自動 poll，不必手動推進。

### mmorpg_http_listen
- 簽名：`int mmorpg_http_listen(int port, string root [, mapping options])`
- 參數：`root` mudlib 內靜態檔案目錄（如 `"/www"`，不存在 throw）；`options`——`address`、`idle_timeout_ms`（預設 30000）、`max_connections`，及 per-IP 限流鍵。
- 回傳：listener id。
- 範例：`mmorpg_http_listen(8080, "/www"); // 瀏覽器開 http://主機:8080/`
- 注意：只做 GET/HEAD 靜態檔，目錄自動找 `index.html`，路徑正規化鎖在 root 內；不是通用 web 框架，動態內容走協定/ws。

### mmorpg_wsproxy_listen
- 簽名：`int mmorpg_wsproxy_listen(int port, mapping routes [, mapping options])`
- 參數：`routes` 白名單 `([ "目標host:port": ({ proto, handler }) 或 ([ "proto":, "handler": ]) ])`，不可空；`options` 同 `mmorpg_listen`（含 flush 與限流鍵）。
- 回傳：listener id。
- 範例：`mmorpg_wsproxy_listen(5999, ([ "127.0.0.1:6900": ({ "game", this_object() }) ]));`
- 注意：client 連 `ws://host:port/<目標host:port>`（roBrowser wsProxy 形狀），binary frame 原樣載該路由協定串流；未列白名單的目標回 403，永遠不是開放代理。

### mmorpg_connect
- 簽名：`int mmorpg_connect(string address, int port, string proto, object handler [, mapping options])`
- 參數：對外連線（跨服通道用）；`options` 同 `mmorpg_listen` 的回呼/flush/idle 鍵。
- 回傳：conn id；`on_connect` 回 `-1` 時回 `0` 且已斷線；連不上 throw（LPC 自己 catch 後重試）。
- 範例：`int cid = mmorpg_connect("127.0.0.1", 6121, "inter", this_object());`
- 注意：同步連線（適合 loopback/LAN peer）；之後收發與入站連線完全同形狀，`mmorpg_conn_send`/`on_packet` 照用。

### mmorpg_listener_close
- 簽名：`int mmorpg_listener_close(int listener)`
- 參數：listener id。
- 回傳：關閉回 `1`，不存在回 `0`。
- 範例：`mmorpg_listener_close(lid);`
- 注意：該 listener 的現有連線一併斷開（reason `"listener_closed"`，`on_disconnect` 照常觸發）。

### mmorpg_listener_info
- 簽名：`mapping mmorpg_listener_info(int listener)`
- 參數：listener id（不存在 throw）。
- 回傳：`([ "listener":, "address":, "port": 實際port, "proto":, "handler":, "accepted": 累計接受數, "connections": 目前連線數, "idle_timeout_ms":, "flush":, "flush_bytes":, "transport": "tcp"|"ws"|"wsproxy"|"http", 限流設定與計數 "ip_*"/"rate_rejected_connections"/"rate_dropped_packets"/"rate_disconnected" ])`。
- 範例：`int real_port = mmorpg_listener_info(lid)["port"]; // port 給 0 時查實際值`
- 注意：http/wsproxy 的 `"proto"` 為空字串、handler 為 0。

### mmorpg_listener_set_rate
- 簽名：`mapping mmorpg_listener_set_rate(int listener, mapping options)`
- 參數：per-IP 限流鍵（同 listen options，只改有給的）。
- 回傳：更新後的 listener_info。
- 範例：`mmorpg_listener_set_rate(lid, ([ "ip_packet_limit": 200, "ip_rate_action": "disconnect" ]));`
- 注意：封包層設定同步套用到既有連線；值不合法（負數、視窗<=0、action 錯誤）throw。

### mmorpg_listeners
- 簽名：`int *mmorpg_listeners()`
- 參數：無。
- 回傳：listener id 陣列，依 id 排序。
- 範例：`foreach (int lid in mmorpg_listeners()) write(mmorpg_listener_info(lid)["port"] + "\n");`
- 注意：GM 面板/關機清理用。

### mmorpg_connections
- 簽名：`int *mmorpg_connections([int listener])`
- 參數：給 listener 只列該 listener 的連線；省略列全部（含對外連線）。
- 回傳：未關閉的 conn id 陣列，依 id 排序。
- 範例：`write("線上連線：" + sizeof(mmorpg_connections()) + "\n");`
- 注意：含 http/ws 連線；要分玩家自己以 conn_info 的 transport/proto 篩。

### mmorpg_conn_info
- 簽名：`mapping mmorpg_conn_info(int conn)`
- 參數：conn id（不存在 throw）。
- 回傳：`([ "conn":, "listener":（對外連線為 0）, "outbound": 0/1, "session":, "remote": "ip:port", "closed": 0/1, "connected_ms":, "idle_ms":, "bytes_in":, "bytes_out":, "queued_out": 合併待送byte數, "transport":, "remote_ip":, "dropped_packets": ])`，session 尚存時再加 `"proto"`、`"state"`、`"packets_in"`、`"packets_out"`、`"buffered"`；wsproxy 連線另有 `"ws_target"`。
- 範例：`mapping ci = mmorpg_conn_info(cid); write(ci["remote"] + " idle " + ci["idle_ms"] + "ms\n");`
- 注意：`connected_ms` 是 driver 單調時鐘，只算差值。

### mmorpg_conn_send
- 簽名：`int mmorpg_conn_send(int conn, int cmd, mixed body)`
- 參數：以該連線的協定 session 編碼（body 形狀同 `mmorpg_proto_encode`）。
- 回傳：送出（或 coalesce 排入）的 byte 數；連線已關回 `-1` 不 throw。
- 範例：`mmorpg_conn_send(cid, 0x0065, ([ "result": 1 ]));`
- 注意：coalesce 模式回的是排入量、非已上線量，回合結束自動 flush；要立刻送用 `mmorpg_conn_flush`。送出失敗觸發 on_error、斷線並 throw。

### mmorpg_broadcast
- 簽名：`mapping mmorpg_broadcast(int *conns, int cmd, mixed body)`
- 參數：conn id 陣列與封包內容。
- 回傳：`([ "sent": 成功數, "failed": 失敗數, "encodes": 實際編碼次數, "groups": 分組數, "bytes": 總byte數 ])`。
- 範例：`mapping r = mmorpg_broadcast(aoi_conns, 0x0078, spawn_body);`
- 注意：encode-once 共用（同 `mmorpg_session_encode_broadcast`）；重複 conn 只送一次；已關/不存在的 conn 計 failed 不中斷其餘投遞。AOI 廣播的標準入口。

### mmorpg_conn_send_raw
- 簽名：`int mmorpg_conn_send_raw(int conn, buffer|string data)`
- 參數：原始 byte，不經協定編碼（ws 連線仍自動包 binary frame）。
- 回傳：送出/排入 byte 數；已關回 `-1`。
- 範例：`mmorpg_conn_send_raw(cid, mmorpg_frame(1, "hello"));`
- 注意：繞過 session 管線狀態，混用於有滾動鑰匙的協定會讓 client 錯位；只用於無狀態協定或握手前資料。

### mmorpg_conn_flush
- 簽名：`int mmorpg_conn_flush(int conn)`
- 參數：conn id（不存在 throw）。
- 回傳：本次實際寫出的 byte 數；無待送或已關回 `0`。
- 範例：`mmorpg_conn_send(cid, cmd, body); mmorpg_conn_flush(cid); // 關鍵封包不等回合末`
- 注意：immediate 模式永遠回 0（本來就直送）。

### mmorpg_conn_close
- 簽名：`int mmorpg_conn_close(int conn [, string reason])`
- 參數：`reason` 斷線原因，預設 `"closed_by_server"`，會傳給 `on_disconnect`。
- 回傳：關閉回 `1`；不存在或已關回 `0`。
- 範例：`mmorpg_conn_close(cid, "kicked");`
- 注意：關閉前盡力 flush 合併待送資料，最後一包不默默遺失；session 一併關閉。

### mmorpg_transport_poll
- 簽名：`int mmorpg_transport_poll()`
- 參數：無。
- 回傳：本次處理的傳輸事件數。
- 範例：`mmorpg_transport_poll(); // 測試/自訂迴圈手動推進`
- 注意：事件迴圈每迭代已自動 poll（同時 poll Socket 包）；正常 lib 不必呼叫，呼叫也安全。

## Socket（14）

> FluffOS sockets package 相容形狀：fd 是 int，回呼在 owner 物件上以函式名呼叫。成功碼 `1`（EESUCCESS），失敗回負數錯誤碼（用 `socket_error` 轉文字），多數不 throw。mode 0..6：2/4 為 datagram（UDP）、其餘 stream（TCP）；read 回呼收到 buffer 的 mode 為 3/4/6，其餘收到 string。read 回呼 `func(fd, data)`、close 回呼 `func(fd)`、listen 回呼 `func(fd)`（之後呼叫 `socket_accept` 取連線）。owner 物件 destruct 時其 socket 自動關閉。

### socket_create
- 簽名：`int socket_create(int mode [, string read_callback [, string close_callback]])`
- 參數：`mode` 0..6；回呼函式名（在目前物件上）。
- 回傳：新 fd（>=0）；mode 越界回 `-12`（EEMODENOTSUPP）。
- 範例：`int fd = socket_create(3, "client_read", "client_close"); // stream+binary`
- 注意：非阻塞 socket，由事件迴圈 poll 分發回呼。

### socket_close
- 簽名：`int socket_close(int fd)`
- 參數：fd。
- 回傳：成功 `1`；fd 無效回 `-6`（EEBADF）。
- 範例：`socket_close(fd);`
- 注意：自己主動關不觸發 close 回呼（對端斷線才觸發）。

### socket_bind
- 簽名：`int socket_bind(int fd, int port)` 或 `int socket_bind(int fd, string address)`
- 參數：port（綁所有介面）或 `"ip port"` 字串。
- 回傳：成功 `1`；fd 無效 `-6`、已綁 `-8`（EEISBOUND）、位址格式錯 `-21`（EEBADADDR）、bind 失敗 `-10`（EEBIND）。
- 範例：`int r = socket_bind(fd, 4000); if (r < 0) write(socket_error(r) + "\n");`
- 注意：listen 前必須先 bind；UDP 收資料也要 bind。

### socket_listen
- 簽名：`int socket_listen(int fd [, string listen_callback])`
- 參數：已 bind 的 stream fd；listen 回呼函式名。
- 回傳：成功 `1`；fd 無效 `-6`、未 bind `-13`（EENOADDR）、失敗 `-15`（EELISTEN）。
- 範例：`socket_listen(fd, "on_accept_ready");`
- 注意：backlog 固定 16；回呼只通知「有連線待取」，要自己 `socket_accept`。

### socket_accept
- 簽名：`int socket_accept(int fd [, string read_callback [, string write_callback]])`
- 參數：listen fd 與新連線的回呼名（close 回呼沿用 listen socket 的）。
- 回傳：新連線 fd；無待取連線或 fd 無效回 `-19`（EEACCEPT）。
- 範例：`void on_accept_ready(int lfd) { int cfd = socket_accept(lfd, "client_read"); }`
- 注意：只能在 listen 回呼後取一條；沒取的連線留待下次通知。

### socket_connect
- 簽名：`int socket_connect(int fd, string address [, string read_callback [, string close_callback]])`
- 參數：`address` 為 `"host port"`；回呼名可覆寫 create 時的。
- 回傳：成功 `1`；fd 無效 `-6`、位址錯 `-21`、被拒 `-23`（EECONNREFUSED）、其他失敗 `-24`（EECONNECT）。
- 範例：`if (socket_connect(fd, "127.0.0.1 6900", "client_read", "client_close") < 0) write("連不上\n");`
- 注意：連線動作本身同步完成（之後非阻塞收發）；host 可為主機名。設了 TLS 驗證 option（見 `socket_set_option`）卻沒給 SNI 回 `-7`。

### socket_write
- 簽名：`int socket_write(int fd, string|buffer data [, string address])`
- 參數：給 `address`（`"ip port"`）走 datagram 送往該址；省略則送已連線對端。
- 回傳：成功 `1`；fd 無效 `-6`、位址錯 `-21`、未連線 `-25`（EENOTCONN）、送失敗 `-28`（EESEND）。
- 範例：`socket_write(fd, "GET / HTTP/1.0\r\n\r\n");`
- 注意：回成功只代表交給 socket，不回實際 byte 數；datagram 未 bind 時自動綁隨機 port。

### socket_address
- 簽名：`string socket_address(int fd)`
- 參數：fd。
- 回傳：本端位址 `"ip port"`；取不到回空字串 `""`（綁所有介面時 ip 顯示 `127.0.0.1`）。
- 範例：`write("監聽於 " + socket_address(fd) + "\n");`
- 注意：是本端（local）位址；對端位址看 `socket_status`。

### socket_error
- 簽名：`string socket_error(int code)`
- 參數：其他 socket efun 回的錯誤碼。
- 回傳：英文說明字串；未知碼回 `"Socket error <code>"`。
- 範例：`int r = socket_connect(fd, addr); if (r < 0) write(socket_error(r) + "\n");`
- 注意：`1` 回 `"Success"`；部分碼（如 `-12`、`-21`、`-28`）無專屬文字、走通用形狀。

### socket_status
- 簽名：`mixed *socket_status([int fd])`
- 參數：省略列全部未關 socket；給 fd 只查一條。
- 回傳：無參數回列陣列，每列 `({ fd, 狀態, 本端位址, 對端位址, mode, owner物件 })`，狀態為 `"LISTEN"`/`"CONNECTED"`/`"OPEN"`（已關不列）；給 fd 回該列本身，查無回空陣列。
- 範例：`foreach (mixed row in socket_status()) write(row[0] + " " + row[1] + " " + row[3] + "\n");`
- 注意：給 fd 時回的是單列不是列陣列，兩種形狀別混。

### socket_set_option
- 簽名：`int socket_set_option(int fd, int option, mixed value)`
- 參數：`option` 1..4（FluffOS TLS 相關選項形狀：1=驗證、2=SNI 主機名等）；`value` 任意值原樣保存。
- 回傳：成功 `1`；fd 無效或 option 越界 throw（不是回錯誤碼）。
- 範例：`socket_set_option(fd, 1, 1); socket_set_option(fd, 2, "example.com");`
- 注意：目前只保存並在 `socket_connect` 檢查「開驗證須給 SNI」；不實際啟用 TLS 加密，勿誤認連線已加密。

### socket_get_option
- 簽名：`mixed socket_get_option(int fd, int option)`
- 參數：fd 與 option 1..4。
- 回傳：先前設的值；未設回 `0`。fd 無效或 option 越界 throw。
- 範例：`if (socket_get_option(fd, 1)) write("已開驗證\n");`
- 注意：與 `socket_set_option` 成對，值原樣存取。

### socket_release
- 簽名：`int socket_release(int fd, object target [, string callback])`
- 參數：把 socket 所有權交給 `target` 物件；給 callback 時先呼叫 `target->callback(fd, 舊owner)` 通知。
- 回傳：成功 `1`；fd 無效 `-6`。
- 範例：`socket_release(cfd, session_ob, "take_socket");`
- 注意：回呼名（read/close）不自動更換，新 owner 需有同名函式或再 `socket_acquire` 改。

### socket_acquire
- 簽名：`int socket_acquire(int fd [, string read_callback [, string close_callback]])`
- 參數：把 socket owner 改為目前物件，可同時換回呼名。
- 回傳：成功 `1`；fd 無效 `-6`。
- 範例：`void take_socket(int fd, object old) { socket_acquire(fd, "my_read", "my_close"); }`
- 注意：與 `socket_release` 搭配完成所有權交接；owner destruct 時 socket 會被自動關閉，交接要趕在那之前。

## 儲存（12）

> journal＋增量 snapshot 的通用 store：變更 append 到 journal、不重寫整檔；snapshot 壓實 journal。崩潰一致性靠 framing＋CRC：寫一半的尾巴紀錄開檔時偵測丟棄並回報、永不半套用。key 是字串、value 是任意可存 LPC 值（int/float/string/buffer/array/mapping）。檔案為 `<dir>/<name>.journal` 與 `<name>.snapshot`，dir 是 mudlib 路徑。store 以名稱識別，後續 efun 第一參數都給名稱字串；未開啟的 store 操作 throw。

### mmorpg_store_open
- 簽名：`mapping mmorpg_store_open(string name, string dir [, mapping options])`
- 參數：`name` 不可含 `/`、`\`、`..`；`options`——`fsync`：`"always"`（每 append 都 fsync，最安全最慢）/`"batch"`（預設，append flush 到 OS、snapshot/close 才 fsync）/`"never"`；`snapshot_every`（自上次 snapshot 起 append N 筆自動 snapshot，0=手動）；`version`（宣告目前 schema 版本，預設 0）；`migrations`：`([ 來源版本int: function ])` 遷移鏈，每步簽名 `mapping fn(mapping all, int from_version)` 回傳新版全部資料。
- 回傳：store info mapping（同 `mmorpg_store_info`）。已開啟同名直接回現有 info（宣告版本不同則 throw）。
- 範例：`mmorpg_store_open("players", "/data/store", ([ "version": 2, "migrations": ([ 0: (: migrate_0_1 :), 1: (: migrate_1_2 :) ]) ]));`
- 注意：磁碟版本低於宣告版本時依鏈自動遷移、成功立刻 snapshot 落盤（只跑一次）；缺任一步或回傳非 mapping 明確 throw 且檔案不動。磁碟版本高於宣告版本拒絕開啟（勿用舊程式猜讀新存檔）。全新 store 直接以宣告版本蓋章、不跑遷移。migration 是純轉換，勿在其中操作 store。

### mmorpg_store_put
- 簽名：`int mmorpg_store_put(string store, string key, mixed value)`
- 參數：key 與任意可存值。
- 回傳：本次 append 的序號 seq（遞增）。
- 範例：`mmorpg_store_put("players", "hero", ([ "level": 50, "hp": 1200 ]));`
- 注意：同 key 覆蓋；值在 append 時序列化，之後改原 mapping 不影響已存資料。

### mmorpg_store_delete
- 簽名：`int mmorpg_store_delete(string store, string key)`
- 參數：要刪的 key。
- 回傳：append 序號 seq（key 本不存在也照樣寫一筆刪除紀錄）。
- 範例：`mmorpg_store_delete("players", "deleted_char");`
- 注意：刪除是 journal 紀錄、snapshot 時才真正消失，磁碟空間不會立刻回收。

### mmorpg_store_get
- 簽名：`mixed mmorpg_store_get(string store, string key)`
- 參數：key。
- 回傳：存的值；不存在回 `0`。
- 範例：`mapping p = mmorpg_store_get("players", "hero"); if (p) restore(p);`
- 注意：存的值本身是 0 時與不存在無法區分；需要區分先查 `mmorpg_store_keys`。

### mmorpg_store_keys
- 簽名：`string *mmorpg_store_keys(string store)`
- 參數：store 名。
- 回傳：全部 key，依字母排序。
- 範例：`write("角色數：" + sizeof(mmorpg_store_keys("players")) + "\n");`
- 注意：只回 key 不載入值，大 store 盤點便宜。

### mmorpg_store_all
- 簽名：`mapping mmorpg_store_all(string store)`
- 參數：store 名。
- 回傳：`([ key: value, ... ])` 全部資料的新 mapping。
- 範例：`mapping all = mmorpg_store_all("players");`
- 注意：整包複製，大 store 慎用；migration 函式收到的就是這種形狀。

### mmorpg_store_snapshot
- 簽名：`int mmorpg_store_snapshot(string store)`
- 參數：store 名。
- 回傳：目前 seq。
- 範例：`mmorpg_store_snapshot("players"); // 維護時段壓實 journal`
- 注意：寫暫存檔、fsync、原子改名蓋舊 snapshot、再截斷 journal；中途崩潰重播會跳過已含紀錄，無害。

### mmorpg_store_info
- 簽名：`mapping mmorpg_store_info(string store)`
- 參數：store 名。
- 回傳：`([ "name":, "keys":, "seq":, "since_snapshot":, "fsync":, "snapshot_every":, "snapshot_loaded": 0/1, "recovered_records": 開檔重播筆數, "dropped_tail_bytes": 丟棄的損壞尾巴byte數, "journal_bytes":, "version":, "disk_version":, "migrated_from": 本次遷移起點（-1=未遷移）, "migrations_applied": ])`。
- 範例：`mapping si = mmorpg_store_info("players"); if (si["dropped_tail_bytes"]) log_warn("journal 尾巴損壞已丟棄");`
- 注意：`dropped_tail_bytes` 非 0 表示上次非正常結束且尾巴紀錄不完整，已安全丟棄。

### mmorpg_store_list
- 簽名：`string *mmorpg_store_list()`
- 參數：無。
- 回傳：目前開啟中的 store 名陣列，依字母排序。
- 範例：`write(implode(mmorpg_store_list(), ", ") + "\n");`
- 注意：只列已 open 的；磁碟上有但未 open 的不在列。

### mmorpg_store_version
- 簽名：`int mmorpg_store_version(string store)`
- 參數：store 名。
- 回傳：目前 schema 版本（open 時宣告/遷移後的版本）。
- 範例：`if (mmorpg_store_version("players") < 2) write("存檔版本舊\n");`
- 注意：磁碟原始版本看 info 的 `"disk_version"`。

### mmorpg_store_set_version
- 簽名：`int mmorpg_store_set_version(string store, int version)`
- 參數：新版本號。
- 回傳：設定後的版本。
- 範例：`convert_all_data(); mmorpg_store_set_version("players", 3);`
- 注意：LPC 已自行轉換完資料時手動蓋章；只准升版（降版 throw），變更立刻 snapshot 落盤；同版呼叫無動作。

### mmorpg_store_close
- 簽名：`int mmorpg_store_close(string store)`
- 參數：store 名。
- 回傳：關閉回 `1`，本未開啟回 `0`。
- 範例：`mmorpg_store_close("players"); // 關機前`
- 注意：關閉時 journal flush+fsync；不 snapshot，journal 留著下次 open 重播。關後再操作該名 throw。

## 資源表（6）

> 原生解析器整包跑完（無逐字 LPC 回呼），多 MB 資料庫一秒內。文字輸入 string|buffer 皆可、以 UTF-8 解碼；行導向格式的錯誤 throw 並帶 1-based 行號。欄位語意/型別映射全是 LPC 選項，driver 不含遊戲 schema。YAML/KV 共用純量推斷：`null`/`~`/空→0，`true`/`false`→1/0，`0x` 與十進位→int（但 `"01"` 這類前導零多位數保持字串，保住代碼原形），小數/指數→float，引號字串去跳脫，其餘為字串；`yes/no/on/off` 不是布林。

### mmorpg_parse_table
- 簽名：`mixed *mmorpg_parse_table(buffer|string data [, mapping options])`
- 參數：`options`——`delimiter`（單字元，預設 `","`，TSV 給 `"\t"`）；`header`（非 0：首筆為欄名）；`columns`（欄名陣列，或 `([ "name":, "type": "int"|"float"|"bool"|"string" ])` 陣列，type 預設 string；mapping 省 name 時取 header 名，可 header+columns 組合）；`comment`（行首前綴如 `"//"`/`"#"`，允許前導空白）；`skip`（先跳過的實體行數）；`trim`（預設 1，修剪未引號欄位兩端空白）；`nested_delimiters`（開/閉成對字串如 `"{}"` 或 `"{}[]"`，巢狀內分隔符與換行不切欄，舊 db 的 `{ bonus bStr,1; }` 腳本欄保持一欄）。
- 回傳：有 header/columns 回 mapping 陣列（鍵為欄名、值依型別轉換）；都沒有回字串陣列的陣列。
- 範例：`mixed *rows = mmorpg_parse_table(txt, ([ "comment": "//", "columns": ({ ([ "name": "id", "type": "int" ]), "name", ([ "name": "price", "type": "int" ]) }) ]));`
- 注意：雙引號欄可含分隔符、`""` 跳脫引號、可跨行；空行跳過。每筆欄數須與 header/columns（或首筆）一致，否則帶行號 throw；型別轉換失敗同。空欄轉 int/bool 得 0、float 得 0.0；int 收十進位與 0x（`"01"` 在此是合法 int 1）；bool 收 true/false/yes/no/1/0。欄名重複 throw。

### mmorpg_parse_yaml
- 簽名：`mixed mmorpg_parse_yaml(buffer|string data [, mapping options])`
- 參數：`options` 只有 `max_depth`（巢狀上限，預設 100，須 >0）。
- 回傳：mapping/array/純量（空文件回 0）。
- 範例：`mapping doc = mmorpg_parse_yaml(read_file("/rodata/db/item_db.yml")); mixed *body = doc["Body"];`
- 注意：支援縮排 mapping、`- ` 清單（項目可開 mapping）、`#` 註解、block scalar `|`/`>`（含 +/- chomping）、flow 集合 `[a, b]`/`{k: v}`、文件標記 `---`/`...`；鍵也做純量推斷。**不支援** anchor/alias/tag（`&a`、`*a`、`!!str`）、多文件、tab 縮排、多行 plain scalar，遇到明確 throw。重複鍵後者勝。

### mmorpg_parse_yaml_file
- 簽名：`mixed mmorpg_parse_yaml_file(string path [, mapping options])`
- 參數：`path` mudlib 路徑；`options`——`imports`（預設 1 跟隨 import 清單，0 只解析本檔）；`import_keys`（import 清單的鍵路徑，預設 `({ "Footer", "Imports" })`，找不到時退回頂層最後一鍵）；`path_key`（預設 `"Path"`，條目是純字串時即路徑本身）；`mode_key`（預設 `"Mode"`）；`modes`（接受的 mode 值陣列，有 mode 但不在列者跳過，無 mode 者保留；省略全收）；`base`：`"root"`（預設，相對路徑對 root 解析）/`"file"`（對匯入檔目錄）；`root`（預設 `"/"`，把資源樹掛在如 `"/rathena"` 時給它）；`merge`：`"append"`（預設，mapping 深合併、陣列串接、純量以 import 勝）/`"override"`（陣列取代）/`"keep"`（自家純量/陣列勝、import 只補缺鍵）；`max_import_depth`（預設 16）；`dedupe`（預設 1，已載入檔跳過不重複合併）；`missing`：`"error"`（預設）/`"skip"`；`report`（非 0 回報告形狀）；`max_depth`（同 yaml）。
- 回傳：合併後文件；`report` 非 0 時回 `([ "doc": 文件, "files": 載入路徑陣列（載入序）, "skipped": 跳過路徑陣列 ])`。
- 範例：`mapping doc = mmorpg_parse_yaml_file("/rathena/db/item_db.yml", ([ "root": "/rathena", "modes": ({ "Renewal" }), "missing": "skip" ]));`
- 注意：import 循環 throw 並指名鏈；路徑沙箱在 mudlib 內（`..` 不可逃出），每檔過 master 的 valid_read，如同 read_file。合併後文件保留 import 清單本身，LPC 忽略或讀 report 的 files。

### mmorpg_parse_kv
- 簽名：`mapping mmorpg_parse_kv(buffer|string data [, mapping options])`
- 參數：`options`——`separator`（預設 `"="`，`":"` 亦常見；只切第一個出現處，值可再含分隔符）；`comment`（行首前綴；預設 `#` 與 `;` 皆註解，給 `""` 停用）；`sections`（預設 1：`[name]` 開巢狀 mapping，首個 section 前的鍵留頂層，重複 section 合併；0 時 `[name]` 行是錯誤）；`trim`（預設 1）。
- 回傳：mapping（section 為巢狀 mapping），值做純量推斷。
- 範例：`mapping cfg = mmorpg_parse_kv(read_file("/data/server.ini")); int port = cfg["network"]["port"];`
- 注意：重複鍵後者勝；非空非註解行缺分隔符帶行號 throw；section 名與先前鍵衝突 throw。

### mmorpg_parse_libconfig
- 簽名：`mapping mmorpg_parse_libconfig(buffer|string data [, mapping options])`
- 參數：`options`——`include`：`"marker"`（預設，`@include "path"` 留作 `"@include"` 鍵、重複收集成陣列，由 LPC 自行解析）/`"skip"`；`duplicates`：`"last"`（預設後者勝）/`"collect"`（重複鍵收集成陣列保序）。
- 回傳：mapping。
- 範例：`mapping conf = mmorpg_parse_libconfig(txt, ([ "duplicates": "collect" ]));`
- 注意：libconfig 形狀：群組 `{ k: v }`、清單 `( ... )`、陣列 `[ ... ]`、`key: value`/`key = value`、`//`/`/* */`/`#` 註解、引號字串串接、int/float/bool/裸識別字；角引號字串（`<" ... ">`，可多行）原樣讀到 `">`（舊 db 腳本欄形狀）。錯誤帶行號 throw。掉落表同物品兩種機率這類重複鍵要用 `collect`，否則靜默遺失。

### mmorpg_parse_grid
- 簽名：`mapping mmorpg_parse_grid(buffer|string data [, mapping options])`
- 參數：`options`——`width_offset`(0)、`height_offset`(4)、`dim_type`：`"u16le"|"u32le"|"u16be"|"u32be"`（預設 `"u32le"`）；`header_bytes`（cell 資料起點，預設在尺寸欄之後）；`cell_bytes`（每格 byte 數，預設 1）；`type_offset`（型別 byte 在格內偏移，預設 0）；`blocked_values`（阻擋型別值陣列，預設 `({1})`）；`flip_y`（非 0：檔案首列是底列）。
- 回傳：`([ "width":, "height":, "blocked": 阻擋格數, "cells": 型別byte的buffer（地圖座標 row-major，索引 y*width+x，已套 flip） ])`。
- 範例：`mapping g = mmorpg_parse_grid(gat, ([ "header_bytes": 14, "width_offset": 6, "height_offset": 10, "cell_bytes": 20, "blocked_values": ({ 1, 5 }) ]));`
- 注意：資料長度須精確等於 `header_bytes + width*height*cell_bytes`（尾巴先在 LPC 切掉）；尺寸為 0 或過大 throw。只解析不建地圖；要直接建圖用 `mmorpg_map_load` 的 `"grid"` format（同一組選項）。

## 腳本橋（14）

> 原生 lexer/parser/bytecode VM 跑 C-like NPC/對話腳本：driver 只管語言機制，未知指令分派給 LPC handler、變數前綴→儲存的對照是 LPC 設定、對話封包由 LPC 決定。對話是 coroutine 形狀：handler 回 suspend 則 VM 連同 frame/值堆疊/scope 停在 session 裡，resume 續跑。腳本內 mapping 字面值 `([ key: value ])` 建的是真 LpcMapping，與 LPC 互通；`getmapsize`/`mapkeys`/`mapdelete` 是語言內建，mapping+mapping 為聯集（右勝）。

### mmorpg_script_parse
- 簽名：`mapping mmorpg_script_parse(buffer|string source)`
- 參數：腳本原始碼（UTF-8）。
- 回傳：`([ "ok": 0/1, "error":, "line":, "labels": 排序後label陣列, "commands": 用到的指令名陣列, "functions": 本地函式名陣列, "instructions": 指令數 ])`。
- 範例：`mapping r = mmorpg_script_parse(src); if (!r["ok"]) write("第" + r["line"] + "行：" + r["error"] + "\n");`
- 注意：壞原始碼不 throw（ok=0 帶錯誤與行號），適合整樹掃描解析率；不註冊任何東西。

### mmorpg_script_compile
- 簽名：`int mmorpg_script_compile(buffer|string source [, mapping options])`
- 參數：`options`——`name`（具名腳本可被其他腳本 `callfunc "名稱", ...` 呼叫）；`function`（非 0：同時註冊為全域使用者函式，可直接以名稱呼叫，須給 name）。
- 回傳：script id（遞增 int）。解析錯誤 throw 並帶行號（與 parse 版不同）。
- 範例：`int id = mmorpg_script_compile(src, ([ "name": "Guide" ]));`
- 注意：同名重編譯取代註冊表條目（舊 id 仍可 run）；全域函式名不分大小寫。

### mmorpg_script_compile_info
- 簽名：`mapping mmorpg_script_compile_info(buffer|string source [, mapping options])`
- 參數：同 `mmorpg_script_compile`。
- 回傳：同 `mmorpg_script_parse` 的 mapping 再加 `"id"`（失敗為 0）。
- 範例：`mapping r = mmorpg_script_compile_info(src, ([ "name": name ])); if (r["ok"]) register_npc(r["id"]); else log_bad(name, r);`
- 注意：一次解析同時拿資訊與註冊（整樹開機編譯上萬腳本用）；壞原始碼不 throw。

### mmorpg_script_info
- 簽名：`mapping mmorpg_script_info(int id)`
- 參數：script id（未知 throw）。
- 回傳：`([ "id":, "name":, "labels":, "commands":, "functions":, "instructions": ])`。
- 範例：`write(mmorpg_script_info(id)["name"] + "\n");`
- 注意：`commands` 是腳本會分派給 handler 的指令清單，可預先檢查 handler 有沒有實作。

### mmorpg_script_list
- 簽名：`int *mmorpg_script_list()`
- 參數：無。
- 回傳：已編譯 script id 陣列，依 id 排序。
- 範例：`write("腳本數：" + sizeof(mmorpg_script_list()) + "\n");`
- 注意：含已被同名取代的舊 id；沒有反註冊單一腳本的 efun。

### mmorpg_script_register_function
- 簽名：`int mmorpg_script_register_function(string name, int id)`
- 參數：函式名（不可空）與已編譯 script id。
- 回傳：`1`。
- 範例：`mmorpg_script_register_function("F_GetJob", id);`
- 注意：把既有腳本登記進全域函式表（取代同名舊登記，不分大小寫）；之後其他腳本可直接 `F_GetJob(...)` 或 `callfunc` 呼叫，suspend/getarg/回傳值跨界可用。解析順序：本地函式→全域函式→handler 指令。

### mmorpg_script_clear_functions
- 簽名：`int mmorpg_script_clear_functions()`
- 參數：無。
- 回傳：清除的全域函式登記數。
- 範例：`mmorpg_script_clear_functions(); reload_all_scripts();`
- 注意：整樹重載前先清，讓已移除的函式停止解析、不殘留上一版。

### mmorpg_script_functions
- 簽名：`mapping mmorpg_script_functions()`
- 參數：無。
- 回傳：`([ 小寫函式名: script_id, ... ])`。
- 範例：`if (!mmorpg_script_functions()["f_getjob"]) write("函式未載入\n");`
- 注意：鍵一律小寫，查詢先 `lower_case`。

### mmorpg_script_run
- 簽名：`mapping mmorpg_script_run(int id, object handler, mapping context)`
- 參數：`context`——`vars`：`([ 儲存名: mapping ])` 變數儲存（原地修改，持久化是 LPC 的事）；`prefixes`：`([ ".@": "scope", "@": "char_temp", "": "char", "#": "account", "$": "global" ])` 前綴→儲存對照（最長前綴勝，`"scope"` 是引擎保留的每 frame 儲存）；`constants`：唯讀裸名常數 mapping；`data`：任意值原樣交 handler；`handler_fn`（預設 `"script_command"`）；`entry`（起始 label，`""`=頂端，如 `"OnInit"`，label 不存在 throw）；`args`（getarg/getargcount 用）；`max_steps`（每段指令預算，預設 100000）；`call_stores`：`([ 小寫函式名: ([ 儲存名: mapping ]) ])` 全域函式執行期間的儲存覆寫。
- 回傳：結果 mapping `([ "status": "suspended"|"ended"|"error", "session": id, "prompt":, "value":, "error": ])`。
- 範例：`mapping r = mmorpg_script_run(id, this_object(), ([ "vars": ([ "char": char_vars ]), "prefixes": ([ "": "char", ".@": "scope" ]), "data": player ]));`
- 注意：handler 形狀 `handler->script_command(session, name, args, data, refs)`；refs 是每參數的變數參照描述（0=值參數、`([ "name": ".@x", "index": -1或i ])`=變數），handler 可回 `([ "refs": ([ 參數序: 新值 ]) ])` 寫回呼叫者變數（寫非變數參數是腳本錯誤）。handler 回傳：一般值=指令結果；`([ "suspend": 1, "prompt": 任意 ])` 暫停等 resume；`([ "end": 1, "value": v ])` 終止；`([ "error": "訊息" ])` 腳本錯誤；`([ "value": v ])` 包裝回傳。menu/input 是語言原語但仍分派 handler 決定怎麼問玩家。

### mmorpg_script_resume
- 簽名：`mapping mmorpg_script_resume(int session, mixed value)`
- 參數：suspended 的 session id 與續跑值。
- 回傳：同 run 的結果 mapping。
- 範例：`mapping r = mmorpg_script_resume(sid, choice); // menu 選項（1-based）`
- 注意：menu 暫停時 value 是 1-based 選項序（越界回 status error）；input 暫停時 value 寫入目標變數；其餘成為被暫停指令呼叫的回傳值。session 不存在或未暫停 throw。

### mmorpg_script_close
- 簽名：`int mmorpg_script_close(int session)`
- 參數：session id。
- 回傳：關閉回 `1`，不存在（或已結束）回 `0`。
- 範例：`mmorpg_script_close(sid); // 玩家離線/走遠時中止對話`
- 注意：ended/error 的 session 已自動移除；只有 suspended 的需要手動關，否則 session 會留著佔記憶體。

### mmorpg_script_sessions
- 簽名：`int *mmorpg_script_sessions()`
- 參數：無。
- 回傳：現存 session id 陣列，依 id 排序。
- 範例：`write("進行中對話：" + sizeof(mmorpg_script_sessions()) + "\n");`
- 注意：GM 面板/除錯用；逐一狀態用 `mmorpg_script_current`。

### mmorpg_script_current
- 簽名：`mixed mmorpg_script_current(int session)`
- 參數：session id。
- 回傳：`([ "id": script_id, "name":, "function": 正在執行的使用者函式名（頂層為 ""） ])`；session 未知/已結束回 `0`。
- 範例：`mapping cur = mmorpg_script_current(sid); // handler 內查「現在跑哪支腳本」`
- 注意：取的是最上層 frame；handler 回呼期間呼叫最有用。

### mmorpg_brace_extract
- 簽名：`mixed *mmorpg_brace_extract(string *lines, int start)`
- 參數：逐行字串陣列與起始行索引（區塊的 `{` 在 start 之前的 header 行已開啟）。
- 回傳：`({ body字串, next索引 })`；next 是結尾行之後的索引，未閉合時為 `sizeof(lines)`。
- 範例：`mixed *r = mmorpg_brace_extract(lines, i + 1); string body = r[0]; i = r[1];`
- 注意：原生數大括號，忽略字串內與 `//` 註解內的括號；header 語意留 LPC。整樹載入時逐字在 LPC 抽區塊是瓶頸，這支是原生熱路徑。

## Worker（5）

> 通用 worker pool：純計算 job 在背景執行緒跑、結果回事件迴圈交付，LPC 狀態永遠只被主執行緒碰。參數須是純資料（driver 先複製再交執行緒）；回呼形狀 `callback(job_id, ([ "ok": 0/1, "type":, "result": 或 "error":, "elapsed_ms": ]))`。

### mmorpg_job_submit
- 簽名：`int mmorpg_job_submit(string type, mapping params [, object handler, string|function func])` 或 `int mmorpg_job_submit(string type, mapping params, function func)`
- 參數：`type` 與 `params`——`"path"`：`map`、`x0`、`y0`、`x1`、`y1`、`diag`→`({ ({x,y}), ... })` 或 0（地圖在鎖內快照、搜尋離鎖）；`"compress"`/`"decompress"`：`data`、`format`：`"zlib"`（預設）/`"gzip"`→buffer；`"hash"`：`data`、`algo`：`"sha256"`（預設）/`"sha1"`/`"md5"`→小寫 hex 字串；`"parse_yaml"`：`data`、可選 `max_depth`→解析值；`"parse_table"`：`data` 加其餘 table 選項→解析列。`params` 可省略/給 0（無參數 job 仍會因缺鍵 throw）。
- 回傳：job id（遞增 int）。未知 type、缺鍵、佇列滿、handler 無效 throw。
- 範例：`mmorpg_job_submit("path", ([ "map": "prontera", "x0": x, "y0": y, "x1": tx, "y1": ty, "diag": 1 ]), this_object(), "on_path_done");`
- 注意：不給回呼也可以（結果丟棄，靠 `mmorpg_job_info` 看狀態）；handler destruct 後結果不交付。job 執行錯誤不 throw、走回呼的 `"error"`。`mmorpg_reset` 後在途 job 結果丟棄。

### mmorpg_job_poll
- 簽名：`int mmorpg_job_poll()`
- 參數：無。
- 回傳：本次交付回呼數。
- 範例：`mmorpg_job_poll(); // 測試/自訂迴圈手動交付`
- 注意：事件迴圈每迭代自動交付；重入呼叫回 0。交付後 job 紀錄移除，`mmorpg_job_info` 查不到。

### mmorpg_job_info
- 簽名：`mixed mmorpg_job_info(int id)`
- 參數：job id。
- 回傳：`([ "id":, "type":, "state": "queued"|"running"|"done"|"cancelled", "elapsed_ms":, "queued_ms": 自送出起毫秒 ])`；查無（未送出或已交付）回 `0`。
- 範例：`mapping ji = mmorpg_job_info(jid); if (ji && ji["state"] == "running") write("計算中\n");`
- 注意：done 只在交付前短暫可見；不要拿它當結果通道，結果走回呼。

### mmorpg_job_cancel
- 簽名：`int mmorpg_job_cancel(int id)`
- 參數：job id。
- 回傳：取消成功 `1`；job 不存在或非 queued（running/done）回 `0`。
- 範例：`mmorpg_job_cancel(jid); // 玩家改目標，舊尋路作廢`
- 注意：只有排隊中的能取消；running 的無法取消、會跑完且結果照常交付，LPC 自己以 job id/世代號忽略過期結果。

### mmorpg_job_config
- 簽名：`mapping mmorpg_job_config([mapping options])`
- 參數：`options`——`workers`（1..64，預設 CPU 數-1 夾在 1..4）；`max_queue`（>=1，預設 1024，queued+running 上限）。
- 回傳：`([ "workers":, "max_queue":, "pending": 目前queued+running數 ])`；不給 options 就是查詢。
- 範例：`mmorpg_job_config(([ "workers": 2, "max_queue": 256 ]));`
- 注意：改 workers 只影響新送出的 job（已跑的用舊寬度）；值越界 throw。佇列滿時 submit throw，LPC 要做背壓（丟棄/合併請求）。

## 效能分析（3）

> 事件迴圈 profiler 的 LPC 讀取面：driver 只給數字，呈現與告警閾值是 LPC 的事。類別固定六種：`tick`、`poll`、`callout`、`heartbeat`、`flush`、`packet`（封包 handler 熱點看 packet）。

### mmorpg_profile
- 簽名：`mapping mmorpg_profile()`
- 參數：無。
- 回傳：`([ "enabled": 0/1, "tick": 統計, "poll": 統計, ... ])`；每類統計 `([ "count":, "total_us":, "avg_us":, "max_us":, "buckets": ({ <100us, <1ms, <5ms, <20ms, <50ms, >=50ms }) ])`，單位微秒。
- 範例：`mapping p = mmorpg_profile(); write("packet avg " + p["packet"]["avg_us"] + "us max " + p["packet"]["max_us"] + "us\n");`
- 注意：已知類別永遠出現（無樣本 count=0），LPC 不必先判存在；buckets 是次數分佈，看尾巴（>=50ms）比看平均重要。

### mmorpg_profile_reset
- 簽名：`int mmorpg_profile_reset()`
- 參數：無。
- 回傳：`1`。
- 範例：`mmorpg_profile_reset(); // 量測新場景前清零`
- 注意：清全部類別統計，不影響 enabled 狀態。

### mmorpg_profile_set_enabled
- 簽名：`int mmorpg_profile_set_enabled([int enabled])`
- 參數：非 0 開、0 關；省略只查詢。
- 回傳：目前狀態 0/1。
- 範例：`mmorpg_profile_set_enabled(0); // 正式服關閉量測`
- 注意：預設開啟、低開銷；關閉後量測點只剩 bool 檢查，統計保留不自動清零。

## 健康探針（1）

### mmorpg_health
- 簽名：`mapping mmorpg_health()`
- 參數：無。
- 回傳：`([ "state": "booting"|"running"|"watchdog-shutdown", "uptime_sec":, "loop_age_ms": 事件迴圈距上次推進毫秒, "probe_count":, "soft_stalls":, "strikes":, "barrier": 0/1, "self_check": ([ 項目: 結果字串, ... ]) ])`。
- 範例：`mapping h = mmorpg_health(); if (h["state"] != "running") write("狀態異常：" + h["state"] + "\n");`
- 注意：@指令/GM 面板/外部監控讀取用；告警與重啟策略是 LPC/監督者的事。形狀與 watchdog 行為見 [健康探針與watchdog.md](健康探針與watchdog.md)。
