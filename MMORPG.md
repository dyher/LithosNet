# MMORPG 架構（2026-12-22）

前提已達成：FluffOS testsuite 對齊（batch249 全綠，唯一失敗為
雲端 VM 禁 UDP 的環境因素）、ES2 真 mudlib 開機驗證成功
（telnet 登入、look/who/help/score/移動/save/quit、NPC heart_beat）。

## 分層

```
Transport（telnet / WebSocket / 二進位封包，同一 session 抽象）
  └─ LPC 世界邏輯（Login/Char/Map、戰鬥、技能、經濟——寫 LPC）
       └─ MMORPG efun（driver 原生：空間/AOI/尋路/封包 codec/crypto）
            └─ LPC VM + 物件模型（FluffOS 對齊層，不動語意）
```

原則（ARCHITECTURE.md 定調）：吃效能的邏輯與封包加解密下沉
driver，LPC 以 efun 調用；換遊戲協定只換 LPC 層封包定義。
MMORPG efun 是公開 API，命名/參數語意發布後不輕易改。

## Entity / World model

- driver 不擁有 entity 身分：entity 以 LPC 選定的 int id 註冊進
  空間索引，LPC 物件自行維護 id → object 對照（玩家、NPC、掉落物
  皆然）。這樣 LPC 物件的 destruct/recompile 不綁死 driver 狀態，
  mudlib 決定 id 分配策略（如 rAthena 的 account/char/mob id 段）。
- 地圖以字串名註冊（`mmorpg_map_create`），座標為整數格子
  （rAthena cell 語意）；kind 為 LPC 自訂 int 分類（玩家/NPC/物品…），
  查詢可依 kind 過濾。
- 空間索引：uniform grid hash，cell 大小建圖時指定（預設 16）。
  移動只在跨 cell 時更新索引；範圍查詢只掃覆蓋 cell。
- 障礙格由 LPC 載入地圖資料時以 `mmorpg_map_set_blocked` 填入
  （之後批次可加批次匯入 efun 讀 rAthena gat 格式）。

## Tick 模型

- 沿用既有 event loop：heart_beat/call_out/microtask 同一排程器，
  單執行緒確定性。MMORPG 地圖 tick 由 LPC daemon 以 call_out
  驅動（建議 100–200ms），每 tick 對玩家做 AOI diff 後只送
  enter/leave/stay 增量，不全量廣播。
- 效能瓶頸出現再分 zone 多執行緒；efun 內部已加鎖，API 不變。

## AOI

- `mmorpg_aoi(map, id, radius)` 回半徑內 entity id（依距離排序，
  不含自己）；`mmorpg_entities_in_range(map, x, y, radius[, kind])`
  為座標版。
- `mmorpg_aoi_diff(old, new)` 回 `([ "enter":…, "leave":…, "stay":… ])`，
  LPC 據此送 spawn/despawn/移動封包。事件推送（driver 主動 callback）
  列為後續批次，查詢+diff 先行，語意等價且好測。

## 尋路 / 碰撞

- `mmorpg_path(map, x1, y1, x2, y2[, diagonal])`：A*，4 向預設、
  8 向可選（禁切角）；回步進座標陣列（不含起點、含終點），
  無路回 0。障礙即碰撞模型。
- `mmorpg_line_of_sight`：Bresenham，技能/遠程判定用。
- `mmorpg_distance2`：平方距離，避免浮點。

## 封包層（通用協定引擎 + LPC 設定，2026-12-22 第二批）

設計原則（使用者定調）：協定層只做大多數 MMORPG 都有的通用
機制，遊戲專屬差異由 LPC 呼叫設定表達；driver 保持簡潔、不綁死
單一 MMORPG，又不退回純 LPC 逐 byte 實現拖垮效能。也就是
**通用引擎原生下沉、差異以設定表達**：LPC 註冊協定定義一次，
之後每封包的拆包/分派/欄位編解碼/加解密都在原生層依設定執行，
不逐封包回 LPC 做 byte 操作；LPC 只收到解好的 mapping 與
handler 名，自己決定遊戲邏輯。driver 內不出現任何遊戲專屬
命名與邏輯（金鑰常數、cmd 對照、欄位佈局全在 LPC 設定裡）。

### 協定定義 `mmorpg_proto_define(name, config)`

config 為 mapping，全部可選（預設 u16le cmd、無長度欄位）：

| 鍵 | 語意 |
|---|---|
| `endian` | `"<"`（預設）/ `">"`，作用於 header 與欄位 |
| `cmd_offset` / `cmd_size` | cmd 位置與寬度（1/2/4） |
| `len_offset` / `len_size` | 長度欄位位置與寬度；`len_offset: -1` 為無 |
| `len_bias` | 總長 = 長度欄位值 + bias（長度含 header 時 0；只計其後內容時為欄位結束位置） |
| `header_size` | header 總長（預設由 cmd/len 結束位置推得，可加大留 padding） |
| `max_packet` / `max_buffer` | 單封包 / session 未拆緩衝上限（防爆） |
| `max_packets_per_sec` | session 封包速率上限（0 = 不限） |
| `unknown` | 未知 cmd：`"raw"`（原樣交付）/ `"skip"` / `"error"` |
| `packets` | 封包表：`([ cmd: 固定總長 ])` 或 `([ cmd: ([ "len": 總長或-1變長, "handler": "函式名", "fields": schema ]) ])` |
| `crypto` / `crypto_in` / `crypto_out` | 管線步驟陣列（見下） |
| `scope` | `"payload"`（預設，header 明文）/ `"packet"`（整包含 header 進管線，見下） |
| `framing` | scope packet 的拆包策略：`"len_prefix"`（預設）/ `"trial"` |
| `frame_len_size` / `frame_len_bias` | len_prefix 的明文長度前綴寬度（1/2/4）與 bias（blob 長 = 前綴值 + bias） |

欄位 schema 為 `({ ({ "欄位名", "型別" }), … })`，描述 header
之後的 payload：`b B h H i I q Q` 整數、`f d` 浮點、`z` NUL
結尾字串、`sN` 定長字串（NUL 補齊/去除）、`pN` 長度前綴字串
（N=1/2/4）、`bytes` 剩餘全部、`bytesN` 定長 buffer、`xN` 跳過。
欄位可用 mapping 形式 `([ "name":…, "type":…, "optional":1 ])`。

### Crypto 管線（步驟以 LPC 組合，encode 依序、decode 逆序）

payload 步驟：`({ "xor", key })`（串流相位由 session 保存）、
`({ "rc4", key })`、`({ "zlib" })` / `({ "gzip" })`、
`({ "checksum", "crc32"|"adler32"|"fnv1a32"|"sum", bytes })`
（trailer 附在 payload 尾、含在總長內，decode 驗證）、
`({ "aes-ecb"|"aes-cbc"|"des-ecb"|"des-cbc"|"3des-ecb"|"3des-cbc", key[, iv] })`
（無 padding，payload 須 block 對齊）、
`({ "addkey", key })`（legacy 加法金鑰串流：
`enc[i] = (~plain[i] + key[i%len] + seed) & 0xff`，seed 為每包
header 種子 byte，見下）。
Legacy framing 變體（早期 MMORPG 常見，皆 LPC 設定）：
`len_invert`（長度欄位位元反轉儲存）、`seed_offset`/`seed_invert`
（header 內每包隨機 seed byte，送出時 driver 產生、反轉儲存，
供 addkey 等步驟使用）、`cmd_in_payload`（cmd 在加密 payload
首欄、明文 header 只剩長度與 seed，拆包靠長度欄位；payload
scope 專用）。範例見 protocol.lpc 的 legacy_f。
cmd 步驟：`({ "cmd_map", ([ 邏輯cmd: 線上cmd ]) })`、
`({ "cmd_xor_lcg", seed, mul, inc, shift, mask, pre_advance })`
——通用旋轉金鑰混淆：state 以 `state = state*mul + inc`（uint32）
每封包輪替，線上 cmd XOR `(state >> shift) & mask`；
`pre_advance` 為首封包前先輪替次數。某遊戲的 packet_keys
三常數只是這組參數的一組取值，寫在 LPC 設定裡。
預設 scope `"payload"`：header 保持明文以便拆包（長度/cmd 可讀），
管線只作用於 payload。scope `"packet"`（第十二批）：整包
（header+payload，cmd 步驟先作用於明文 header）進管線，拆包靠
`framing` 策略——`"len_prefix"` 在密文 blob 外加明文長度前綴
（`frame_len_size`/`frame_len_bias`，任何管線皆可，含壓縮/checksum
trailer 在 blob 內）；`"trial"` 無前綴，driver 以複製的 session
狀態試解密開頭 bytes（header 長，block cipher 向上取整到一個
block）讀出 cmd/長度，未滿一包不消耗也不推進狀態，滿包後才正式
解密。trial 限長度不變步驟（xor/rc4/cmd_map/cmd_xor_lcg/block
cipher），zlib/gzip/checksum 在 define 時被拒。packet scope 下
封包表 `len` 與長度欄位指明文總長，`max_packet` 同時 bound 明文
與密文 blob。範例見 protocol.lpc 的 sealed_a/b/c。

### Session

`mmorpg_session_create(proto[, state])` 回 int id；session 持有
串流緩衝、雙向 crypto 狀態、LPC 自訂 state 與統計。
`mmorpg_session_feed(id, buffer)` 餵入任意切分的串流，回完整
封包陣列，每個為
`([ "cmd":…, "handler":…, "fields": mapping 或 0, "payload": buffer, "raw": buffer ])`，
未滿一包的 bytes 留在緩衝。`mmorpg_session_encode(id, cmd, fields或payload)`
回線上 bytes。`mmorpg_session_state(id[, state])`、
`mmorpg_session_info(id)`（proto/state/buffered/封包與 byte
計數/last_activity_ms/idle_ms，供 LPC daemon 做心跳逾時判斷）、
`mmorpg_session_close(id)`。
無狀態一次性版本：`mmorpg_proto_encode(proto, cmd, body)`、
`mmorpg_proto_decode(proto, buffer)` 回 `({ packet, rest })`，
資料不足回 0。`mmorpg_proto_list()` / `mmorpg_proto_remove(name)`；
`mmorpg_reset()` 一併清除協定與 session。

### 範例（`mudlib/tests/protocol.lpc`，全由 LPC 設定表達）

- 範例 A（rAthena 風格）：u16le cmd + u16le 總長、固定長登入包
  （version/name/pass 欄位）+ 變長聊天包、`cmd_xor_lcg`
  旋轉金鑰混淆。換 packetver 只換 LPC 裡三個常數。
- 範例 B（假想另一款）：u32be 長度前綴 + u16be cmd、
  `cmd_map` 重映射、XOR payload + CRC32 trailer、大端欄位。
- 另有 zlib→RC4→checksum 管線與 AES-ECB 協定、unknown 政策與
  rate limit 的設定範例。同一引擎、零 driver 改動。

### 基礎 codec efun（第一批，保留）

`mmorpg_pack/unpack`（`<`/`>` endian，bBhHiIqQ/z/x）、
`mmorpg_xor(buf, key[, offset])`、`mmorpg_crc32`、
`mmorpg_checksum(buf[, algo])`、`mmorpg_frame/unframe`
（u16le cmd + u16le 總長的便利框；正式協定請用 proto_define）。

## 命名

新 efun 一律 `mmorpg_` 前綴：避免與 FluffOS efun（如 distance）
及 mudlib 自訂函式撞名，也讓 mudlib 一眼分清 driver 擴充。
CSharpMudOS 舊命名（move_to/get_xy/find_in_range…）語意已併入
上述 API，不沿用舊名，避免與 mudlib 慣用名衝突。

## efun API 清單（第一批）

| efun | 語意 |
|---|---|
| `mmorpg_reset()` | 清除全部地圖（測試/重開用） |
| `mmorpg_map_create(name,w,h[,cell])` | 建圖，已存在回 0 |
| `mmorpg_map_destroy(name)` | 刪圖 |
| `mmorpg_map_set_blocked(map,x,y,blocked)` | 設障礙格 |
| `mmorpg_map_blocked(map,x,y)` | 查障礙（界外回 1） |
| `mmorpg_entity_add(map,id,x,y[,kind])` | 註冊/移動 entity |
| `mmorpg_entity_remove(map,id)` | 移除 |
| `mmorpg_entity_move(map,id,x,y)` | 移動（更新索引） |
| `mmorpg_entity_pos(map,id)` | `({x,y,kind})` 或 0 |
| `mmorpg_entities_in_range(map,x,y,r[,kind])` | 半徑內 id，依距離排序 |
| `mmorpg_aoi(map,id,r)` | entity 視野內 id（不含自己） |
| `mmorpg_aoi_diff(old,new)` | enter/leave/stay mapping |
| `mmorpg_distance2(x1,y1,x2,y2)` | 平方距離 |
| `mmorpg_line_of_sight(map,x1,y1,x2,y2)` | 視線是否暢通 |
| `mmorpg_path(map,x1,y1,x2,y2[,diag])` | A* 路徑或 0 |
| `mmorpg_pack(fmt,…)` / `mmorpg_unpack(fmt,buf[,off])` | 二進位組/拆 |
| `mmorpg_xor(buf,key[,offset])` | XOR key stream |
| `mmorpg_crc32(buf)` / `mmorpg_checksum(buf[,algo])` | checksum |
| `mmorpg_frame(cmd,payload)` / `mmorpg_unframe(buf)` | 便利封包框 |
| `mmorpg_proto_define(name,config)` | 註冊協定定義（LPC 設定） |
| `mmorpg_proto_remove(name)` / `mmorpg_proto_list()` | 移除 / 列出協定 |
| `mmorpg_proto_encode(proto,cmd,body)` | 無狀態組包 |
| `mmorpg_proto_decode(proto,buf)` | 無狀態拆一包，回 ({packet,rest}) 或 0 |
| `mmorpg_session_create(proto[,state])` | 建 session，回 id |
| `mmorpg_session_feed(id,buf)` | 串流餵入，回完整封包陣列 |
| `mmorpg_session_encode(id,cmd,body)` | 依 session 狀態組包 |
| `mmorpg_session_state(id[,state])` | LPC session 狀態 get/set |
| `mmorpg_session_info(id)` | 統計/心跳資訊 mapping |
| `mmorpg_session_close(id)` | 關閉 session |
| `mmorpg_listen(port,proto,handler[,opts])` | 啟動二進位 listener，回 id |
| `mmorpg_listener_info/close(id)`、`mmorpg_listeners()` | listener 資訊/關閉/列出 |
| `mmorpg_connections([listener])` | 連線 id 陣列 |
| `mmorpg_conn_info(conn)` | 連線+session 統計 mapping |
| `mmorpg_conn_send(conn,cmd,body)` | encode 後回送（關閉回 -1） |
| `mmorpg_conn_send_raw(conn,buf)` | 原始 bytes 回送 |
| `mmorpg_conn_close(conn[,reason])` | 關閉連線（通知 on_disconnect） |
| `mmorpg_transport_poll()` | 手動驅動一輪 transport |
| `mmorpg_parse_yaml_file(path[,opts])` | YAML 檔 + Imports 遞迴合併（見資源章） |

## 跨平台

全部 managed C#、零平台 API；buffer 為 LPC 既有型別。
Android/iOS/WASM 宿主引用同一 Driver 即可開 server。

## Transport（二進位接入，2026-12-22 第三批）

通用 TCP transport，LPC 設定啟動、driver 原生執行熱路徑：

- `mmorpg_listen(port, proto, handler[, options])` 回 listener id；
  port 0 為 ephemeral（實際 port 查 `mmorpg_listener_info`）。
  options：`address`、`on_connect`/`on_packet`/`on_disconnect`/
  `on_error` 函式名、`idle_timeout_ms`、`max_connections`。
- accept 後 driver 自動建 protocol session，socket bytes 原生餵
  session feed，解出的封包派發到 handler 物件：封包表有 handler
  名且物件有該函式時呼叫它，否則呼叫 `on_packet`；
  簽名 `(conn, packet)`，packet 含 cmd/handler/fields/payload/raw
  外加 conn/listener/session/remote。
- `on_connect(conn, info)` 回 -1 拒絕連線（無 return 的 0 為接受）；
  `on_disconnect(conn, reason)` 恰好一次（closed_by_peer /
  idle_timeout / protocol_error / listener_closed / 自訂 reason），
  回呼時 session 尚可讀；`on_error(conn, message)` 收協定/傳輸錯誤。
- 回送 `mmorpg_conn_send(conn, cmd, fields或payload)` 原生 encode
  後寫 socket，回送出 byte 數；對已關閉連線回 -1 不丟錯（廣播
  迴圈含剛斷線者不中斷其餘交付）。`mmorpg_conn_send_raw`、
  `mmorpg_conn_close(conn[, reason])`、`mmorpg_conn_info`、
  `mmorpg_connections([listener])`、`mmorpg_listeners`、
  `mmorpg_listener_info/close`。
- idle/心跳：listener 的 `idle_timeout_ms` 由 driver 在 poll 時
  強制斷線；LPC 也可由 `mmorpg_conn_info` 的 idle_ms 與 session
  統計自行判斷。poll 由 event loop 每 iteration 驅動（與 telnet
  session、sockets package 共存、單執行緒確定性）；
  `mmorpg_transport_poll()` 可手動驅動（測試/自訂迴圈，同時 poll
  sockets package 讓 LPC loopback client 前進）。
- `mmorpg_reset()` 一併關閉全部 listener/connection。
- WebSocket/頁遊（2026-12-23）：`mmorpg_listen` options
  `transport: "ws"`（RFC6455 binary frame 承載同一協定串流）；
  `mmorpg_wsproxy_listen(port, routes)` 內建 roBrowser wsProxy
  形狀（路徑目標白名單、403 非白名單）；`mmorpg_http_listen
  (port, "/www")` 靜態服務。boot 預設 www :18080、ws :5999
  （`NEOLITH_WWW_PORT`/`NEOLITH_WS_PORT`，0 停用），
  `mudlib/www/` 為 HTML5 示範 client。詳見
  `docs/頁遊與roBrowser.md`。

## Login/Char/Map 骨架（LPC 層，mudlib/）

三伺服器全在 LPC：`adm/protocols.lpc` 以協定引擎設定表達 rAthena
風格封包表（login 0x0064/0x0069、char 0x0065/0x006b/0x0066/0x0071、
map 0x0072/0x0073/0x0078/0x0080/0x0085/0x0086/0x008c/0x008d）與
map link 的 cmd_xor_lcg 金鑰常數；`account_d` 管帳號/角色/auth
hand-off，`login_d`/`char_d`/`map_d` 為 handler daemon，map 端接
AOI/entity/path efun 做進場 spawn、移動廣播（含撞牆拒絕）、聊天
廣播、斷線 despawn。`adm/boot.lpc` 註冊協定、匯入資源並啟動三個 listener
（預設 16900/16121/15121），`config.mmorpg` + `adm/obj/master.lpc` 可直接
開機。端到端驗證 `tools/mmorpg_e2e.py`：Python binary client 走完
login→char→map，雙 client 驗 AOI spawn/move/chat/despawn。

## 骨架深化（2026-12-22 第四批）

通用引擎新增（driver 仍無遊戲邏輯）：

- **schema 重複陣列欄位**：mapping 形式
  `(["name":"chars","type":"array","count_type":"B","fields":({...})])`。
  count 模式三種：`count_type` B/H/I 自動寫/讀 count 前綴；
  `count` 取先前欄位（encode 不一致丟錯）；兩者皆無為
  rest-of-packet（須為同層最後欄位）。可巢狀（上限 16 層）、
  `max_count` 防護（預設 1000000）、截斷丟錯含欄位路徑。
  rest 模式應置於封包尾端，巢狀於有 count 的 record 內會吃掉
  後續紀錄 bytes。
- **地圖載入** `mmorpg_map_load(name, data[, options])` /
  `mmorpg_map_info(name)`：text 格子（每行一列，`blocked_chars`
  預設 `"#~"`）與 binary（`"MMAP"` + u16le w/h + 每格 1 byte，
  `blocked_values` 可選）；未給 format 自動判別。整張取代地圖
  （entities 預設清除，`keep_entities` 保留界內者），障礙進
  空間索引/A*/LOS。格式錯誤丟錯且不動既有地圖。
- **戰鬥批次** `mmorpg_combat_batch(attacks[, formula])`：公式
  參數全由 LPC 給（base/atk_factor/def_factor/variance_pct/
  crit_chance 百分比/crit_factor/min_damage/max_damage/seed），
  原生批次結算、同 target 依序扣 hp、xorshift64* 確定性
  （同 seed 跨平台同結果）。回傳 damage/crit/target_hp_after/dead。
- **Tick** `mmorpg_tick_register(name, interval_ms, object, function
  [, delay_ms])`（或 function pointer 形式）/`unregister`/`ticks`/
  `mmorpg_tick_poll()`：poll 驅動（LPC call_out 定期 poll，精度受
  poll 頻率限制）；同名重註冊取代、錯過 interval 跳過不爆發、
  handler destruct 靜默移除。`mmorpg_reset()` 一併清除。

骨架（LPC 層）深化：帳號/角色以 save_object 持久化至
`/data/accounts.o`（種子帳號僅首次建立，位置/hp/exp
更新即落地）；多角色（char list 重複記錄、創角 0x0067、
刪角 0x0068、選角 slot）；地圖由 `d/prontera/prontera.txt` 文字格子
載入；Poring NPC 巡邏 tick、被打（0x0089 攻擊/0x008a 結果，
戰鬥批次結算）、死亡 despawn + exp、5 秒重生。e2e 擴充：
創角→進圖→打怪致死→移動→重啟 driver→角色/位置保留→刪角，
`tools/mmorpg_e2e.py` 自動隔離備份既有存檔。

## 資源匯入引擎（2026-12-22 第五批，driver 通用解析）

資源復用橋：driver 做通用解析引擎，欄位對照與語意由 LPC 設定，
任何遊戲的既有資料（rAthena db/npc/map 或其他）都不需要把專屬
schema 寫死進 driver。全部原生解析、無逐字元 LPC 回呼，數 MB
資料庫秒級內完成（實測 rAthena `db/re/mob_db.yml` 2.3MB/120900 行
約 0.7 秒，Body 2675 筆；`db/`+`db/re/` 全部 97 個 YAML 約 4 秒
全數解析成功）。文字輸入 string/buffer 皆可，UTF-8 解碼；格式
錯誤丟錯並附 1-based 行號；未知 option key 丟錯（防 LPC 筆誤）。

- **表格** `mmorpg_parse_table(data[, options])`：CSV/TSV。options：
  `delimiter`（單字元，預設 `","`，`"\t"` 為 TSV）、`header`
  （首列欄位名）、`columns`（陣列：字串名，或
  `(["name":, "type":"int|float|bool|string"])`；mapping 省略
  `name` 時取 header 名，可 header 供名、LPC 供型別）、`comment`
  （行首前綴字串，可多字元如舊 rAthena txt db 的 `"//"`）、`skip`
  （先跳過 N 個實體行）、`trim`（預設 1）、`nested_delimiters`（開/關配對字串如 `"{}"`
  或 `"{}[]"`：未引號欄位在巢狀深度 >0 時分隔符與換行不切欄，
  使 auriga/舊 txt item_db 的 `{ bonus bStr,1; }` script 欄保持
  一欄；配對巢狀、引號內括號不計深度、未配對/未閉合丟錯含行號；
  括號本身保留在欄位文字中）。有 header/columns 回
  array of mappings（型別轉換：空欄位 int/bool 回 0、float 回
  0.0；bool 接受 true/false/yes/no/1/0；int 接受 0x），否則回
  array of arrays（字串）。雙引號欄位支援含分隔符、`""` 跳脫與
  引號內換行。欄位數不符丟錯含行號，欄位名重複丟錯。
- **YAML 子集** `mmorpg_parse_yaml(data[, options])`：夠解析
  rAthena db YAML（Header/Body/Footer、Body 為 list of mappings、
  巢狀 Drops/Modes）。支援縮排 mapping/list、`- ` item 接 mapping
  首鍵、block sequence 與父 key 同縮排、scalar 型別推斷（int 含
  0x、float、true/false、null/~→0、引號字串、plain 字串；**前導
  零多位數字如 `Ai: 01` 保持字串**，不遺失書寫形式）、`#` 註解
  （引號內不算）、block scalar `|`/`>`（含 +/- chomping，rAthena
  `Script:` 用）、flow `[a, b]`/`{k: v}`、文件標記 `---`/`...`。
  options：`max_depth`（預設 100）。不支援 anchor/alias/tag、
  多文件、tab 縮排、plain scalar 跨行折行（皆明確丟錯）；重複
  key 後者勝；yes/no/on/off 不作 bool（YAML 1.2 core）。
- **key-value/INI** `mmorpg_parse_kv(data[, options])`：options：
  `separator`（預設 `"="`，可 `":"`，只切第一個）、`comment`
  （行首前綴；預設 `#` 與 `;` 皆可，`""` 停用）、`sections`
  （預設 1，`[section]` 巢狀 mapping，重複 section 合併）、
  `trim`（預設 1）。值做同 YAML 的 scalar 型別推斷；重複 key
  後者勝；無 separator 的行丟錯含行號。
- **二進位格子地圖** `mmorpg_parse_grid(data[, options])` 回
  `(["width":, "height":, "blocked": 數量, "cells": type bytes
  buffer])` 不建地圖，供 LPC 檢查；`mmorpg_map_load` 新增
  `format:"grid"` 用同一組 options 直接建圖。options：
  `header_bytes`（cell 資料起始 offset，預設緊接尺寸欄位之後）、
  `width_offset`/`height_offset`（預設 0/4）、`dim_type`
  （`"u16le"|"u32le"|"u16be"|"u32be"`，預設 u32le）、`cell_bytes`
  （每格 byte 數，預設 1）、`type_offset`（格內 type byte 偏移，
  預設 0）、`blocked_values`（預設 `({1})`）、`flip_y`。LPC 給
  layout 即可對應 GAT 類格式（magic + u32le 寬高 + 20-byte cell），
  driver 不寫死 RO。長度須與 header + 寬×高×cell_bytes 恰好相等，
  尺寸為零/不符丟錯；`cells` 為地圖座標（flip 後）row-major。

## 資源復用 + ES2 基底（2026-12-22 第六批，LPC 層）

過渡策略（使用者定調）：仿 rAthena 玩法時，rAthena 十幾年積累的
db/npc/map 資源必須能直接匯入，這是新使用者嘗試的第一選擇；
不能要人放棄既有資源、還要重新適應 LPC 才開始。資源復用是過渡
橋：先匯入跑起來，再逐步把內容改寫成 LPC 原生（daemon/feature/
cmds 傳統）。driver 維持通用（只做解析引擎），欄位對照與語意
全在 LPC 設定；ES2 只學架構、不搬內容。

### ES2 架構對照（mudlib/）

| ES2 | 本專案 | 說明 |
|---|---|---|
| `adm/daemons/`（logind/chard/combatd…） | `adm/daemons/` account_d/login_d/char_d/map_d + resource_d/item_d/mob_d/skill_d/npc_d | 三伺服器 + 資源 daemon |
| `adm/obj/master` | `adm/obj/master.lpc` | epilog 啟動 boot |
| `adm/simul_efun` | （driver efun + `include/mmorpg.h` 路徑 define） | 不另設 simul_efun |
| `feature/`（attack/damage/skill/equip/save…） | `feature/` combat/inventory/skill mixin | 可 inherit，狀態與規則分離 |
| `std/`（char/room/item/equip/skill） | `std/` char/mob/item/room 基底 | char/mob 繼承 feature mixin |
| `cmds/`（std/usr/wiz/adm） | `cmds/README.md` 對照表 | 封包式：封包表（adm/protocols.lpc）即指令表，handler 在 daemon |
| `clone/obj` | `clone/` player/mob | map_d 每連線/每怪 clone |
| `d/` 區域 | `d/prontera/`（地圖格子 + 區域說明） | NPC/warp/shop/spawn 是資料（data/npc_sample.txt） |
| `include/` | `include/mmorpg.h` | daemon 路徑 define |

舊扁平路徑（`/map_d` 等）已同步遷移，boot/config/e2e 全數
更新，無相容 shim（骨架階段，外部使用者尚無）。

### 支援資源與 LPC 設定方式

`resource_d` 是匯入協調者：路徑全是 LPC 設定
（`set_path(kind, path)`），預設指向 `data/` 小樣本；把路徑改指
複製進 mudlib 的真 rAthena `db/`+`npc/` 樹即可匯入全量，daemon
不改。開機 log 一行彙總筆數：
`[resource] items=10 mobs=2 skills=5 quests=3 warps=3 shops=2 spawns=3 scripts=2`
（樣本實測；真 mob_db.yml 2675 筆已由引擎層驗證全解析）。

**覆寫分層（auriga pre/addon/import 形狀借鑒）**：每資源 kind 可設
三層路徑清單 `resource_d->set_overlay(kind, "pre"|"main"|"addon",
path|({paths}))`，`load_all` 依 pre → 主檔 → addon 載入，同 id
後層覆寫、addon 可新增；預設 pre/addon 皆空，行為不變。戰鬥/經濟
旋鈕同形：`mudlib/conf/import/battle_conf.txt` 差分檔（`key: value`）
覆寫 `battle_config` 預設，檔案不存在不報錯，優先序
`@battle` 執行期 > 差分 > 預設。範例檔預設不啟用
（`data/item_db_{pre,addon}_sample.yml`、
`conf/import/battle_conf_sample.txt`），說明見
`mudlib/conf/README.md`；新手文件 `docs/第一次開服.md`、
全部預設值 `tools/dump_defaults.py`、daemon API 索引
`docs/daemon公開API索引.md`（`tools/gen_daemon_api_index.py` 產生）。


- **item_db**（item_d）：YAML Header/Body/Footer（Id/AegisName/Name/
  Type/SubType/Buy/Sell/Weight/Attack/Defense/Range/Slots/Script），
  預設值依 rAthena（Sell=Buy/2、Buy=Sell*2）；舊 txt CSV 亦可
  （`mmorpg_parse_table` columns 設定，`//` 註解）。Script 原文保留、
  不執行。
- **mob_db**（mob_d）：Id/AegisName/Name/Level/Hp/Sp/BaseExp/JobExp/
  Attack/Attack2/Defense/MagicDefense/六圍/Size/Race/Element/
  WalkSpeed/Drops[{Item,Rate}]/MvpDrops，Rate 為萬分比（rAthena 語意）。
- **skill_db**（skill_d）：Id/Name/Description/MaxLevel/Type/
  TargetType/SpCost（scalar 或 per-level list 取首值，raw 全保留）。
- **npc script 子集**（npc_d）：tab 分隔 header 行——`warp`
  （傳送點表）、`shop`（物品:價格清單，-1 以 item_db Buy 解析）、
  `monster`（spawn 表：座標/數量/延遲）、`script`（名稱/座標/
  sprite + body 原文存檔、`supported=0`）。未知型別（duplicate/
  function/mapflag…）計數跳過、不中斷載入，真 npc 樹 best-effort。
- **map**：文字格子（d/prontera）與 GAT 類二進位（`mmorpg_map_load`
  format `"grid"`，layout 全 LPC 設定）。

樣本（`data/`，手寫小樣本、欄位照真格式、數值取真值少量）：
item_db_sample.yml 8 筆（紅藥水 501、Jellopy 909、短劍 1201…）+
item_db_sample.txt 2 筆、mob_db_sample.yml 2 筆（Poring 1002
Hp55/BaseExp150/Drops Jellopy 7000、Scorpion 1001）、
skill_db_sample.yml 4 筆（NV_BASIC/SM_SWORD…）、npc_sample.txt
（prontera warp×2/shop×2/script×1/monster×2；reference clone 無
npc/ 目錄，依 rAthena 通行格式手寫並註明）。整包 rAthena 資源
不進 repo。

### 接上遊戲流程

Poring 不再硬編碼：spawn 表（npc_sample）+ mob_db 列生成 clone/mob
物件（hp55/def2），打死得 BaseExp150/JobExp40、掉落依 Rate 以
確定性 seed 擲骰（萬分比）進 feature/inventory 背包，0x008b 獎勵
封包回報經驗/掉落/背包數量，經驗與背包隨角色存檔持久化。
shop 以 0x0090/0x0091 查詢庫存與解析後價格；warp 以 0x0092/0x0093
查詢傳送點表（實際傳送與交易見第七批）。玩家為 clone/player 物件
（std/char + combat/inventory/skill mixin）。e2e 擴充驗證：資源
載入 log 筆數、hp55、經驗/掉落、shop/warp 查詢、重啟後經驗與
背包保留（第二次擊殺 total 300、Jellopy x2），既有創角/刪角/
AOI/聊天流程不退步。自帶測試新增 `mudlib/tests/mmorpg_resource.lpc`。

## Imports 遞迴 + 全量匯入 + 多地圖/warp + shop 交易（2026-12-22 第七批）

### YAML Imports 遞迴（driver 通用引擎）

`mmorpg_parse_yaml_file(path[, options])`：讀 mudlib 內 YAML 檔並遞迴
跟隨 import 清單合併回傳（`report:1` 時回
`(["doc":, "files": 已載入路徑, "skipped": 跳過路徑])`）。遊戲差異
全是 LPC options，driver 不知 schema：

| option | 語意（預設） |
|---|---|
| `imports` | 是否跟隨（1；0 只解析單檔） |
| `import_keys` | import 清單的 key 路徑（`({"Footer","Imports"})`；找不到時退回頂層最後一個 key） |
| `path_key` / `mode_key` | entry 內的路徑/模式 key（`"Path"`/`"Mode"`；entry 也可為純字串路徑） |
| `modes` | 接受的 Mode 值陣列；有 Mode 但不在清單者跳過，無 Mode 者恆接受（rAthena：`({"Renewal"})`）。未給 = 全接受 |
| `base` | 相對路徑基準：`"root"`（預設，對 `root` 解析）或 `"file"`（對匯入檔目錄）；`/` 開頭恆為 mudlib 絕對路徑 |
| `root` | root 基準的 mudlib 目錄（`"/"`；資源樹掛 `/rathena` 時給 `"/rathena"`，樹內 `db/re/...` 路徑即在掛載點內解析） |
| `merge` | `"append"`（預設：mapping 深合併、array 串接且自身列在前/import 依序在後、scalar 以 import 為準）、`"override"`（array 取代）、`"keep"`（自身優先、只補缺 key） |
| `max_import_depth` | 匯入鏈深度上限（16），超限丟錯 |
| `dedupe` | 已由其他分支載入的檔跳過（1；菱形 import 不重複合併） |
| `missing` | import 檔不存在：`"error"`（預設）或 `"skip"`（rAthena 可選的 `db/import/*.yml` 需 skip） |
| `max_depth` | YAML 巢狀上限，同 `mmorpg_parse_yaml` |

循環 import 丟錯並列出鏈；路徑 sandbox 於 mudlib（`..` 不可逃逸）、
每檔過 master `valid_read`。append 串接順序使後載入的檔在 LPC 以 id
建索引時覆蓋先前同 id 列，與 rAthena 語意一致（`db/import` 最後載入
覆蓋官方資料）。合併後的 doc 保留（串接的）import 清單本身，LPC
忽略即可。

LPC 層：`resource_d->parse_db_yaml_file(path)` 以 rAthena 設定呼叫
（Footer/Imports、Path/Mode、`set_mode()` 預設 `"Renewal"`、
`set_root()` 掛載點、append、missing skip）；item/mob/skill daemon
的 `load_yaml` 全改走它。normalize 後只保留正規化欄位、不再保留
整列 raw（全量匯入記憶體）；skill 的 sp_cost 改讀真 db 的
`Requires.SpCost` per-level 清單首值。

### 真 rAthena db 全量匯入實測

`tools/rathena_import.py [--rathena DIR] [--mode Renewal]`：建暫存
overlay mudlib（symlink 本 repo mudlib + rAthena 樹掛 `/rathena`，
不複製進 repo），以 `mudlib/adm/import_check.lpc` 載入
`db/item_db.yml`/`db/mob_db.yml`/`db/skill_db.yml` 全 Imports 鏈，
計時並抽查。reference 樹實測（2026-12-22）：

| db | 筆數 | 載入時間 |
|---|---|---|
| item_db（usable 6415 + equip 12982 + etc 9959，5 檔） | 29356 | 3.95s |
| mob_db | 2675 | 1.21s |
| skill_db | 1635 | 0.22s |

抽查全真：item 501 Red_Potion Buy10/Sell5（Buy/2 預設）、Jellopy
id 909、PORING Hp55/BaseExp150/Drops 8 筆（首筆 Jellopy Rate7000）、
NV_BASIC MaxLevel9、SM_BASH MaxLevel10/SpCost8。item 約 10MB YAML
含 LPC normalize 29k 筆 3.95s，與 mob 解析速率成比例，無病態效能
問題；大 mapping 回 LPC 後 daemon 只留正規化索引。

### 多地圖 + warp 傳送

`map_d` 地圖註冊表（`map_files`：prontera + 新增
`d/prt_fild08/` 100x100 文字格子），每圖載入空間索引並依 npc spawn
表生成怪物（field 兩隻 Poring）。玩家/怪物狀態都帶 map，AOI/
廣播/巡邏/戰鬥/斷線存檔全依所在圖。warp 由 npc warp 表驅動
（`npc_d->warp_at`：span 為觸發半徑）：走進 warp 格（on_move 後
檢查）或封包 `0x0094`（具名、須站在觸發區內）觸發；傳送時舊圖
AOI despawn（reason 2，不送本人）、新圖 spawn 視野內 entity 並
廣播自身、`0x0095` 回報新圖/座標/ok，地圖+位置即時持久化、
重啟保留（進場依存檔地圖，未載入地圖或障礙格退回 prontera 出生
點）。warp 到未載入地圖（如 prt_north→prt_fild01）拒絕並回 ok=0，
位置不變。e2e 驗證雙向傳送、field spawn、重啟後在 field 進場。

### shop 交易

封包（LPC 設定於 protocols.lpc）：`0x0096` 買 / `0x0097` 賣
（shop 名、item_id、count），`0x0098` 結果（ok/code/item_id/背包
數量/zeny；code 0 成功、1 此店不賣、2 zeny 不足、3 背包滿、
4 持有不足、5 未知商店/物品）。買價為 npc shop 行價格（-1 以
item_db Buy 解析）、賣價 item_db Sell；zeny 在 std/char（種子
1000、舊存檔缺欄位補 1000）、背包容量 feature/inventory
（100 格 distinct stack、新 stack 需空格）；交易成功即持久化。
e2e 驗證買賣、餘額不足/不賣/持有不足/未知商店拒絕、重啟後
zeny 與背包保留。

## npc script 執行（2026-12-22 第八批）

### 架構決策：原生通用引擎 + LPC 指令語意

script body 執行拆成兩半，沿用全專案原則（通用機制原生下沉、遊戲
差異 LPC 設定、driver 不綁單一 MMORPG）：

- **driver 通用腳本引擎**（`Efuns/ScriptEfuns.cs`）：詞法/語法解析、
  AST→bytecode 編譯、VM（value stack + call frames）、變數作用域、
  控制流、函式呼叫分派。大量 script 載入是解析熱點，所以原生；
  對話執行本身雖非熱路徑，VM 與 parser 共用同一套語意定義，
  不必在 LPC 再維護一份直譯器。
- **LPC 指令 handler**（`adm/daemons/script_d.lpc`）：mes/next/menu/
  getitem/warp/heal/jobchange 等指令的*意思*全在 LPC；driver 程式碼
  沒有任何遊戲指令名或變數名。換遊戲 = 換 handler + 變數前綴對映，
  不動 driver。

對話是協程形狀：handler 回 `([ "suspend": 1 ])` 時 VM 停在表達式
中間（frames/value stack/.@ 區域變數全保留在 session），玩家回應後
`mmorpg_script_resume(session, value)` 繼續，value 成為該指令呼叫的
回傳值。`menu`/`input` 是語言原語（resume 時跳 label / 賦值），但仍
分派給 handler 由 LPC 決定怎麼問玩家。斷線由 map_d 呼叫
`script_d->disconnect()` 清掉 session。

### 引擎 API（mmorpg_ 前綴）

| efun | 說明 |
|---|---|
| `mmorpg_script_parse(source)` | 只解析不註冊：`([ ok, error, line, labels, commands, instructions ])`，壞 source 不丟錯，供整棵 npc 樹解析率調查 |
| `mmorpg_script_compile(source[, ([ "name": ])])` | 編譯回 id；具名者可被其他 script `callfunc`；解析錯誤丟錯含行號 |
| `mmorpg_script_info(id)` / `mmorpg_script_list()` | labels/commands/指令數 |
| `mmorpg_script_run(id, handler, context)` | 執行到 suspend/end/error，回 `([ status, session, prompt, value, error ])` |
| `mmorpg_script_resume(session, value)` | 繼續 suspended session（menu 給 1-based 選擇、input 給輸入值、其他成為指令回傳值） |
| `mmorpg_script_close(session)` / `mmorpg_script_sessions()` | 清理（斷線）/ 列出 |

context 全是 LPC 設定：`vars`（store 名→mapping，就地修改、持久化
歸 LPC）、`prefixes`（變數前綴→store，最長前綴優先；`"scope"` 是
引擎保留的 per-call-frame store）、`constants`（裸名常數唯讀穿透）、
`data`（原樣交給 handler）、`handler_fn`、`entry`（起始 label，
如 `"OnInit"`）、`args`（getarg）、`max_steps`（每段指令預算，
預設 100000，擋無限迴圈）。

handler 介面：`handler->script_command(session, name, args, data)`
回傳純值，或 mapping：`suspend`（+`prompt`）、`end`（+`value`）、
`error`（訊息）、`value`（包裝回傳值）。

### 支援語法

變數（前綴 `.@ . @ # ## $ $@ '` 與 `$` 字串後綴，語意由 LPC
prefixes 對映）、字串/數字（hex/float）/陣列、運算子（算術/比較/
邏輯短路/位元/位移/三元/複合賦值/`++`/`--`）、字串串接（`+`）、
`if/else`、`while`、`do-while`、`for`、`switch/case/default`
（fallthrough）、`break/continue`、`goto`/label、`return`、
`set`、`setarray`（含 `{...}` literal）、`deletearray`、
`cleararray`、`copyarray`、`getarraysize`、`getarg/getargcount`、
`callsub`（label 或字串）、`callfunc`（具名 script）、`getd/setd`、
`menu`（含 `-` fallthrough）、`input`、註解（`//`、`/* */`）、
指令兩種形狀（`mes "x";` 與 `select("a:b")`）。

未支援語法（解析會報行號）：`function` 定義區塊（function 型 NPC
以具名 script 載入、callfunc 呼叫）、前處理器指令、陣列以外的
複合型別、動態 label（`goto` 只接受靜態 label）。

### LPC 指令子集（script_d）

已實作：`mes next close close2 menu select input end`、
`getitem delitem countitem checkweight`、`warp`、`heal itemheal
percentheal`、`jobchange`、`getexp`、`rand`、`strcharinfo`
（0 名稱/3 地圖）、`getcharid`（0 char/3 account）、`getitemname`、
`announce dispbottom npctalk`（聊天封包）、`sleep sleep2`
（call_out 喚醒 resume）、`emotion cutin specialeffect*`（視覺
no-op，骨架 client 無特效），以及第九批的任務/事件指令
（setquest 等、`initnpctimer` 等，見下章）。未知指令回 error
明確失敗，不靜默吞掉；載入時 script_d 會 log 每支 script 用到
的未支援指令。

變數作用域（LPC 對映）：`.@` frame 區域、`.` per-NPC（script_d
存檔）、`@` char 暫存、裸名 char 永久（account_d 角色紀錄
`script_vars`）、`#`/`##` account 永久（帳號紀錄）、`$@` 全域暫存、
`$` 全域永久（script_d 存檔）、`'` instance（per-dialogue）。
`Zeny/Hp/MaxHp/BaseLevel/Class/BaseExp/JobExp` 每段執行前後與
player 物件同步，所以 `set Zeny, Zeny-100;` 與 getitem/商店共用
同一餘額。對話封包全 LPC 設定（protocols.lpc 0x0099–0x009f：
talk/mes/prompt/response/end/status/input）。

### 解析通過率實測

reference clone 無 `npc/` 目錄（與 db 不同），無法拿真 npc 樹量測；
改以手寫 rAthena 形狀樣本量測，並提供工具讓使用者量自己的樹：
`tools/npc_script_parse.py [npc檔或目錄...]`（抽 script/function
body、逐支 parse、交叉比對 handler 支援指令、報告未支援清單）。
預設樣本（`data/script_samples/` 任務/轉職/陣列/callfunc/input/
OnInit/未支援指令 + npc_sample 的 Guide/Quest Guide）實測：
**8/8 解析通過**，未支援指令僅樣本刻意放入的
`getskilllv/openstorage`。這是手寫樣本
的數字，不代表真 rAthena npc 樹；真樹量測等使用者指路徑跑工具。

e2e 驗證：與 Guide 對話 mes→next→menu→getitem（狀態封包確認
背包 x3）→close→end；第二次對話 visit 計數遞增；重啟 driver 後
visit #3 且藥水已領取（char 變數持久化）。

## 地面掉落/拾取 + 技能施放 + 任務系統 + NPC 事件（2026-12-22 第九批）

四項全在 LPC 層（driver 零改動）：通用機制沿用既有原生引擎
（空間/AOI、戰鬥批次、script VM、YAML Imports），遊戲差異全是
LPC 設定與 daemon 規則。

### 地面掉落 / 拾取

擊殺掉落依 mob_db Drops Rate 擲骰後，預設 `ground` 模式在死亡格
生成地面物品 entity（clone/item、空間 kind 3）：AOI 內玩家收
spawn 封包（0x00a1）、晚到者進場/warp 補送、拾取（0x00a0）或
逾時（`drop_ttl_sec` 預設 60）despawn（0x00a2 reason 0/1）。
拾取結果 0x00a3 code：0 成功、1 已消失、2 太遠
（`pickup_range` 預設 Chebyshev 2）、3 背包滿、4 擊殺者保護期
（`drop_protect_sec` 預設 10 秒，期內只有擊殺者可拾）。
競爭是先到先得：拾取先刪除 ground entry 再入包，第二個拾取
同 id 必得 code 1。ground id 開機內不重用，舊封包不會誤拾新物。
`drop_mode` 可切 `bag`（掉落直入背包、0x008b 帶物品欄位）——
模式與三個參數都是 map_d 的 LPC 設定。e2e 雙 client 競爭拾取：
保護期內他人 code 4、擊殺者拾取成功雙方收 despawn、他人再試
code 1。

### 技能施放

定義與數字全來自匯入的 skill_db（skill_d 正規化：Range -1 →
melee 5、CastTime+FixedCastTime、Cooldown、AfterCastActDelay、
Requires.SpCost per-level 首值）；技能「做什麼」是 skill_d 的
LPC 設定（`skill_effects`：SM_BASH=damage、AL_HEAL=heal，未對映
的 Attack 技能預設 damage、其餘 none 拒絕）。封包：0x00a4 技能
列表請求 / 0x00a5 列表（id/等級/SP/射程/詠唱/冷卻/TargetType
碼）、0x00a6 施放、0x00a7 結果（code 0 成功、1 未知/未學/等級、
2 SP 不足、3 冷卻中附剩餘 ms、4 目標無效、5 超出射程、6 施放
中、7 不支援的效果/目標型別）、0x00a8 HP/SP 狀態（進場與施放
後）。SP 與冷卻在施放開始時扣除/起算（有效冷卻 =
max(Cooldown, AfterCastActDelay)，call_out 精確到期、剩餘 ms
秒粒度回報）；詠唱時間 >0 經 call_out 延遲結算並重驗目標。
傷害走原生 `mmorpg_combat_batch`（公式參數 map_d LPC 設定：
攻擊力 ×(120+10×等級)%），治療量 base+per_level×等級亦然。
存活的怪會反擊一次（同戰鬥批次、mob_db Attack；玩家 hp 下限
1，死亡未建模）。已學技能/SP 隨角色持久化；無存檔技能者給
skill_d 預設集（NV_BASIC/SM_BASH/AL_HEAL，技能樹匯入未做）。
e2e：Bash 詠唱→傷害+反擊→冷卻拒絕、Heal 補滿→after-cast delay
→SP 不足拒絕、重啟後 SP/技能保留。

### 任務系統

`quest_d`（adm/daemons/）匯入 quest_db YAML（resource_d 路徑
設定、Footer Imports 遞迴同其他 db；真樹指
`set_path("quest_db", "/rathena/db/quest_db.yml")` 即可；
reference 樹實測全量 4821 筆約 0.36 秒，`tools/rathena_import.py`
已含 quest_db 抽查）。
欄位對映 LPC 設定：Id/Title/TimeLimit/Targets[{Mob,Count,Race,
Size,Element,MinLevel,MaxLevel,Location}]（Mob 為 mob aegis；
無 Mob 時以 Race/Size/Element/等級過濾；Count 0 的 target 依
rAthena 跳過）/Drops[{Mob,Item,Count,Rate}]（匯入保留，任務
掉落擲骰未做）。`Rewards{BaseExp,JobExp,Zeny,Items}` 是 LPC
擴充欄位（rAthena quest_db 無獎勵欄位——獎勵由 npc script 在
completequest 後以 getitem/getexp/set Zeny 發放，本專案同；
Rewards 只供任務列表封包顯示）。樣本 `data/quest_db_sample.yml`
3 筆：7001 Poring Trouble（打 PORING x2、獎勵 2 紅藥水/300exp/
200z）、7002 Scorpion Menace（Location 過濾 + TimeLimit + Drops）、
7003 Plant Patrol（Race 過濾 + MinLevel 多 target）。

狀態在 feature/quest mixin（per-char mapping、隨角色存檔持久化），
規則在 quest_d：script 指令 `setquest`（未知/已接/已完成回 0
不重置）、`checkquest`（rAthena 語意 -1 未接或逾時 / 0 進行中 /
1 目標達成 / 2 已完成；第二參數 PLAYTIME/HUNTING 接受但回綜合
狀態）、`completequest`（標記完成，目標未達亦標記——script 先
checkquest==1 才發獎，同 rAthena）、`erasequest`、
`changequest old,new`（原子：新任務未知/已接則舊任務不動），
外加擴充 `questprogress/questgoal`。擊殺計數由 map_d `kill_mob`
hook 推進（目標過濾含 Location、計數封頂、逾時任務自動清除）。
封包：0x00a9 列表請求 / 0x00aa 列表 / 0x00ab 單筆更新推送
（接取/計數推進/完成/刪除時）；record 含 quest_id/state
（0 進行、1 達成、2 完成、3 已刪除）/progress/goal（跨 target
加總）/title/target_mob/reward_exp/reward_zeny。範例 NPC Quest
Guide（npc_sample，prontera 48,58）完整走接任務→計數→完成領獎。
e2e：接 7001→打 Poring 計數 1/2→重啟保留→第二隻達成→領獎
（藥水 x2、zeny +200）→重啟後仍為完成狀態。

### NPC 事件

事件 label 走同一 script 引擎 + handler（entry label 執行，
變數作用域與對話相同）：

- `OnInit`：compile_all 後每支有此 label 的 script 執行一次
  （無玩家 context）。
- `OnTimer<ms>`：`initnpctimer`/`startnpctimer` 啟動時間軸，
  每個 label 在啟動後 ms 觸發一次；script 在最後 label 再呼叫
  `initnpctimer` 即循環（rAthena 形狀）。`stopnpctimer` 停止；
  重啟以 generation 使舊 call_out 失效。
- `OnTouch`：map_d 移動/進場/warp 落點檢查，同圖 script NPC
  在 `touch_radius`（預設 Chebyshev 3，script_d LPC 設定）內
  觸發，per-char 冷卻 `touch_cooldown`（預設 10 秒）防連發；
  帶玩家 context（mes 送對話封包）。
- `OnPCLogin`：進場時對所有有此 label 的 script 執行（帶玩家
  context）。

無玩家 context（OnInit/OnTimer）：mes 寫 log、announce/npctalk
廣播 NPC 所在圖聊天封包、對話等待（next/menu/input/sleep）為
no-op、玩家指令（getitem/quest/warp…）明確 error；事件不
suspend，殘留 session 關閉並 log。Quest Guide 範例四事件全用：
OnInit 設 .greeting$ 並啟動 timer、OnTimer2000 廣播
`[Crier] Quest Guide tick N` 並 re-arm、OnTouch 問候玩家、
OnPCLogin 計數；NPC 變數持久化，對話第一段回報
init/ticks/logins/touches 計數供驗證。e2e 斷言：greeting 文字、
Crier 廣播實際收到、touch 問候 + 冷卻內不重發、計數跨三次
開機遞增。

### 誠實未支援（本批後）

- 技能：SplashArea 匯入但未結算（單體 only）；Ground/Trap 目標
  拒絕（code 7）；技能樹（skill_tree_db）未匯入，預設技能集
  是 LPC 設定；玩家死亡/復活未建模（hp 下限 1）。
- 任務：quest Drops 任務物品掉落未擲骰；checkquest mode
  （PLAYTIME/HUNTING）不分開回報；progress 為跨 target 加總，
  封包不含 per-target 明細。
- 事件：OnTouch 只在移動/進場/warp 時檢查（站著不動、NPC
  巡邏靠近不觸發）；OnTimer 精度受 call_out 排程；addtimer/
  OnClock/OnMinute 等其他事件未做。
- item Script 仍不執行；對話/shop 不要求站在 NPC 旁；
  `close`/`close2` 行為相同；warp 落點在另一 warp 區不連鎖。
- 指令集仍是常用子集，`getmapxy` 等需變數參照指令未做；
  真 rAthena npc 樹解析率未量（reference 無 npc/ 目錄）。

## 下一批

item Script 執行（使用物品流程接 handler）、技能樹匯入與
SplashArea/Ground 技能、任務 Drops 擲骰、帳號密碼雜湊與 db
後端選項、整包加密型協定 scope 擴充、tick 接入 event loop；
之後完整 RO 玩法與 APK。

## item Script + 技能樹/範圍地面技能 + 任務 Drops（2026-12-22 第十批）

driver 零改動，四項全在 LPC 層。

### item Script 執行與裝備

- 使用物品封包 0x00ac/0x00ad：map_d 查 item_d 定義與背包，
  `script_d->run_item_script` 執行 item_db `Script` 欄位（同一
  script 引擎 + handler），成功才扣 1 個消耗品，失敗不吃道具；
  Hp/Sp/Zeny/Class 經 sync_in/sync_out 同步並持久化。
- 指令補齊：`itemheal hp,sp`、`percentheal hp%,sp%` 雙參數、
  `sc_start/sc_end`（LPC 設定對映表 25 個常見 SC 到
  attack/defense/max_hp flat 加成 + 到期記錄，未知 SC 明確
  error）、`skilleffect` 視覺 no-op。順修 heal/percentheal/
  jobchange 未同步 script vars 被 sync_out 回捲的既有 bug。
- 裝備封包 0x00ae/0x00af：slot 由 item_d 依 `Locations` 優先序
  或 Type/SubType 推導（Weapon→Right_Hand、Armor→Armor、
  Shield→Left_Hand、Ammo→Ammo）；裝備中道具仍計在背包（仿
  rAthena equip flag），同 slot 換裝回報 replaced；狀態存
  char record `equipment`/`status_effects`（舊存檔缺欄位給
  預設、過期 lazy prune）。`query_equip_bonus` 彙總裝備
  Attack/Defense + 未過期 sc_start 加成，map_d 戰鬥公式
  （普攻/技能/怪反擊的 atk/def）全走 effective_attack/defense。

### 技能樹匯入與配點

- `skill_tree_db`（真檔名 `db/skill_tree.yml`）經 resource_d
  路徑設定匯入 skill_d：Job/Inherit/Exclude/Tree[Name/MaxLevel/
  BaseLevel/JobLevel/Requires]，同 Job 後列逐技能覆蓋、
  MaxLevel 0 移除（Imports override 可疊）。真檔全量：
  **1,424 entries / 175 jobs，0.07 秒**（tools/rathena_import.py
  failures=0；item 29,356 / mob 2,675 / skill 1,635 /
  quest 4,821 同批重驗）。
- 配點封包 0x00b0/0x00b1：`validate_learn` 驗證樹成員/前置/
  base/job level gate/樹 MaxLevel/點數（錯誤碼 1–6），
  feature/skill `learn_skill_point` 記錄一級，map_d 扣點；
  skill_points 存 char record（舊存檔預設 10，骨架值）。
  職業 id→樹名對映是 map_d LPC 設定。

### SplashArea / Ground 技能結算

- skill_d 分類 `query_target_kind`（passive/single/splash/
  ground/trap/self）與 `query_splash_range`（SplashArea 逐級
  `Area` 鍵）、`duration_ms`。範例 SM_MAGNUM（Self splash）、
  AL_PNEUMA（Ground）。
- map_d `damage_area`：中心半徑（Chebyshev）內活怪一次
  `mmorpg_combat_batch` 結算，逐隻廣播、擊殺走既有獎勵/任務
  hook、只有主目標存活才反擊；單體技能是 radius 0 特例。
- Ground：0x00a6 的 x/y 落點驗證（blocked/射程），建立
  ground zone（半徑/效果/到期），npc_tick 驅動：damage zone
  對站內怪結算、protective zone（Pneuma 類）佔格至到期；
  施放者離線 zone 仍到期。amount 回報半徑。

### 任務 Drops

- quest_d `on_kill_drops(player, mob_aegis)`：進行中未過期
  任務的 Drops 依 Rate（萬分比）擲骰（自有 LCG seed 可設定，
  不干擾 mob drop 序列），Count 為持有上限不超發（同次多
  任務同物品亦計入），Mob 大小寫不敏感、空 Mob 全配。
  map_d 擊殺 hook 發放進背包 + 0x008b 通知 + 持久化。
  範例 7001 Drops Blue_Potion Rate 10000（骨架確定性）。

### e2e 與誠實未支援

e2e 新增：quest drop 取得 Blue Potion（第二隻達上限不重發）、
技能樹配點（前置拒絕→Bash 5→Magnum、非本職樹拒絕）、買劍
裝備/卸下加成、Blue/Red Potion item Script、Magnum 同時打
兩隻 Poring、Pneuma ground zone + blocked 落點拒絕、重啟後
已學技能/點數/穿戴裝備保留。連跑兩次全過。

未支援：EquipScript/UnEquipScript 只保留原文未執行、`bonus`
類指令未做；SC 加成為近似映射（非 rAthena 精確公式）、表外
SC 會 error、無到期主動通知；裝備不查職業/等級限制、一物
一 slot（無雙持）；Trap 技能仍拒絕；ground zone 無視覺封包、
protective 效果未接傷害減免；技能點取得（升級配點）未建模，
預設技能集仍含骨架 demo 的 AL_PNEUMA。

## 下一批

密碼雜湊與 db 後端選項、整包加密型協定 scope、
EquipScript/bonus 指令、玩家死亡/復活；之後完整 RO 玩法與 APK。
（tick 接 event loop 已於效能架構批完成，見下。）

## 效能架構（2026-12-22 第十一批）：Skynet / ManaServ / DGD 取捨

使用者問：架構有沒有用到 Skynet actor、ManaServ event、DGD
持久化的優點？答案是「借機制、不借形狀」——三家的核心想法各借
一塊，整套搬過來都會破壞 LPC 物件模型或 FluffOS 相容。

### 三家對照：借什麼、不借什麼、為什麼

| 來源 | 借了 | 沒借 | 理由 |
|---|---|---|---|
| Skynet（actor 分片） | 純計算卸載到背景執行緒、結果以訊息回主迴圈（`mmorpg_job_*`）；多 process 分片路線（下） | 每 entity 一個 actor、Lua service 模型 | LPC 物件/共享 mapping 是 mudlib 的根基；per-entity 訊息傳遞的開銷與改寫成本遠大於收益。世界邏輯維持單執行緒確定性，平行只發生在無狀態計算 |
| ManaServ（event） | 單一 event loop 統一 I/O + timer + tick（本批把 `mmorpg_tick` 與 job 完成交付接進 loop）；Login/Char/Map 分工 | C++ 硬編碼遊戲邏輯 | 遊戲差異必須留在 LPC 設定，driver 只做通用引擎 |
| DGD（持久化） | journal append + 增量 snapshot + 崩潰回復（`mmorpg_store_*`） | 全 VM 物件圖持久化（state dump/restore 整個世界） | 與 FluffOS save_object 語意衝突、實作量巨大；帳號/角色這種「記錄型」狀態用 journal 就夠，世界狀態本來就該重建 |

### 本批落地

1. **基準工具** `tools/bench/run_bench.py`（`mudlib/bench/bench.lpc`，
   結果 `tools/bench/BENCH.md`）：封包編解碼、AOI 查詢/廣播、
   A*、戰鬥批次、LPC 呼叫、npc script、1000 怪 tick、journal
   append、worker A*。`perf_counter_ns` 改真高精度單調時鐘。
2. **tick 接 event loop**：`mmorpg_tick` 由 driver loop 每 iteration
   驅動（不再靠 LPC poll；`mmorpg_tick_poll` 保留給測試/自訂 loop）。
   精度約一個 loop iteration（server idle sleep ~10ms，jitter
   ~10-20ms + callback 時間；<50ms 間隔無意義）。預算：每個
   callback 新的 eval-cost 額度、依到期序、錯過間隔跳過不補發。
3. **原生 entity 批次 tick** `mmorpg_entity_behavior` /
   `mmorpg_entity_tick`：LPC 設定行為參數（wander 巡邏/home 半徑/
   seed、path 沿原生 A* 路徑走、expire 到期移除，ttl 可疊加），
   driver 一次原生推進全部 entity、只回事件（move/expire/arrive）。
   骨架 Poring 巡邏與地面掉落過期改用；1000 怪 tick 5.5ms → 1.6ms。
   A* 同批陣列化（dictionary → 陣列索引）：11.1ms → 3.3ms。
4. **原生 worker pool** `mmorpg_job_submit/poll/info/cancel/config`：
   通用 job 類型 path（地圖 snapshot 後離鎖搜尋）/compress/
   decompress/hash/parse_yaml/parse_table，背景執行緒算、event
   loop 交付 callback，LPC 狀態只被主執行緒碰。佇列上限、workers
   數 LPC 可設定。本 VM CPU 受限（1.5 核配額），200 個 A* job
   吞吐與主執行緒直算同量級——收益是「不卡主迴圈」，不是免費加速；
   多核機器上才有吞吐收益，這點不誇大。
5. **封包 coalescing**：listener 選項 `flush: "coalesce"`（骨架三
   listener 已開），同 conn 一個 turn 內的多次 send 合併成一次
   socket write，`flush_bytes` 門檻提前 flush，`mmorpg_conn_flush`
   手動刷，關閉前 best-effort flush。AOI 廣播 burst 的 syscall
   從 O(viewers × packets) 降到 O(viewers)。
6. **持久化 journal + 增量 snapshot** `mmorpg_store_*`：framing +
   CRC32 記錄、append-only journal、snapshot 寫 temp + fsync +
   原子 rename 後截斷 journal、回復時跳過已 snapshot 的 seq、
   torn tail 偵測/丟棄/回報（`dropped_tail_bytes`）。fsync 策略
   always/batch/never 與 auto-snapshot 間隔 LPC 設定。骨架
   account_d 改雙寫（journal 為準、accounts.o 相容），
   `tools/store_crash_e2e.py` 實測 kill -9 + 撕裂 journal 尾端回復。

### 基準數字（2026-12-22，本 VM，單次量測，詳見 tools/bench/BENCH.md）

| 項目 | 數字 |
|---|---|
| 封包 encode+decode round-trip（56B） | ~12.7µs，~79k/s |
| AOI 查詢（1000 entity, r=14） | ~14.7µs |
| AOI 廣播（1000 viewer 密集） | ~2.7ms/次（encode 主導） |
| A* 100x100 有牆 | 3.3ms（優化前 11.1ms） |
| 戰鬥批次 | ~2.8µs/attack |
| LPC local call / call_other / efun | ~1.9 / 2.1 / 1.3µs（含迴圈開銷） |
| npc script run（100 迴圈+2 指令） | ~232µs |
| 1000 怪巡邏 tick | LPC 5.5ms → 原生 1.6ms |
| journal append（fsync=batch） | ~11µs/put |

### 與 rAthena 原版的量級對照（誠實評估）

沒有在本機量測 rAthena binary，以下是同量級推理、不是實測對比：
rAthena 是 C++ 硬編碼邏輯，單封包處理與 mob AI 都是原生碼，
同等邏輯我們多一層 LPC handler（call_other ~2µs + LPC 邏輯本身），
邏輯密集路徑估計慢 3-10 倍；但熱路徑（AOI/尋路/戰鬥批次/編解碼/
巡邏 tick）已原生下沉，與 C++ 同量級（差的是常數，不是數量級）。
換算容量：1000 玩家 × 每人 10 封包/秒 = 10k 封包/秒，編解碼
佔 ~0.13 秒/秒單核；1000 怪 tick（2 秒一次）佔 1.6ms/次。
真正的瓶頸會是 LPC 遊戲邏輯與密集廣播的逐 viewer encode
（未來可做 encode-once 共享 wire）。結論：中小型 server（百到
千人級）效能不會差 rAthena 太多；萬人同圖這種 rAthena 自己也要
分 map-server 的場景，靠下面的分片路線。

### Actor 分片路線（未來，不在本批）

1. **現在**：單 process、單執行緒世界 + worker pool 純計算卸載。
2. **多 process 分圖**：Login/Char/Map 本來就是三個 listener；
   下一步把 Map 按地圖群拆成多個 driver process，各自擁有自己的
   地圖/entity（actor 的「狀態有主」原則），process 間用同一套
   協定引擎傳訊息（warp/聊天/組隊）。前提：account store 單寫者
   （Char process 擁有，Map 只讀快取或經訊息更新）。
3. **服務註冊**：需要時再加 Skynet 式 service 名稱註冊/路由；
   在單機多 process 之前不需要。

### 誠實保留

worker job 類型是固定清單（LPC 不能註冊自訂原生 job；新類型要加
driver，但都是通用 kernel）；entity behavior 只有 wander/path/
expire 三種模式（追擊/技能 AI 仍在 LPC）；store 是單 process
單寫者（多 process 共用同一 journal 不安全）；coalescing 只合併
syscall，不省 encode；tick 精度受 loop iteration 限制。

## 廣播 encode-once + 密碼雜湊 + 整包加密 + 死亡/復活（2026-12-22 第十二批）

### 廣播 encode-once（driver 通用）

`mmorpg_broadcast(conns, cmd, body)` 回
`([ "sent":, "failed":, "encodes":, "groups":, "bytes": ])`：
同封包只編碼一次、共享 wire 給多個 conn。分組依「線上 bytes 是否
相同」判定——同協定定義且有狀態 outbound 步驟指紋相同者
（xor 相位、cmd_xor_lcg 值）同組；狀態分歧自動分組各自 encode；
rc4 狀態不做指紋，永遠逐一 encode。無狀態步驟（cmd_map、block
cipher、checksum、壓縮）不影響分組。每個 session 的 crypto 狀態
仍恰好推進一次（共享推進後狀態、solo encode 時 copy-on-write，
對外不可觀察）。重複 conn 只送一次；已關閉/不存在的 conn 計入
failed 不中斷其餘交付；encode 錯誤在任何送出前拋出、所有 session
狀態不動。session 層同核心：
`mmorpg_session_encode_broadcast(sessions, cmd, body)` 回
`([ "wires":, "encodes":, "groups": ])`。骨架 AOI 廣播
（spawn/despawn/move/chat/ground）全改用 mmorpg_broadcast。

bench（同輪量測，1000 viewer 密集）：逐 viewer encode
2.78ms/次 → encode-once 1.24ms/次（2.2x）；剩餘成本是 AOI 查詢
排序與 LPC 組 conn 陣列，不是 encode。

### 密碼雜湊（driver 通用 + 骨架遷移）

`mmorpg_password_hash(password[, options])` /
`mmorpg_password_verify(password, stored)` /
`mmorpg_password_info(stored)`。PBKDF2（BCL managed、跨平台；
Argon2 不在 BCL、原生依賴違反全平台原則，故不用），algo
sha256（預設）/sha512/sha1、iterations/salt_bytes/key_bytes 由
LPC 設定，隨機 salt，verify 用 FixedTimeEquals。儲存格式
自描述：`$pbkdf2-sha256$i=<iterations>$<b64 salt>$<b64 hash>`，
日後調參不使舊 hash 失效。非 hash 的 stored（舊明文）verify 回
0、info 回 0，LPC 據此遷移。骨架 account_d：seed 直接存 hash
（iterations=100000，LPC 設定）、登入 verify、載入後掃描明文
自動遷移（journal/.o 兩路徑，.o 先遷移再寫 journal 避免明文進
journal）、登入遇明文且正確即時遷移。實測合成明文存檔開機遷移
2 帳號，.o/journal/snapshot 皆無明文。成本：100k iterations
約 40ms/次（bench），登入路徑可接受；要更高強度調 iterations
即可（舊 hash 照常 verify）。

### 整包加密協定 scope（driver 通用）

見封包層 `scope`/`framing`：`"packet"` 整包含 header 進管線，
`len_prefix` 明文長度前綴（任何管線）或 `trial` 試解密 header
（限長度不變步驟）兩種拆包策略，皆 LPC 設定。範例 sealed_a
（xor+checksum、len_prefix）、sealed_b（cmd_xor_lcg+xor、trial、
分塊餵入狀態不誤推進）、sealed_c（AES-ECB、trial 一 block）。
bench：整包 xor round-trip 56B 約 10.8µs（明文 header 版約
9.8-14µs 同輪噪聲內），試解密成本可忽略。

### 玩家死亡/復活 + aggro（LPC 層）

封包 0x00b2（respawn 請求，choice 0=存檔點）、0x00b3（死亡通知
廣播 AOI 含自己：entity/killer/exp_loss/復活點）、0x00b4
（respawn 結果，code 0 ok/1 not dead/2 bad choice）。mob 反擊
不再 hp 下限 1：hp<=0 死亡，exp 懲罰 `death_exp_loss_pct=1`
（LPC 設定，扣 base_exp 百分比）、entity 離開空間索引、dead
狀態擋 move/attack/cast/pickup/item/warp（heal 不能治死者）。
復活回存檔點（char save_map/save_x/save_y，缺省 prontera
50,50）滿血、spawn 廣播。死亡中斷線存檔寫存檔點滿血（等同
復活，懲罰已扣）；進圖 hp<=0 視為滿血（legacy 存檔）。
aggro 最小版：怪的 threat 表（char_id->累計傷害，普攻與範圍
技能都累加），反擊打仇恨最高且存活/同圖/在範圍的玩家，否則
退回攻擊者；怪死/重生、玩家死亡/斷線/warp 清除對應仇恨。
e2e：hero 卸劍打 Scorpion，8 輪反擊死亡（exp_loss=6），死亡中
move 無回應，respawn 回 prontera 50,50 滿血後 move 正常。

### 誠實保留（本批後）

aggro 只在反擊時選目標，無主動追擊/定時攻擊；splash 結算中
caster 被反擊殺死後其餘 victim 仍結算；dead 狀態 chat/shop/
equip/learn 未擋；存檔點無 NPC 可變更（只有預設與 API）；
rc4 broadcast 不共享 encode；trial framing 下未知 cmd 封包的
管線狀態仍會推進（要先解密才知道 cmd）；journal 明文遷移與
check_login 即時遷移未單獨實測（與 .o 路徑共用同一函式）。
下一批建議：EquipScript/bonus、主動怪 AI（aggro 追擊接 entity
behavior）、多 process 分圖、APK。

## EquipScript/bonus + 主動怪 AI + 多 process 分圖（2026-12-22 第十三批）

### EquipScript / bonus（LPC 層，script 引擎）

裝備執行 EquipScript、卸下執行 UnequipScript（item_db 欄位，
script_d 引擎）。bonus/bonus2/bonus3/bonus4/bonus5 常用子集：
bStr/bAgi/bVit/bInt/bDex/bLuk/bAllStats、bAtk/bMatk/bDef/bMdef、
bMaxHP/bMaxSP 與 *Rate、bHit/bFlee/bCritical、bSkillAtk、
bAddRace/bSubRace、bAddEle/bSubEle、bAddSize/bSubSize、
bAddClass/bSubClass、bMagicAtkEle、bExpAddRace/bDropAddRace、
bAddItemHealRate、bIgnoreDefRace、bAutoSpell/bAutoSpellWhenHit、
bSkillHeal/bSkillUseSP 等，名稱→常數 id 與 race/element/size/
class/effect selector 都是 script_d 的 LPC 對映表；未知 bonus
明確 error 並 rollback 裝備。bonus 只能宣告在 EquipScript
（UnEquipScript 內宣告 error——加成隨 slot 結束自動移除）。
收集是 per-slot derived state、不落盤：裝備時先 bonus-only 預收集
（side-effect 指令 no-op）彙總進 item_d 聚合、sync hp/sp pool，
再完整執行一次 side effects（heal/getitem 等）；卸下先清 slot
與加成、clamp pool，再跑 UnEquipScript；進圖 recalc_equipment
以 bonus-only 重跑所有 worn EquipScript 重建加成（重啟重算、
不重複 side effect）。聚合含 db Attack/Defense、status effect、
flat bonus 與衍生折算（STR→attack、INT→magic_attack、VIT/2→
defense、VIT*5→max_hp、INT*3→max_sp、DEX→hit、AGI→flee、
LUK→critical，皆 LPC 設定）；*Rate 以 (base+flat)*(100+rate)/100
呈現 delta。條件加成進戰鬥結算：普攻/技能傷害套
skill_atk/add_race/ele/size/class、受擊套 sub_*、heal 技能加
magic_attack/2+heal_power+skill_heal、exp/drop 套
exp/drop_add_race、bAutoSpell 普攻 proc（per-1000 機率、免費
cast）、crit 機率 10+critical（cap 100）、flee evade。裝備結果
封包 0x00af 擴充為 len40（attack/defense/max_hp/max_sp/
magic_attack/magic_defense/hit/flee/critical/六圍 signed h），
成功後另送 status。sample 資料新增 30002 Sample_Bonus_Sword、
30003 Sample_Bonus_Armor 示範（Weapon Dealer 販售）。

誠實保留：bAddEff、drop group、drain rate 等部分 bonus3..5 只
收集進 entries 供檢視、效果未結算；hit/flee 主要暴露聚合與
flee evade，完整命中判定未建模；EquipScript 失敗 rollback 不
回復已跑的舊 UnEquipScript side effects；bonus 宣告在裝備時
評估兩次（預收集+完整執行），rand 型 bonus 以完整執行為準。

### 主動怪 AI（原生 behavior + LPC 對映）

driver 新增 entity behavior `mode:"ai"` 通用 guard/chase 狀態
機（MmorpgEfuns）：LPC 設定 aggressive/assist/group/
assist_radius/sight_range/attack_range/leash_radius/can_move/
can_attack/no_random_walk/return_home/wander_interval_ms/
interval_ms/target。事件 acquire（含 assist 標記）/move/
in_range/lost（gone|leash）/returned；脫戰自動回 home；assist
同 group 半徑內一起 acquire。`mmorpg_entity_behavior_target/
info` 供 aggro 強制目標與檢視。tick 批次原生推進（500ms
chase、2s wander 同一 behavior 分頻），不逐隻 LPC。
mob_d 匯入 AttackRange/SkillRange/ChaseRange/AttackDelay/Ai/
Class/Modes：Aegis AI type bit table（01..27）解碼成 lowercase
mode flags，Modes toggles override。map_d 依 mob_db 註冊
behavior，in_range 以 AttackDelay cooldown 攻擊，傷害共用
mob_attack_player（flee evade、sub_* 折算）；被打 aggro 設定
behavior target 追擊、assist 同 mob_id 近距離同類加入。
sample Scorpion 以 Modes Aggressive/Assist 示範（Ai01 passive
base 被 override，註明 demo 用）。

### 多 process 分圖（node 通道，actor 分片第一步）

通用 inter-server 通道 node_d（LPC 設定，driver 只給
mmorpg_listen/mmorpg_connect outbound + 協定引擎；新增
`mmorpg_env` 讀部署環境變數）。拓撲以 NEOLITH_NODE_* env 決定：
single（預設，單 process 不退步）/ coordinator（login+char+
own maps+node listener，account journal 與 script_d 存檔的
唯一寫者）/ map（只跑 own maps，node client 連 coordinator，
account_d remote mode 不開 store、不寫檔，char 更新經
char_update 轉發 coordinator journal——單寫者、無雙寫）。
node 協定：hello 註冊（name/maps/map_port/secret）、heartbeat
（5s，15s stale 路由失效）、message（topic+JSON payload，
register_handler 路由、route 通用轉發）。玩家跨圖移交：socket
不能遷移，client 以一次性 token 重連——source 向 dest
handoff_prepare（char snapshot+account vars+dest map/x/y），
dest 鑄 token（60s、one-time）ack，source 先 persist dest
位置再回 warp 結果（0x0095 加 map_port+token；0x0071/0x0072
同加 token），client 重連 dest map port 並在 map-enter 出示
token 消費、snapshot 建 player、recalc equipment。char 初始
在遠端圖時 char_d 依 registry 路由並代要 token。順序
prepare→ack→persist→告知 client→consume；client 不到 token
過期、char 記錄已指向 dest，下次登入重新 prepare，不丟狀態。
e2e：tools/mmorpg_node_e2e.py 雙 process（coordinator
prontera + map node prt_fild08）跨 process warp 往返、遠端
move 持久化轉發、重啟後 char-select 直達遠端圖。
單元測試 mudlib/tests/mmorpg_node.lpc 覆蓋 routing/topic/
token 生命週期。

誠實保留：node 通道無加密（trusted LAN/loopback，hello
secret 明文）；token 為 PBKDF2 衍生隨機字串非 HMAC 簽章；
map node 的 script global/npc vars 只在記憶體（coordinator
擁有 script_d.o，char/account vars 經 char_update 持久化）；
跨 process 聊天/組隊/公會未做（route topic 已備）；coordinator
是單點（其 journal 單寫者設計如此，HA 未做）；respawn 存檔點
在遠端圖時本地 fallback spawn，未跨 process 復活。

### 本批驗收

自帶測試 1371/1371（20 檔）；單 process e2e 全過（bonus 裝備
屬性變化、主動 Scorpion acquire/assist 追擊攻擊、死亡/復活）；
node e2e 全過（雙 process warp 往返+重啟保留）。testsuite
全批回歸見 commit 紀錄。下一批建議：APK 前置（Android
打包/原生 libsqlite3 與 FFI 驗證、telnet IAC/no-echo、中文
輸入 byte 組裝）或玩法深化（EquipScript 剩餘 bonus 結算、
主動怪技能 AI、跨 process 聊天）。

## 第十四批：豐富內容（職業／物品／技能／NPC）與繁體中文

內容與對話敘述以繁體中文為準（開源亦堅持繁中）；rAthena 原文
欄位（AegisName、技能 aegis 名、npc 指令）保留相容，顯示層
繁中，程式識別字維持英文。

- **職業系統**（`adm/daemons/job_d.lpc`）：初心者→一轉六職
  （劍士／法師／弓箭手／商人／服事／盜賊）→二轉代表職
  （騎士／祭司／巫師／鐵匠／獵人／刺客），id 對齊 rAthena
  0–12；HP/SP 成長、職業素質加成、武器類型、轉職條件
  （初心者 JobLv10、一轉 JobLv40）皆 LPC 資料。普隆德拉
  「轉職官」繁中對話轉職並發入門武器。
- **玩法對齊**：Base/Job 經驗曲線、升級素質點與素質成本
  遞增、Job 升級技能點、負重（STR 影響）、攻速與詠唱
  （DEX 影響）公式參數在 job_d，形狀對齊 rAthena 規則，
  數值為骨架近似並註明。
- **內容擴充**：物品樣本 41 件（各職武器／防具部位／消耗／
  卡片／箭矢，繁中名＋AegisName）、技能 29 個（六一轉＋
  六二轉代表，物理／魔法／回復／增益／範圍結算）、技能樹
  13 職、魔物 7 種、任務 6 個、普隆德拉 NPC 群（轉職官／
  防具商人／村民阿婆／委託員）與野外獵人，繁中對話。
- **rAthena 相容審計**：`docs/COMPAT-rAthena.md` 欄位／指令／
  bonus 覆蓋表；npc 指令 54→63 個（新增 savepoint、
  readparam、getiteminfo、getskilllv、skill、getmapxy、
  getnpcinfo、setoption、checkoption、addtimer 實作，
  checkweight 真實負重判斷）。全量匯入數字不變
  （item 29,356／mob 2,675／skill 1,635／skill_tree 1,424／
  quest 4,821）。
- e2e 新增初心者找轉職官轉劍士繁中流程並驗證職業持久化。

## 第十五批：追最新版（精煉/卡片/社交/三轉/城鎮/Renewal/instance）收尾

三段推進（段 1 commit `25bbfaf`、段 2 `2087017`、段 3 本批
收尾）：精煉/鑲卡/組隊/公會/倉庫（封包 0x00b5-0x00c3、
social_d 持久化）、三轉 13 職與二轉 2-2 系、依斯魯得/吉芬
城鎮與 warp 網、Renewal 等級差經驗/掉落修正與 status 公式
形狀、影子裝備欄位、instance 副本骨架（instance_d +
instance_* 指令 103）。設計原則不變：通用引擎原生/LPC 設定，
rAthena 專屬差異以 LPC 資料表達，內容繁體中文、AegisName
原文相容。細節與缺口見 `docs/COMPAT-rAthena.md` 段 1-3 節。

段 3 e2e 擴充（`tools/mmorpg_e2e.py` 連跑兩次全過）：Knight
精煉 +3 安全值內確定性路徑（ATK 25->31）、波利卡片鑲入
（LUK+2，卡片上架雜貨商人補世界來源）、倉庫同帳號共享
（Knight 存/Hero 領）、Hero+Mage 雙 client 組隊經驗分享
（各 base 85/job 22）、吉芬 warp 往返、副本守衛建立並進入
封印試煉場（重啟 fallback prontera）、種子帳號 rune/RuneHope
（騎士 99/50 + 獸人獠牙 x10，測試輔助）盧恩騎士試煉全流程。
段 2 Renewal 修正使舊 e2e 期望過時（經驗 142/38、死亡損失
5、fild08 warp 表）一併校正；`drop_seed` 改 5 維持確定性
掉落；`social.o` 納入 e2e 存檔隔離。

本批驗收（2026-12-23 實測）：自帶測試 3045/3045（26 檔）；
testsuite 同基線（efuns 508/508 檔 12055 checks、唯一 failed
check 為 sockets UDP 環境因素；operators 28/28、compiler
84/107 含 23 fail fixture、crasher 44/44、std 27/27、
applies 2/2）；真 rAthena 全量匯入 failures=0（item 29,356 /
mob 2,675 / skill 1,635 / skill_tree 1,424 / quest 4,821）；
node 雙 process e2e 全過；單 process e2e 連跑兩次全過。
sample 內容：物品 70/魔物 23/技能 59/任務 6/warp 22/商店 9/
spawn 42/script NPC 20/技能樹 59（33 職）/地圖 11。

距 rAthena 最新版剩餘缺口（誠實清單見 COMPAT）：四轉 275 與
三轉 200 上限、轉生/養子/擴充職業、城戰/競技場/PvP、交易/
露天/郵件/拍賣、逐件裝備實例（精煉 +11..、附魔、卡片組合
受限）、盧恩/機甲/精靈/寵物等專屬機制、真 npc 樹解析率未量、
真地圖/室內/副本內容量、自有協定非真 client 相容。
下一批建議：取得真 npc 樹量解析率依頻率補指令，或逐件裝備
實例化（解精煉/卡片/交易狀態），或交易/露天 + 公會技能/
倉庫/城戰骨架——逐批等「繼續」。

## 第十六批：轉生/養子/擴充職業（收尾）

職業表 46 -> 94 職（job_d 新增 class_type/expanded/base_job
欄位與逐職上限覆寫）：轉生進階系 20 職（4001..4021，進階
二轉 JobLv 上限 70）、養子系 20 職（4023..4043，素質上限
80、HP/SP 成長約 75%）、擴充職業 8 職（跆拳道 4046/拳聖
4047/靈媒 4048、忍者 25/影狼 4211/朧 4212、槍手 24/叛亂
者 4215，影狼/朧/叛亂者上限 175/60/125）。繁中名依台服
慣用譯名，HP/SP 與素質加成為骨架近似（轉生 125%/養子 75%
縮放一般系）。

- **轉生流程**：一般二轉 BaseLv 99 + JobLv 50 找轉生使者
  （繁中確認對話）轉生為進階初心者——等級/經驗/六圍重置、
  素質點獎勵 52、技能重置預設組、轉生標記
  （rebirth_count/reborn_from）持久化且只能一次；之後
  轉職官進階一轉（JobLv 10）-> 進階二轉（JobLv 40，2-1/2-2
  選單）-> 三轉（99/50，base_job 對映）。script 新增
  rebirth 指令（本專案擴充）、Upper 變數、eaclass()、
  Job_* 常數補齊（known_commands 137）。
- **養子**：素質上限 80 把關（配點/存檔夾值）、char_class
  Baby 推導、轉職官養子一/二轉流程；結婚/領養建立與養子
  三轉未做（誠實缺口）。
- **擴充職業**：擴充職業導師 NPC（初心者 JobLv 10 轉跆拳
  道/忍者/槍手；跆拳道 JobLv 50 轉拳聖/靈媒；忍者/槍手
  99/50 轉影狼/朧/叛亂者）；代表技能 7 招入 sample（技能
  79）走既有結算，技能樹 94 職/80 條目（進階/養子繼承
  一般系、擴充繼承前置）；日月星/靈魂連結/符咒/彈藥等
  專屬機制未建模。
- e2e 新增轉生（種子 reborn/RebornHope）與擴充轉職（種子
  expanded：跆拳道/影狼）全流程與持久化驗證。

本批驗收（2026-12-23 實測）：自帶測試 4107/4107（30 檔）；
testsuite 回歸同基線（未動 driver，operators/compiler/
crasher/std/applies 五批數字見 COMPAT）；真 rAthena 與
Hercules 全量匯入 failures=0 不退步；單 process e2e 全過。
五平台重打包與源碼 zip 見產物 README。剩餘缺口與下一批
建議見 docs/COMPAT-rAthena.md 文末（超級初心者/召喚師/
擴充四轉、養子建立、專屬機制、特性素質結算、真 npc 樹
解析率）——逐批等「繼續」。

## 第十七批：特性素質 + 超級初心者/召喚師 + 結婚領養/寵物坐騎（2026-12-23）

三段並行（A 特性/職業、B 家庭/寵物/封包/NPC、C
script 指令/測試/e2e/文件），共享工作樹不相交檔案；
驗證由整合者全量跑後補數字，本段不宣稱未驗證結果。

- **特性素質**：POW/STA/WIS/SPL/CON/CRT（上限 100、
  成本 1/級、點數四轉 JobLv 70 + BaseLv 201..275
  150 = 滿池 220），formula_d trait_effects 線性
  近似（公式見 docs/FORMULAS.md 特性段）接戰鬥池
  （物理/魔法 %、pow_atk/spl_matk、HP/SP、DEF/MDEF、
  HIT/FLEE、暴擊、治療、詠唱）；char API
  query_trait_stat(s)/query_trait_points/
  spend_trait_point/grant_trait_points。
- **超級初心者/召喚師**：超級初心者 23/進階 4190/
  養子 4045、召喚師 4218/靈魂使者 4308（job_d 上限
  與轉職門檻、導師 NPC 繁中對話）；代表技能
  SN_*/SU_*/SH_* 入 sample、技能樹繼承前置。超初
  一轉技能全學、喵族三系/靈魂符咒專屬機制未建模。
- **結婚領養**：social_d 求婚邀請/接受/離婚/領養
  （養子職業套用）、家庭權威持久化、結婚技能授予
  形狀（效果結算未接）；結婚司儀/領養登記員 NPC。
- **寵物/坐騎**：pet_d 定義 6 種、捕捉/孵化/餵食
  親密度（250 起、+20/餵、>=750 常駐加成進戰鬥
  池）/收回回蛋/放生/改名；坐騎 4 種速度 % 狀態
  同步（移動節奏未建模）；寵物管理員 NPC。寵物
  實體跟隨/AI/外觀與寵物技能結算未建模。
- **封包 0x00d2-0x00d4**：op1 特性配點、2/12 狀態、
  3 求婚、4 接受、5 離婚、6 領養、7 捕捉、8 孵化、
  9 餵食、10 收回、11 坐騎；0x00d3 結果 + 0x00d4
  狀態清單（特性/伴侶/父母/子女/寵物/坐騎/飢餓，
  進圖同步）。
- **script 指令 137 -> 185（+48 真 handler）**：家庭
  9、寵物/坐騎 12、通用高頻 27（getusers/isloggedin/
  checkcell/distance/getmapinfo/delitem2/countitem2/
  repairall/equip/unequip/nude/statusup/statusup2/
  getstatus 等，明細見 docs/COMPAT-rAthena.md 文末
  段）；常數 Job_*/bPow..bCrt/bTraitPoint/WE_*/PET_*/
  cell_*/MAPINFO_*、readparam 特性、變數 Pow..Crt/
  TraitPoint/StatusPoint 同步。identify 未做（無鑑定
  狀態）；getusersname/resetstatus/resetskill 已接
  map_d 線上列舉與 char reset 退點 API。
- **測試/e2e（整合驗證通過）**：自帶測試
  `mudlib/tests/mmorpg_family_pet.lpc`（特性配點/效果、
  超初/召喚師職業與技能樹、結婚領養、寵物孵化
  親密度、script 新指令）；e2e 擴充 POW 配點傷害
  上升、結婚、寵物孵化/餵食/坐騎、召喚師導師轉職
  （0x00d4 推送跳過/解析、pet.o 存檔隔離）。
- 剩餘缺口：真 npc 樹解析率（reference 無 npc/）、
  結婚技能效果、寵物實體/技能、坐騎移動節奏、
  專屬機制逐職、特性逐值表校準——逐批等「繼續」。
- 本批驗證：自帶 4264/4264、mmorpg/node/crash e2e 全通、testsuite operators/std/applies/crasher 全過、rAthena/Hercules 雙全量匯入 failures=0。

## 第十八批：覆寫分層 + Fusion 新手 + service_d + 指令 394（2026-12-23）

三段收尾批（段1 覆寫分層/新手、段2 低頻深結算、段3
e2e 擴充 + 全回歸 + 五平台重打包）：

- **覆寫分層（auriga pre/main/addon + conf/import）**：
  resource_d 每 kind 三層路徑（pre → 主檔 → addon，同 id
  後層覆寫、addon 新增；預設空層行為不變）；battle 旋鈕
  差分檔 `mudlib/conf/import/battle_conf.txt`（`key: value`，
  不存在不報錯，優先序 @battle 執行期 > 差分 > 預設）；
  table `nested_delimiters` 大括號感知（item script 欄位
  逗號不切欄）。範例檔預設不啟用，說明
  `mudlib/conf/README.md`。
- **Fusion 新手三件套**：全部預設值 dump
  （`tools/dump_defaults.py`）、daemon 公開 API 索引
  （`docs/daemon公開API索引.md`，`tools/gen_daemon_api_index.py`
  產生）、第一次開服一頁文件（`docs/第一次開服.md`）。
- **service_d 新系統 daemon**（`adm/daemons/service_d.lpc`，
  扁平佈局、持久化 `/data/service.o`）：bank 帳號共享存提
  與 cashshop 購買真結算（全驗證後扣款發貨，失敗整筆
  不動）；clan/bg/傭兵/item_reform/query_sql 安全形狀
  （白名單表欄 + 參數綁定，注入形狀拒絕）；
  achievement/booking/searchstore/stylist/emotion_pack
  骨架真紀錄。封包 0x00d5 on_service / 0x00d6 結果 /
  0x00d7 清單（protocols.lpc 設定、map_d 只轉接）。
  GM 發點 `@cashpoints`（等級 50，rAthena 形狀）。
- **指令覆蓋 374 -> 394**（+20 真 handler，明細見
  docs/COMPAT-rAthena.md 段2/3 節）；bg/傭兵/成就/
  openbank 等既有形狀升級真結算。視覺/UI 類仍明確
  no-op。
- **e2e 擴充**（tools/mmorpg_e2e.py）：bank 存提與超額
  拒絕、cashshop 目錄/點數不足不扣款/@cashpoints 發點/
  成功發貨（點數+zeny 雙扣）、conf/import 差分
  base_exp_rate x1000 打怪驗倍率 + import 日誌、刪檔
  重啟回預設（既有差分檔備份還原不污染）；service.o
  存檔隔離。連跑兩次全過，node 雙 process / crash
  e2e 不退步。
- **本批全回歸**：自帶 4477/4477（32 檔）；FluffOS
  testsuite efuns 508/508 檔 12055 檢查（唯一失敗
  sockets UDP，雲端 VM 環境因素）、operators 28/28
  （1220）、compiler 84/107（23 error 全為 fail/ 預期
  fixture，4624 檢查）、crasher 44/44（92）、std
  27/27（743）、applies 2/2（102）；真 npc 樹解析率
  10064/10067 = 99.97%（3 body 失敗）；rAthena 全量
  匯入 failures=0（item 29356/mob 2675/skill 1635/
  skill_tree 1424/quest 4821）；Hercules 全量匯入
  failures=0（49 conf 檔）。
- 剩餘缺口：cashshop_db 匯入與儲值來源、clan 技能/
  倉庫/聊天、bg 地圖實體與擊殺自動計分、傭兵實體
  AI、item_reform 配方表匯入、CP932 轉碼、duplicate
  header、未知指令 distinct 150（多為跨檔自訂函式）
  ——逐批等「繼續」。

## 第十九批：協定對齊真 RO client（2026-12-23）

- **packetver_d**（`adm/daemons/packetver_d.lpc`）：選版機制
  （NEOLITH_PROTOCOL=ro / NEOLITH_PACKETVER / PACKET_KEYS /
  PACKET_DB / PUBLIC_IP 全 LPC 設定），demo 自有協定保留可切換。
- **packet_db 匯入器**：auriga lua / rAthena txt / Hercules conf
  三形狀 cmd->長度匯入，覆寫核心表長度、補齊未知 cmd raw 接收；
  整包封包表不進 repo，使用者吃自己的表。
- **真封包核心流程**：Login 0x0064/0x006a/0x0ac4（經典 0x0069）、
  Char AID prefix+回送/0x0065/0x006b CHARACTER_INFO（20211103
  172B）/選創刪角/0x0ac5（經典 0x0071）、Map AID prefix/0x0072/
  0x0073/spawn 0x0078/vanish/移動/聊天/攻擊/傳送/地面物品；
  map_d 翻譯層只翻核心封包，其餘 demo 專屬在 ro 模式跳過。
- **加密**：packet_keys cryptKey 輪替（cmd_xor_lcg seed/pre_advance
  表達初始兩步），auth/login2 交接同真流程形狀。
- **driver 通用擴充**：len_variable_only、prefix_bytes、
  pos3/pos6 packed 座標欄位型別。
- **驗證**：tools/ro_client_e2e.py 模擬真 client 形狀全流程
  （混淆開啟）全通；自帶 4501/4501。未真 client 實機驗證，
  缺口見 docs/協定對齊.md。
