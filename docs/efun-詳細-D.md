# LithosNet efun 詳細（批次 D：相容層、FFI、Parser、PCRE、Promise/非同步）

> 繁體中文。格式：簽名／參數／回傳／範例／注意，每支一條。
> 全量索引見 [efun索引.md](efun索引.md)。本批共 **147 支**：相容層 84、FFI 18、Parser 8、PCRE 14、Promise/非同步 23。
> 簽名與行為以 LithosNet 原始碼註冊表校準（`CompatEfuns.cs`、`FfiEfuns.cs`、`ParserEfuns.cs`、`PcreEfuns.cs`、`PromiseEfuns.cs`）；與 FluffOS/Neolith 原文件不同處明說。參數不足時多數相容層 efun 回 0 或空值而非丟錯，新程式不要依賴這種寬容。

## 相容層（舊 lib/遊戲相容，84 支）

**來源形狀**：這一類不是 FluffOS/Neolith 標準 efun，而是為已失傳 driver 的 GBK 年代商業 lib（dhzg 形狀）而設的相容層，簽名多由舊 lib 呼叫點推導，語意有推斷成分（各條標明）。**啟用方式**：config 設 `compat efuns : dhzg` 才註冊，預設不開；lib 內同名本地函式永遠遮蔽 efun。**棄用建議**：新 lib 不要用這一類——場景/AOI 改用 `mmorpg_entity_*`，持久化改用 `mmorpg_store_*` 或 `save_object`，字串改用標準 `lower_case`/`upper_case`/`strsrch`，時間改用 `time`/`ctime`/`strftime`；只有移植舊 lib 時才開相容層，且 `send_user`/`write_user`/`notify`/`tell_user` 的協定部分是誠實 stub（見各條），不能當真協定用。型別常數（場景物件 type）：USER=1、CHAR=2、ITEM=4、SEAL=8，可用位元或組合，0 表示不限。

### add_save_2
- 簽名：`mixed add_save_2(string key, mixed delta)`
- 參數：key 為目前物件存檔欄位名（可用點分路徑形狀，實作以整串為鍵）；delta 為增量。
- 回傳：相加後的新值；舊值不存在或為 0 時直接存 delta 並回傳 delta；參數不足回 0。
- 範例：`add_save_2("quest.kills", 1);`
- 注意：來源形狀為舊 lib 的 SaveDbase2 欄位累加；持久化走 journal store（store 名 `compat_save`，目錄 `/data`），store 開不了時退回記憶體（重開即失）。新程式改用 `mmorpg_store_put` 自行讀改寫。

### add_to_scene
- 簽名：`int add_to_scene(int z, int x, int y)` 或 `int add_to_scene(object ob, int z, int x, int y)`
- 參數：z 場景（地圖）編號，x/y 座標；第一形狀作用於 this_object，第二形狀作用於 ob。
- 回傳：成功 1，參數不足 0。
- 範例：`add_to_scene(1, 100, 100);`
- 注意：來源形狀為舊 lib 場景索引；type 未設定時依程式路徑推測（`/user/`→1、`/npc/`→2、含 `item`→4）。新程式改用 `mmorpg_entity_add`。

### compat_save_id
- 簽名：`int compat_save_id(object ob, string id)`
- 參數：ob 目標物件；id 穩定存檔識別（帳號/角色 id）。
- 回傳：恆 1。
- 範例：`compat_save_id(me, "char_1001");`
- 注意：LithosNet 新增的綁定點（舊 lib 無此形狀）；不綁定時 `*_save_2` 以物件名為存檔主人，clone 物件名不穩定，移植時登入後應先綁定。

### compat_stub_log
- 簽名：`string *compat_stub_log()`
- 參數：無。
- 回傳：最近至多 200 筆 stub 呼叫紀錄字串陣列（舊的先淘汰）。
- 範例：`foreach (string s in compat_stub_log()) write(s + "\n");`
- 注意：LithosNet 診斷用，量測舊 lib 實際呼叫了哪些 stub 形狀；新程式不要依賴。

### compat_stub_stats
- 簽名：`mapping compat_stub_stats()`
- 參數：無。
- 回傳：mapping，鍵含 `send_user`、`write_user`、`notify`（呼叫次數）、`send_est_bytes`（估計位元組數）、`scene_objects`（場景物件數）、`protocol`（說明字串，明說 stub 未實作）。
- 範例：`write(sprintf("%O\n", compat_stub_stats()));`
- 注意：同上，診斷用；次數為 driver 啟動後累計。

### db_sys_info
- 簽名：`int db_sys_info(...)`
- 參數：任意（忽略）。
- 回傳：恆 1。
- 範例：`db_sys_info();`
- 注意：舊 lib 帳號後端形狀的 stub，原外部服務已不存在；新程式勿用。

### db_user_authentic
- 簽名：`int db_user_authentic(object ob, ...)`
- 參數：ob 登入物件，其餘舊形狀參數忽略。
- 回傳：恆 1，並把結果字串 `"ok:1:1:1"` 放進 ob 的 exchange 通道（供 `get_exchange_urs_string` 輪詢）。
- 範例：`db_user_authentic(me, id, passwd);`
- 注意：本地後端 stub，不做真驗證；移植登入鏈時須在 lib 層自行驗密碼，勿把回傳 1 當驗證通過。

### db_user_check
- 簽名：`int db_user_check(object ob, ...)`
- 參數：ob 目標物件，其餘忽略。
- 回傳：恆 1，exchange 字串設為 `"ok:1"`。
- 範例：`db_user_check(me, id);`
- 注意：同 `db_user_authentic`，stub，不查真帳號。

### db_user_clear
- 簽名：`int db_user_clear(object ob)`
- 參數：ob 目標物件。
- 回傳：恆 1，清掉 ob 的 exchange 結果與字串。
- 範例：`db_user_clear(me);`
- 注意：之後 `get_exchange_result(ob)` 回 -1、`get_exchange_urs_string(ob)` 回預設 `"ok:1:1:1"`。

### db_user_exist
- 簽名：`int db_user_exist(object ob, string id)`
- 參數：ob 結果接收物件；id 帳號 id（至少 3 字元，僅英數與 `_`、`-`、`#`）。
- 回傳：函式本身恆 1；存在與否寫入 exchange 結果（1 存在／0 不存在），以 `data/<id前三字元分層>/<id>/user.dat` 是否存在判斷。
- 範例：`db_user_exist(me, "abc123"); if (get_exchange_result(me) == 1) write("已註冊\n");`
- 注意：舊形狀是同步呼叫加輪詢結果，勿只看函式回傳值。

### db_user_fee
- 簽名：`int db_user_fee(object ob, ...)`
- 參數：ob 目標物件，其餘為舊計費請求形狀（忽略）。
- 回傳：恆 1，exchange 結果設 1。
- 範例：`db_user_fee(me, request);`
- 注意：原計費 PHP 服務已消失，本地直接成功 stub；不要拿來做真計費。

### db_user_quit
- 簽名：`int db_user_quit(object ob, string id)`
- 參數：ob 目標物件；id 帳號 id（實作未使用）。
- 回傳：恆 1，exchange 結果設 1。
- 範例：`db_user_quit(me, "abc123");`
- 注意：帳號服務登出通知的本地 stub，不存檔；存檔請另呼叫 `db_user_save`。

### db_user_restore
- 簽名：`int db_user_restore(object ob, string id)`
- 參數：ob 要還原變數的物件；id 帳號 id（路徑規則同 `db_user_exist`）。
- 回傳：成功 1、失敗（無檔/壞檔/id 不合法）0，結果同時寫入 exchange。
- 範例：`if (!db_user_restore(me, "abc123")) write("無存檔\n");`
- 注意：讀 `user.dat`（save_object 形狀）逐變數還原，`nosave` 變數跳過。新程式改用 `restore_object`。

### db_user_save
- 簽名：`int db_user_save(object ob, string id)`
- 參數：ob 要存的物件；id 帳號 id。
- 回傳：成功 1、失敗 0，結果同時寫入 exchange。
- 範例：`db_user_save(me, "abc123");`
- 注意：寫 `data/.../user.dat`，值為 0 的 int 與 undefined 變數不寫。新程式改用 `save_object`。

### delete_save_2
- 簽名：`int delete_save_2(string key)`
- 參數：key 目前物件的存檔欄位名。
- 回傳：恆 1（欄位不存在也回 1）。
- 範例：`delete_save_2("quest.temp");`
- 注意：來源形狀同 `add_save_2`；新程式改用 `mmorpg_store_delete`。

### get_block
- 簽名：`int get_block(int z, int x, int y)`
- 參數：z 場景編號，x/y 座標。
- 回傳：該格被 `set_block` 標記過回 1，否則 0；參數不足回 0。
- 範例：`if (get_block(1, x, y)) write("此格擋路\n");`
- 注意：只查執行期標記，不讀地圖 `.blk` 檔；新程式改用 `mmorpg_map_blocked`。

### get_char_picid
- 簽名：`int get_char_picid(...)`
- 參數：任意（忽略）。
- 回傳：恆 0。
- 範例：`int pic = get_char_picid(me); // 0`
- 注意：語意不明，誠實回 0 而非捏造圖號；移植時若 lib 依此選圖需自行補對照表。

### get_d
- 簽名：`mixed get_d(object ob [, string key])`
- 參數：ob 目標物件（非物件時退回 this_object）；key 欄位名，省略為 `"d"`。
- 回傳：欄位值，未設定回 0。
- 範例：`int slot = get_d(item);`
- 注意：舊 lib 的 dbase 欄位形狀，實作存於物件 properties；`move_item` 用它記槽位。新程式用物件自身變數或 mapping。

### get_effect
- 簽名：`int get_effect(object ob, int id)`
- 參數：ob 目標物件；id 效果編號。
- 回傳：`set_effect` 存入的值，未設定回 0。
- 範例：`if (get_effect(me, 12)) write("中毒中\n");`
- 注意：只是 per-object 的 id→值表，不做計時或到期處理。

### get_effect_3
- 簽名：`int get_effect_3(object ob, int id)`
- 參數：同 `get_effect`。
- 回傳：同 `get_effect`（存入值或 0）。
- 範例：`int left = get_effect_3(me, 12);`
- 注意：舊形狀推測為「剩餘時間」查詢，但實作未做計時，回傳的是原樣存入值，勿當秒數依賴。

### get_effect_dbase
- 簽名：`mapping get_effect_dbase(object ob)`
- 參數：ob 目標物件。
- 回傳：`set_effect_dbase` 存入的 mapping，未設定回空 mapping `([])`。
- 範例：`mapping fx = get_effect_dbase(me);`
- 注意：回傳的是同一份 mapping 參照，改它會改到存入值。

### get_exchange_result
- 簽名：`int get_exchange_result(object ob)`
- 參數：ob 目標物件。
- 回傳：最近一次 `db_user_*` 寫入的結果；無紀錄回 -1。
- 範例：`int r = get_exchange_result(me);`
- 注意：舊 lib 用 call_out 輪詢此值等外部服務回應；本地後端是同步寫入，呼叫後立刻可讀。

### get_exchange_urs_string
- 簽名：`string get_exchange_urs_string(object ob)`
- 參數：ob 目標物件。
- 回傳：exchange 字串（如 `"ok:1:1:1"`）；無紀錄回預設 `"ok:1:1:1"`。
- 範例：`string s = get_exchange_urs_string(me);`
- 注意：預設值也是成功形狀，無法用它分辨「還沒回應」；需要分辨時先 `db_user_clear` 再看 `get_exchange_result`。

### get_file_name
- 簽名：`string get_file_name(object ob)`
- 參數：ob 目標物件（非物件時退回 this_object）。
- 回傳：物件名（如 `/obj/sword#12` 形狀），無物件回空字串。
- 範例：`write(get_file_name(me) + "\n");`
- 注意：舊形狀；新程式改用標準 `file_name(ob)`（藍圖路徑）或 `base_name`。

### get_heart_count_2
- 簽名：`int get_heart_count_2(...)`
- 參數：任意（忽略）。
- 回傳：恆 1。
- 範例：`int n = get_heart_count_2(me);`
- 注意：多段心跳計時器形狀的 stub，未實作排程；新程式改用 `set_heart_beat`/`call_out`/`mmorpg_tick_register`。

### get_heart_timer
- 簽名：`int get_heart_timer(...)`
- 參數：任意（忽略）。
- 回傳：恆 0。
- 範例：`int t = get_heart_timer(me);`
- 注意：同上 stub；回 0 表示無計時器，lib 若據此分支需自行改寫。

### get_invisible
- 簽名：`int get_invisible(object ob)`
- 參數：ob 目標物件。
- 回傳：`set_invisible` 設過隱形回 1，否則 0。
- 範例：`if (get_invisible(me)) write("隱形中\n");`
- 注意：只是場景旗標，`get_scene_object` 等查詢**不會**因此排除該物件，顯示層要自己檢查。

### get_ip_name
- 簽名：`string get_ip_name(...)`
- 參數：任意（忽略）。
- 回傳：恆 `"127.0.0.1"`。
- 範例：`write(get_ip_name(me) + "\n");`
- 注意：stub，不查真連線；新程式改用標準 `query_ip_name(ob)`/`query_ip_number(ob)`。

### get_jumpin
- 簽名：`int get_jumpin(int z, int n)`
- 參數：z 場景編號；n 跳入區編號（地圖 xy 檔 `@ n = x1,y1,x2,y2`）。
- 回傳：跳入區中心打包成 `x*1000+y`；無此區回 0。
- 範例：`int p = get_jumpin(1, 2); int x = p / 1000, y = p % 1000;`
- 注意：讀 mudlib `map/xy/%03d.xy` 並快取；座標超過 999 時打包會溢位混疊，舊形狀固有限制。

### get_machine_model_number
- 簽名：`string get_machine_model_number()`
- 參數：無。
- 回傳：固定字串（舊 lib master 白名單第一項，文件化放行）。
- 範例：`string m = get_machine_model_number();`
- 注意：原 driver 回傳 CPU 型號字串供舊 lib 授權白名單比對；此為相容放行值，新程式勿用、勿拿來做授權判斷。

### get_map_max_x
- 簽名：`int get_map_max_x(int z)`
- 參數：z 場景編號。
- 回傳：`map/xy/%03d.xy` 第一行 `maxX maxY` 的 maxX；無檔或無參數回 1000。
- 範例：`int mx = get_map_max_x(1);`
- 注意：結果快取，改 xy 檔需重啟 driver 才生效。

### get_map_max_y
- 簽名：`int get_map_max_y(int z)`
- 參數：z 場景編號。
- 回傳：同上取 maxY；無檔或無參數回 1000。
- 範例：`int my = get_map_max_y(1);`
- 注意：同 `get_map_max_x`。

### get_map_object
- 簽名：`object get_map_object(int z)`
- 參數：z 場景編號。
- 回傳：`set_map_object` 登記的地圖物件；未登記或已 destruct 回 0。
- 範例：`object map = get_map_object(1);`
- 注意：舊形狀的場景→地圖物件對照表；新程式自行維護 mapping 即可。

### get_near_object
- 簽名：`object get_near_object(int z, int x, int y, int radius, int type)`
- 參數：z/x/y 中心；radius 半徑（Chebyshev 距離，即 max(|dx|,|dy|)）；type 型別位元遮罩，0 不限。
- 回傳：半徑內最近的一個物件（同距取先找到者）；無回 0，參數不足回 0。
- 範例：`object foe = get_near_object(1, 100, 100, 5, 2);`
- 注意：距離語意為推斷（Chebyshev）；新程式改用 `mmorpg_entities_in_range`。

### get_range_object
- 簽名：`object *get_range_object(int z, int x, int y, int range, int type)`
- 參數：z/x/y 中心；range Chebyshev 半徑；type 型別遮罩，0 不限。
- 回傳：範圍內物件陣列；參數不足回空陣列。
- 範例：`object *near = get_range_object(1, 100, 100, 3, 0);`
- 注意：含中心格物件本身；隱形旗標不排除（見 `get_invisible`）。

### get_range_object_2
- 簽名：`object *get_range_object_2(object ob, int range, int type)`
- 參數：ob 中心物件（用其場景座標）；range 半徑；type 型別遮罩。
- 回傳：範圍內物件陣列；參數不足回空陣列。
- 範例：`object *near = get_range_object_2(me, 3, 1);`
- 注意：同 `get_range_object`，只是中心改以物件給定；ob 不在場景時以 (0,0,0) 計。

### get_save_2
- 簽名：`mixed get_save_2(string key)`
- 參數：key 目前物件的存檔欄位名。
- 回傳：存入值；不存在回 0。
- 範例：`int kills = get_save_2("quest.kills");`
- 注意：主人識別見 `compat_save_id`；新程式改用 `mmorpg_store_get`。

### get_scene_object
- 簽名：`object *get_scene_object(int z, int x, int y [, int type [, int flag]])`
- 參數：z/x/y 位置；type 型別遮罩（0 不限）；flag=1 只查 (x,y) 所在的 10×10 區塊，省略或其他值查 3×3 區塊視野。
- 回傳：視野內物件陣列；參數不足回空陣列。
- 範例：`object *view = get_scene_object(1, 100, 100, 0);`
- 注意：flag 語意為由呼叫點推斷（地圖 reset 以 10 為步進配 flag 1）；區塊邊界以整數除法切分，負座標行為未校準。

### get_scene_object_2
- 簽名：`object *get_scene_object_2(object ob [, int type])`
- 參數：ob 中心物件；type 型別遮罩，省略為 0。
- 回傳：ob 周圍 3×3 區塊視野內物件陣列。
- 範例：`object *view = get_scene_object_2(me, 2);`
- 注意：與 `get_scene_object` 共用實作，第一參數是物件時走此形狀。

### get_valid_xy
- 簽名：`int get_valid_xy(int z, int x, int y [, int block_mask])`
- 參數：z/x/y 目標格；block_mask 舊形狀參數（實作未使用）。
- 回傳：該格未被 `set_block` 標記回打包值 `x*1000+y`，被擋或參數不足回 0。
- 範例：`if (get_valid_xy(1, x, y)) move_to(x, y);`
- 注意：不讀地圖阻擋檔、不找鄰近空格，只驗該格；座標 ≥1000 打包溢位同 `get_jumpin`。

### get_verb
- 簽名：`string get_verb()`
- 參數：無。
- 回傳：目前指令動詞字串；無指令脈絡回 0。
- 範例：`string v = get_verb();`
- 注意：GSE 形狀名稱；新程式改用標準 `query_verb()`，兩者等價。

### get_x
- 簽名：`int get_x([object ob])`
- 參數：ob 目標物件，省略或非物件時為 this_object。
- 回傳：場景 x 座標，未入場景為 0。
- 範例：`int x = get_x(me);`
- 注意：讀的是相容層場景索引，不是物件自身變數；沒 `add_to_scene`/`move_object` 過就恆 0。

### get_xy_point
- 簽名：`int get_xy_point(...)`
- 參數：任意（忽略）。
- 回傳：恆 `100100`（即打包的 100,100）。
- 範例：`int p = get_xy_point(me);`
- 注意：語意未明之 stub 固定值；移植若依賴真座標須自行改寫，勿當真值用。

### get_y
- 簽名：`int get_y([object ob])`
- 參數：同 `get_x`。
- 回傳：場景 y 座標，未入場景為 0。
- 範例：`int y = get_y(me);`
- 注意：同 `get_x`。

### get_z
- 簽名：`int get_z([object ob])`
- 參數：同 `get_x`。
- 回傳：場景編號 z，未入場景為 0。
- 範例：`int z = get_z(me);`
- 注意：同 `get_x`；z=0 也是合法場景編號，無法只靠回傳分辨未入場景。

### getoid
- 簽名：`int getoid([object ob])`
- 參數：ob 目標物件，省略為 this_object。
- 回傳：相容層配發的遞增物件編號（首次查詢時配發）；無物件回 0。
- 範例：`int oid = getoid(me);`
- 注意：編號只在本次 driver 執行期有效、重啟重編，勿存檔當永久 id。

### gone_time
- 簽名：`int gone_time(int t)`
- 參數：t 過去的 Unix 時間戳（秒）。
- 回傳：`time() - t`，即經過秒數；無參數回 0。
- 範例：`int idle = gone_time(last_action);`
- 注意：新程式直接用 `time() - t` 即可。

### have_scene_object
- 簽名：`int have_scene_object(int z, int x, int y, int type [, int flag])`
- 參數：同 `get_scene_object`，type 必填。
- 回傳：視野內有符合 type 的物件回 1，否則 0；參數不足回 0。
- 範例：`if (have_scene_object(1, x, y, 1)) write("附近有玩家\n");`
- 注意：只是 `get_scene_object` 的存在性版本。

### inside_jumpin
- 簽名：`int inside_jumpin(int z, int x, int y, int n)`
- 參數：z 場景；x/y 座標；n 跳入區編號。
- 回傳：(x,y) 落在該跳入矩形內（含邊界）回 1，否則 0；區不存在回 0。
- 範例：`if (inside_jumpin(1, x, y, 2)) write("在傳送區\n");`
- 注意：矩形來自 xy 檔 `@` 行；座標順序假設 x1≤x2、y1≤y2。

### is_god
- 簽名：`int is_god(...)`
- 參數：任意（忽略）。
- 回傳：恆 0。
- 範例：`if (is_god(me)) write("管理員\n"); // 永遠不成立`
- 注意：stub；移植時管理員判斷要改接自己的權限系統（如 `wizardp`）。

### log_file
- 簽名：`int log_file(string name, string msg)`
- 參數：name log 檔名（只取檔名部分，路徑被剝除）；msg 要附加的文字。
- 回傳：成功 1，參數不足/檔名空/寫入失敗 0。
- 範例：`log_file("quest.log", ctime(time()) + " 完成任務\n");`
- 注意：寫入 mudlib `/log/<name>`，自動建目錄；不自動加時間戳與換行。

### move_item
- 簽名：`int move_item(object who, int from, int to)`
- 參數：who 接收者；from/to 槽位範圍（含端點）。
- 回傳：配到的槽位編號；範圍內無空槽回 0。
- 範例：`int slot = move_item(me, 1, 40);`
- 注意：把 this_object 移進 who 並以 `get_d` 形狀記槽位；槽位模型為近似（只看現有物品的槽位紀錄）。新程式用 `move_object` 加自管槽位。

### move_object
- 簽名：`int move_object(object ob, int z, int x, int y, int type)`（相容形狀）；其他形狀同標準 `move_object(item, dest)`
- 參數：ob 目標物件；z/x/y 新場景座標；type 型別（寫入場景索引）。
- 回傳：相容形狀成功 1；非相容形狀轉交標準實作並回其結果。
- 範例：`move_object(me, 1, 105, 100, 1);`
- 注意：僅在相容層開啟且第二參數為 int、參數 ≥5 時走場景移動，否則是標準房間移動；混用時注意判別條件。新程式場景移動改用 `mmorpg_entity_move`。

### notify
- 簽名：`int notify(string msg, ...)`
- 參數：msg 通知內容，其餘忽略。
- 回傳：恆 1。
- 範例：`notify("系統維護通知");`
- 注意：**誠實 stub**：只記錄呼叫形狀（見 `compat_stub_log`），不送任何東西給玩家；移植時須改接 `tell_object`/`shout` 或自家協定。

### passwd_decrypt
- 簽名：`mixed passwd_decrypt(mixed a, mixed code)`
- 參數：a 舊形狀第一參數（忽略）；code 要「解密」的值。
- 回傳：原樣回傳 code；參數不足回 0。
- 範例：`string pw = passwd_decrypt(0, stored);`
- 注意：外部服務消失後的明文形狀 stub，**不是加密**；密碼儲存新程式改用 `mmorpg_password_hash`/`mmorpg_password_verify`。

### random100
- 簽名：`int random100()`
- 參數：無。
- 回傳：0–99 均勻隨機整數。
- 範例：`if (random100() < 30) write("30% 機率觸發\n");`
- 注意：GSE 百分比擲骰形狀；新程式用 `random(100)` 等價。

### range_value
- 簽名：`int range_value(int v, int lo, int hi)`
- 參數：v 值；lo/hi 上下界（順序顛倒也可）。
- 回傳：v 夾在 [lo,hi] 內的值；參數不足回 v 本身（無參數回 0）。
- 範例：`int hp = range_value(hp + heal, 0, maxhp);`
- 注意：整數夾值；浮點請自行處理。

### rawurlencode
- 簽名：`string rawurlencode(string s)`
- 參數：s 原始字串（以其位元組編碼）。
- 回傳：RFC 3986 百分比編碼字串，未保留字元 `A-Za-z0-9-_.~` 不編碼。
- 範例：`string q = rawurlencode("a b&c"); // "a%20b%26c"`
- 注意：PHP 形狀名稱；空格編成 `%20` 不是 `+`。

### record_login
- 簽名：`int record_login(object ob, string id, int flag)`
- 參數：舊形狀參數（全忽略）。
- 回傳：恆 1。
- 範例：`record_login(me, "abc123", 1);`
- 注意：原 driver 登入記帳的 no-op stub，不寫任何紀錄。

### remove_block
- 簽名：`int remove_block(int z, int x, int y)`
- 參數：z/x/y 目標格。
- 回傳：恆 1（原本沒標記也回 1）。
- 範例：`remove_block(1, x, y);`
- 注意：只清執行期標記，見 `get_block`。

### remove_from_scene
- 簽名：`int remove_from_scene([object ob])`
- 參數：ob 目標物件，省略為 this_object。
- 回傳：成功 1，無物件 0。
- 範例：`remove_from_scene(me);`
- 注意：移出場景索引但保留座標與 oid，之後 `get_x` 等仍讀得到舊座標。

### remove_item
- 簽名：`int remove_item([object ob])`
- 參數：ob 要移出的物品，省略為 this_object。
- 回傳：成功 1，無物件 0。
- 範例：`remove_item(sword);`
- 注意：把物品移出其環境並清槽位紀錄，不 destruct；物品變成無環境狀態，記得後續處置。

### send_user
- 簽名：`int send_user(mixed target, string fmt, mixed *args)` 或 `int send_user(mixed target, string fmt, ...)`
- 參數：target 玩家物件或物件陣列；fmt 格式字串；args 對應值（可打包成一個陣列或逐個傳）。格式碼：`%c` 1 byte、`%w` u16 小端、`%d` u32 小端、`%s` GBK 位元組加 NUL、`%%` 百分號本身，其餘 `%x` 以 1 byte 處理，非格式字元原樣輸出。
- 回傳：編碼後 payload 位元組數（不是成功送達數）。
- 範例：`send_user(me, "%c%d%s", ({ 1, 1000, "你好" }));`
- 注意：**協定 stub 的邊界**：payload 會原樣送到 target 的 session（無 framing、無加密），舊 client 協定形狀未知，不能假裝相容；呼叫形狀記錄於 `compat_stub_log`。新程式改用 `mmorpg_conn_send`/`mmorpg_proto_encode`。

### set_block
- 簽名：`int set_block(int z, int x, int y)`
- 參數：z/x/y 目標格。
- 回傳：恆 1。
- 範例：`set_block(1, x, y);`
- 注意：執行期阻擋標記，重啟消失；見 `get_block`。

### set_d
- 簽名：`mixed set_d(object ob, mixed value)` 或 `mixed set_d(object ob, string key, mixed value)`
- 參數：ob 目標物件；兩參數形狀寫預設欄位 `"d"`，三參數形狀寫指定 key。
- 回傳：寫入的值；參數不足回 0。
- 範例：`set_d(item, 5); set_d(me, "title", "俠客");`
- 注意：與 `get_d` 配對；兩種形狀並存是舊呼叫點實況，新程式勿學。

### set_effect
- 簽名：`int set_effect(object ob, int id, int value)`
- 參數：ob 目標物件；id 效果編號；value 值。
- 回傳：恆 1。
- 範例：`set_effect(me, 12, 30);`
- 注意：只存值不計時，到期清除要 lib 自己做（`call_out`）。

### set_effect_2
- 簽名：`int set_effect_2(object ob, int id, int value [, int flag])`
- 參數：同 `set_effect`，多一個舊形狀 flag（實作忽略）。
- 回傳：恆 1。
- 範例：`set_effect_2(me, 12, 30, 1);`
- 注意：與 `set_effect` 共用同一張表，`get_effect` 讀得到。

### set_effect_dbase
- 簽名：`int set_effect_dbase(object ob, mapping m)`
- 參數：ob 目標物件；m 要存的效果 mapping。
- 回傳：恆 1。
- 範例：`set_effect_dbase(me, ([ 12: 30 ]));`
- 注意：整份取代舊 mapping，不合併。

### set_invisible
- 簽名：`int set_invisible(object ob, int flag)`
- 參數：ob 目標物件；flag 非 0 為隱形。
- 回傳：恆 1。
- 範例：`set_invisible(me, 1);`
- 注意：只設旗標，查詢不排除，見 `get_invisible`。

### set_map_object
- 簽名：`int set_map_object(object map_ob, int z)`
- 參數：map_ob 地圖物件；z 場景編號。
- 回傳：恆 1。
- 範例：`set_map_object(this_object(), 1);`
- 注意：與 `get_map_object` 配對；同一 z 重複登記直接覆蓋。

### set_save_2
- 簽名：`mixed set_save_2(string key, mixed value)`
- 參數：key 目前物件的存檔欄位名；value 值。
- 回傳：寫入的值；參數不足回 0。
- 範例：`set_save_2("quest.stage", 3);`
- 注意：主人識別見 `compat_save_id`；新程式改用 `mmorpg_store_put`。

### set_x
- 簽名：`int set_x([object ob,] int x)`
- 參數：可只給 x（作用於 this_object）或給 ob 與 x；實作取最後一個參數為座標。
- 回傳：設定後的 x；無物件回 0。
- 範例：`set_x(me, 105);`
- 注意：只改座標不改場景成員狀態，未入場景者改了也不會被查詢到；移動請用 `add_to_scene`/`move_object` 相容形狀。

### set_y
- 簽名：`int set_y([object ob,] int y)`
- 參數：同 `set_x`。
- 回傳：設定後的 y；無物件回 0。
- 範例：`set_y(me, 100);`
- 注意：同 `set_x`。

### set_z
- 簽名：`int set_z([object ob,] int z)`
- 參數：同 `set_x`。
- 回傳：設定後的 z；無物件回 0。
- 範例：`set_z(me, 2);`
- 注意：換場景只改 z 不重建索引時查詢可能不一致，換圖請用 `add_to_scene`。

### short_time
- 簽名：`string short_time([int t])`
- 參數：t Unix 時間戳，省略或 ≤0 用現在。
- 回傳：`"yyyy-MM-dd HH:mm:ss"` 字串，固定 UTC+8。
- 範例：`write(short_time() + "\n");`
- 注意：時區寫死 +8，不隨伺服器設定；新程式改用 `strftime`。

### short_time_2
- 簽名：`string short_time_2()`
- 參數：無（忽略傳入值）。
- 回傳：現在時間 `"yyyyMMddHHmmss"`，固定 UTC+8。
- 範例：`string stamp = short_time_2();`
- 注意：同 `short_time`，適合當檔名時間戳的舊形狀。

### sizeof_inventory
- 簽名：`int sizeof_inventory(object ob [, int from, int to])`
- 參數：ob 持有者；from/to 舊槽位範圍（可選）。
- 回傳：ob 內未 destruct 物品數；給範圍時上限夾為 `to-from+1`。
- 範例：`int n = sizeof_inventory(me);`
- 注意：槽位範圍只是近似夾值，不是真槽位計數；新程式用 `sizeof(all_inventory(ob))`。

### sizeof_xy_point
- 簽名：`int sizeof_xy_point(...)`
- 參數：任意（忽略）。
- 回傳：恆 0。
- 範例：`int n = sizeof_xy_point(1);`
- 注意：語意未明 stub，與 `get_xy_point` 同組。

### strchr
- 簽名：`int strchr(string s, mixed c [, int start])`
- 參數：s 字串；c 字元（字串取首字或 int 碼位）；start 起始索引，-1 表示找最後一個。
- 回傳：索引（0 起），找不到回 -1。
- 範例：`int i = strchr("/obj/sword", "/", -1); // 4`
- 注意：C 形狀名稱；start=-1 找最後出現是舊 lib 實況。新程式改用 `strsrch`。

### strlwr
- 簽名：`string strlwr(string s)`
- 參數：s 字串，無參數視為空字串。
- 回傳：全小寫字串。
- 範例：`string s = strlwr("AbC"); // "abc"`
- 注意：新程式改用標準 `lower_case`。

### strupr
- 簽名：`string strupr(string s)`
- 參數：s 字串，無參數視為空字串。
- 回傳：全大寫字串。
- 範例：`string s = strupr("aBc"); // "ABC"`
- 注意：新程式改用標準 `upper_case`。

### tell_user
- 簽名：`int tell_user(mixed target, string fmt, ...)`
- 參數：target 玩家或陣列；fmt 與其餘為舊形狀（只記錄，不編碼不送出）。
- 回傳：恆 1。
- 範例：`tell_user(me, "你好\n");`
- 注意：**誠實 stub**，與 `notify` 同級：只記錄形狀不送訊息。移植改接 `tell_object`。

### time2
- 簽名：`int time2()`
- 參數：無。
- 回傳：現在 Unix 時間戳（秒）。
- 範例：`int now = time2();`
- 注意：與標準 `time()` 等價，新程式用 `time()`。

### write_user
- 簽名：`int write_user(mixed target, string fmt, mixed *args)` 或逐個參數形狀
- 參數：同 `send_user`（target、格式字串、值）。
- 回傳：恆 1（不像 `send_user` 回位元組數）。
- 範例：`write_user(me, "%c%s", ({ 2, "訊息" }));`
- 注意：編碼與送出邊界同 `send_user`：payload 原樣送 session，無舊協定 framing。

## FFI 原生擴充（18 支）

呼叫原生函式庫（.so/.dll/.dylib）的低階介面，形狀對齊 FluffOS FFI package。**型別碼**：0=void、1=int8、2=uint8、3=int16、4=uint16、5=int32、6=uint32、7=int64、8=uint64、9=float、10=double、11=pointer。整數類在呼叫邊界以 64 位元傳遞、回傳時依型別截斷；float/double 皆以 double 傳遞。`ffi_call` 支援 0–4 個參數的組合。**安全**：master 若定義 `valid_ffi(string op, mixed arg, object caller)`，`ffi_load` 與 `ffi_peek` 會先問它，回傳非真值（或 promise）即丟錯拒絕；沒定義則放行——正式服應定義它。FFI 能讀寫任意記憶體、呼叫任意原生碼，寫錯會直接 crash driver，只給可信 lib 用。

### ffi_address
- 簽名：`int ffi_address(buffer buf)`
- 參數：buf 非空 buffer。
- 回傳：buf 資料的原生位址（pin 住不被 GC 移動）；buf 非 buffer 或空回 0。
- 範例：`int addr = ffi_address(buf);`
- 注意：pin 在 `ffi_free(buf)` 前持續有效；位址只在本次執行有效，勿存檔。

### ffi_alloc
- 簽名：`buffer ffi_alloc(int size)`
- 參數：size 位元組數，0–104857600（100MB）。
- 回傳：指定大小的零初始化 buffer；大小非法丟錯。
- 範例：`buffer buf = ffi_alloc(64);`
- 注意：本質是 LPC buffer，配合 `ffi_write`/`ffi_read`/`ffi_address` 用；用完 `ffi_free` 釋放 pin。

### ffi_call
- 簽名：`mixed ffi_call(int fn, mixed *args)`
- 參數：fn 為 `ffi_prepare` 回傳的函式 id；args 參數陣列，個數須與 prepare 宣告一致。pointer 型參數可傳 buffer（自動 pin 取位址）或 int 位址。
- 回傳：依宣告回傳型別：void 回 0，float/double 回 float，pointer 回 int 位址，整數回截斷後的 int。
- 範例：`float r = ffi_call(sqrt_fn, ({ 2.0 }));`
- 注意：函式 id 無效、函式庫已 unload、參數個數不符皆丟錯；參數組合超過 4 個不支援。原生碼 crash 無法攔截。

### ffi_callback
- 簽名：`int ffi_callback(function fn)`
- 參數：fn LPC 函式，形狀固定為 qsort 式比較器 `int fn(int a, int b)`（兩參數為原生位址）。
- 回傳：callback id。
- 範例：`int cb = ffi_callback((: my_cmp :));`
- 注意：fn 丟錯時比較結果以 0 計（吞錯），除錯時留意；目前只支援比較器形狀。

### ffi_callback_addr
- 簽名：`int ffi_callback_addr(int cb)`
- 參數：cb 為 `ffi_callback` 回傳的 id。
- 回傳：可傳給原生碼的函式指標位址；id 無效丟錯。
- 範例：`ffi_call(qsort_fn, ({ buf, 10, 4, ffi_callback_addr(cb) }));`
- 注意：callback 釋放後位址失效，原生碼若還持有會 crash。

### ffi_callback_free
- 簽名：`void ffi_callback_free(int cb)`
- 參數：cb callback id。
- 回傳：無（0）。
- 範例：`ffi_callback_free(cb);`
- 注意：callback 正在被原生碼呼叫中（dispatch 中）時丟錯拒絕釋放。

### ffi_error
- 簽名：`string ffi_error()`
- 參數：無。
- 回傳：最近一次 `ffi_load` 失敗訊息；無錯誤回空字串。
- 範例：`if (!lib) write(ffi_error() + "\n");`
- 注意：只有 load 失敗會寫入，其他錯誤以丟錯呈現。

### ffi_free
- 簽名：`void ffi_free(buffer buf)`
- 參數：buf 要釋放的 buffer。
- 回傳：無（0）。
- 範例：`ffi_free(buf);`
- 注意：解除 pin 並清零內容；之後先前取得的位址不可再用。非 buffer 參數靜默忽略。

### ffi_load
- 簽名：`int ffi_load(string name)`
- 參數：name 函式庫名或路徑；空字串表示載入系統 C 函式庫（依平台試 libm/libc/libSystem/msvcrt/ucrtbase）。
- 回傳：函式庫 id；載入失敗回 0 並設 `ffi_error`。
- 範例：`int lib = ffi_load("");`
- 注意：master 有 `valid_ffi` 時先經它核准（op=`"load"`）；同一函式庫重複 load 會拿到不同 id。

### ffi_peek
- 簽名：`buffer ffi_peek(int addr, int size)`
- 參數：addr 原生位址；size 位元組數（0–1048576），-1 表示讀到 NUL 為止的 C 字串（上限 1MB，不含 NUL）。
- 回傳：複製出的 buffer。
- 範例：`buffer s = ffi_peek(ptr, -1);`
- 注意：master 有 `valid_ffi` 時先核准（op=`"peek"`）；addr=0 或 size 超界丟錯。位址錯誤會 crash，務必確認來源。

### ffi_prepare
- 簽名：`int ffi_prepare(int lib, string name, int ret_type, int *arg_types)`
- 參數：lib 函式庫 id；name 符號名；ret_type 回傳型別碼；arg_types 參數型別碼陣列。
- 回傳：函式 id。
- 範例：`int fn = ffi_prepare(lib, "sqrt", 10, ({ 10 }));`
- 注意：符號找不到丟錯（會順帶試 libm/libc 伴隨庫）；型別碼非法丟錯。宣告與真實簽名不符是未定義行為。

### ffi_read
- 簽名：`mixed ffi_read(buffer buf, int offset, int type)`
- 參數：buf buffer；offset 位元組偏移；type 型別碼（1–11）。
- 回傳：該處的值，float/double 型回 float，其餘回 int（pointer 以 int64 讀）。
- 範例：`int v = ffi_read(buf, 0, 5);`
- 注意：越界丟錯；位元組序為主機序（小端平台即小端）。

### ffi_sizeof
- 簽名：`int ffi_sizeof(int type)`
- 參數：type 型別碼 0–11。
- 回傳：該型別位元組數（void 為 0）。
- 範例：`int n = ffi_sizeof(10); // 8`
- 注意：型別碼非法丟錯。

### ffi_status
- 簽名：`mapping ffi_status()`
- 參數：無。
- 回傳：mapping，鍵 `libraries`、`functions`、`callbacks` 為目前登記數量。
- 範例：`write(sprintf("%O\n", ffi_status()));`
- 注意：診斷用；數量只增不減（unload/free 後才減）。

### ffi_struct_layout
- 簽名：`mixed *ffi_struct_layout(int *field_types)`
- 參數：field_types 各欄位型別碼陣列（元素須為 int）。
- 回傳：`({ 總大小, ({ 各欄位偏移... }) })`，依自然對齊（欄位對齊其大小、總大小對齊最大欄位）。
- 範例：`mixed *lay = ffi_struct_layout(({ 2, 5 })); // ({ 8, ({ 0, 4 }) })`
- 注意：只算佈局不建 buffer；配合 `ffi_alloc(總大小)` 與 `ffi_write` 組 struct。

### ffi_symbol
- 簽名：`int ffi_symbol(int lib, string name)`
- 參數：lib 函式庫 id；name 符號名。
- 回傳：符號位址；找不到回 0。lib id 無效丟錯。
- 範例：`int p = ffi_symbol(lib, "malloc");`
- 注意：只取位址不宣告簽名；要呼叫請用 `ffi_prepare`。

### ffi_unload
- 簽名：`void ffi_unload(int lib)`
- 參數：lib 函式庫 id。
- 回傳：無（0）。
- 範例：`ffi_unload(lib);`
- 注意：有 FFI 呼叫進行中時丟錯；unload 後該庫 prepare 出的函式再 `ffi_call` 會丟錯。id 不存在靜默忽略。

### ffi_write
- 簽名：`void ffi_write(buffer buf, int offset, int type, mixed value)`
- 參數：buf buffer；offset 偏移；type 型別碼；value 值（整數/浮點依型別寫入）。
- 回傳：無（0）。
- 範例：`ffi_write(buf, 0, 5, 42);`
- 注意：越界丟錯；值超出型別範圍會截斷。

## Parser（8 支）

FluffOS parser package 形狀：物件登記動詞規則，`parse_sentence` 把玩家句子依規則比對，成功後依序呼叫該物件的 `can_<verb>_<tokens>`、`direct_<verb>_<tokens>`（把關，回傳非真即不成立）與 `do_<verb>_<tokens>`（執行，回傳不影響成立與否）；token 以小寫底線串接，如規則 `"OBJ"` 對應 `do_get_obj`，空規則對應 `do_look`。規則 token：`OBJ`（以 id 比對的物件）、`LIV`（活物，另查 `is_living()`）、`WRD`（單字）、`STR`（剩餘整串）、其他字面字須逐字相符。物件比對用其 `parse_command_id_list()` 或 `id(word)`。

### parse_add_rule
- 簽名：`void parse_add_rule(string verb, string pattern)`
- 參數：verb 動詞；pattern token 串，如 `"OBJ"`、`"OBJ in OBJ"`，空字串表示無賓語。
- 回傳：無（0）。
- 範例：`parse_add_rule("get", "OBJ");`
- 注意：規則登記在 this_object 上；同一 verb+pattern 重複加只存一份；pattern 省略視為空字串。

### parse_add_synonym
- 簽名：`void parse_add_synonym(string synonym, string verb)`
- 參數：synonym 同義動詞；verb 已登記規則的原動詞。
- 回傳：無（0）。
- 範例：`parse_add_synonym("take", "get");`
- 注意：verb 尚未登記任何規則時丟錯，先 `parse_add_rule` 再加同義詞。

### parse_dump
- 簽名：`string parse_dump()`
- 參數：無。
- 回傳：全部物件的規則清單字串，每行 `物件名: verb pattern`。
- 範例：`write(parse_dump());`
- 注意：除錯用，含所有物件而非只有自己。

### parse_init
- 簽名：`void parse_init()`
- 參數：無。
- 回傳：無（0）。
- 範例：`void create() { parse_init(); parse_add_rule("look", ""); }`
- 注意：為 this_object 建立規則表（`parse_add_rule` 也會自動建），呼叫與否不影響功能，保留 FluffOS 形狀相容。

### parse_my_rules
- 簽名：`string *parse_my_rules(object ob, string verb)`
- 參數：ob 目標物件；verb 動詞（同義詞會先換成原動詞）。
- 回傳：該動詞的 pattern 陣列；物件無規則表或動詞未登記回 0。
- 範例：`string *rules = parse_my_rules(this_object(), "get");`
- 注意：第一參數非物件時退回 this_object。

### parse_refresh
- 簽名：`void parse_refresh()`
- 參數：無。
- 回傳：無（0）。
- 範例：`parse_refresh();`
- 注意：FluffOS 用來重建 parser 快取；LithosNet 無此快取，no-op 相容形狀。

### parse_remove
- 簽名：`void parse_remove(string verb)`
- 參數：verb 要移除的動詞。
- 回傳：無（0）。
- 範例：`parse_remove("get");`
- 注意：移除該動詞全部規則；指向它的同義詞不清除，之後用同義詞解析會找不到規則回 0。

### parse_sentence
- 簽名：`int parse_sentence(string sentence [, int flag [, object *objects]])`
- 參數：sentence 玩家輸入句；flag 舊形狀（未使用）；objects 可比對的物件清單，省略用 this_object 的 inventory。
- 回傳：比對成立並執行回 1；無規則、比對失敗、`can_`/`direct_` 把關不過、或處理函式丟錯回 0。
- 範例：`int ok = parse_sentence("get sword", 0, all_inventory(environment(me)));`
- 注意：規則依登記順序試，整句須完全消耗；只有 `can_`/`direct_` 通過卻沒有 `do_` 函式時丟錯（`*Parse accepted, but no do_* function found.`），不回 0。

## 正規表示式 PCRE（14 支）

FluffOS PCRE package 形狀，底層以 .NET Regex 實作（PCRE 相容程度以 mudlib 常用形狀為準，非完整 PCRE）。旗標可傳 mapping 或 int 位元：mapping 鍵 `caseless`、`multiline`、`dotall`、`extended`、`anchored`、`partial`、`offset`、`match_limit`、`no_ucp`、`extra_match_word`、`replace_global`、`replace_literal`、`glob` 等，未知鍵丟錯；int 旗標位元 16=caseless、17=multiline、18=dotall、20=extended、21=anchored、22=no_ucp。編譯結果有快取；比對有逾時保護（一般 2 秒，`match_limit` 時 50 毫秒），逾時丟錯 `pcre: match limit exceeded`。

### pcre_assoc
- 簽名：`mixed *pcre_assoc(string text, string *patterns, mixed *tokens [, mixed def [, mapping|int flags]])`
- 參數：text 原文；patterns 樣式陣列；tokens 與 patterns 等長的對應標記陣列；def 未比對片段的標記（省略 0）；flags 旗標。
- 回傳：`({ 片段陣列, 標記陣列 })`，兩陣列等長，原文被切成未比對段與比對段交錯。
- 範例：`mixed *r = pcre_assoc("a1b2", ({ "[0-9]" }), ({ "NUM" }), "TXT");`
- 注意：每步取最早出現的比對，同位置取最長；patterns 與 tokens 長度不符或 pattern 非字串丟錯。

### pcre_cache
- 簽名：`mapping pcre_cache()`
- 參數：無。
- 回傳：mapping，鍵為已快取的 pattern 字串、值恆 1。
- 範例：`write(sprintf("%O\n", pcre_cache()));`
- 注意：除錯用；快取不主動淘汰。

### pcre_cache_pattern
- 簽名：`int pcre_cache_pattern(string pattern)`
- 參數：pattern 要預編譯的樣式。
- 回傳：恆 1。
- 範例：`pcre_cache_pattern("^\\w+$");`
- 注意：pattern 不合法時在此丟錯，可用來啟動時先驗證；無旗標版本。

### pcre_config
- 簽名：`mapping pcre_config()`
- 參數：無。
- 回傳：mapping，含 `version`（`"10.43"`）、`unicode`（1）、`jit`（1）、`match_limit`（10000000）。
- 範例：`mapping cfg = pcre_config();`
- 注意：相容形狀回報值，底層是 .NET Regex 不是真 PCRE 函式庫。

### pcre_convert
- 簽名：`string pcre_convert(string pattern, mapping flags)`
- 參數：pattern 來源樣式；flags 須含真值的 `glob` 鍵。
- 回傳：glob 轉成的 regex 字串（`*`→`.*`、`?`→`.`，其餘跳脫，前後加 `^`/`$`）。
- 範例：`string re = pcre_convert("*.txt", ([ "glob": 1 ])); // "^.*\\.txt$"`
- 注意：只支援 glob 轉換，沒給 `glob` 旗標丟錯。

### pcre_extract
- 簽名：`mixed *pcre_extract(string text, string pattern [, int named [, mapping|int flags]])`
- 參數：text 原文；pattern 樣式；named 非 0 時在結果尾端附具名群組 mapping；flags 旗標。
- 回傳：各捕捉群組字串陣列（依 pattern 出現順序，含具名群組）；無群組時回 `({ 整段比對 })`；不比對回空陣列。
- 範例：`string *g = pcre_extract("hp=30", "hp=([0-9]+)"); // ({ "30" })`
- 注意：未參與比對的群組以空字串占位。

### pcre_flags
- 簽名：`mapping pcre_flags()`
- 參數：無。
- 回傳：空 mapping。
- 範例：`mapping f = pcre_flags();`
- 注意：相容形狀 stub，不回報旗標常數表；旗標用法見本節開頭。

### pcre_get_substrings
- 簽名：`string *pcre_get_substrings(...)`
- 參數：任意（忽略）。
- 回傳：恆空陣列。
- 範例：`string *s = pcre_get_substrings();`
- 注意：相容形狀 stub；取群組請用 `pcre_extract`/`pcre_match_all`。

### pcre_info
- 簽名：`mapping pcre_info(string pattern)`
- 參數：pattern 樣式（會編譯進快取）。
- 回傳：mapping，含 `captures`（群組數）、`names`（具名群組名→編號 mapping）、`jit`（1）。
- 範例：`mapping info = pcre_info("(?<y>[0-9]{4})-([0-9]{2})");`
- 注意：pattern 不合法丟錯。

### pcre_match
- 簽名：`int pcre_match(string text, string pattern [, mapping|int flags])` 或 `string *pcre_match(string *texts, string pattern, int invert [, mapping|int flags])`
- 參數：第一形狀 text 原文、pattern 樣式、flags 旗標（支援 `offset` 起始位置、`anchored` 須在 offset 處比對、`partial` 前綴部分比對、`extra_match_word` 前後須非英數、`no_ucp` 把 `\d`/`\w` 限為 ASCII）；第二形狀 texts 字串陣列、invert=2 時反選。
- 回傳：第一形狀比對成功 1、失敗 0；第二形狀回符合（或反選後）的元素陣列。
- 範例：`if (pcre_match(name, "^[A-Za-z]+$")) write("純英文名\n");`
- 注意：`offset` 超過字串長度回 0；一般字串比對也可用標準 `regexp`，PCRE 版旗標較多。

### pcre_match_all
- 簽名：`mixed *pcre_match_all(string text, string pattern [, mapping|int flags])`
- 參數：text 原文（上限 100000 字元，超過丟錯）；pattern 樣式；flags 旗標。
- 回傳：每個比對一列的陣列，列為 `({ 整段, 群組1, ... })`；尾端未參與的群組截掉，中間未參與者以空字串占位。
- 範例：`mixed *rows = pcre_match_all("a1 b2", "([a-z])([0-9])");`
- 注意：`match_limit` 旗標值小於 100 且原文長於 20 字元時直接丟錯（近似語意）。

### pcre_replace
- 簽名：`string pcre_replace(string text, string pattern, string replacement [, mapping|int flags])` 或 replacement 為 `string *`
- 參數：text 原文；pattern 樣式；replacement 字串（支援 `$1` 等群組引用）或與群組數等長的字串陣列（逐群組取代）；flags 含 `replace_global`（預設全域取代，設假值只換第一個）、`replace_literal`（replacement 不解讀 `$`）。
- 回傳：取代後字串；不比對回原文。
- 範例：`string s = pcre_replace("hp=30", "([0-9]+)", "[$1]"); // "hp=[30]"`
- 注意：陣列形狀只處理第一個比對，群組數與陣列長度不符丟錯；replacement 非字串/陣列丟錯。

### pcre_replace_callback
- 簽名：`string pcre_replace_callback(string text, string pattern, mixed callback [, mixed ob [, mapping|int flags]])`
- 參數：text 原文；pattern 樣式；callback 為 function 或函式名字串；ob 函式名形狀的目標物件或檔名（省略為 this_object）；flags 旗標。
- 回傳：取代後字串。
- 範例：`string s = pcre_replace_callback("a1", "([0-9])", (: upper_num :));`
- 注意：callback 對**每個捕捉群組**各呼叫一次，參數 `(群組文字, 群組索引0起)`，回傳值取代該群組；無群組的比對不呼叫、原樣保留。callback 形狀不合法丟錯。

### pcre_version
- 簽名：`string pcre_version()`
- 參數：無。
- 回傳：恆 `"10.43"`。
- 範例：`write(pcre_version() + "\n");`
- 注意：相容形狀回報值，底層為 .NET Regex。

## Promise/非同步（23 支）

FluffOS async/promise package 形狀。promise 狀態碼：0=pending（未定）、1=fulfilled（成功）、2=rejected（失敗）、3=cancelled（取消）。async 函式本體擁有的 promise（body-owned）只能由函式 return/throw/取消來 settle，手動 `promise_resolve`/`promise_reject` 會丟錯。handler 透過 microtask 佇列非同步執行，不會在 settle 當下同步跑。

### async_getdir
- 簽名：`promise async_getdir(string path)` 或 `int async_getdir(string path, function callback)`
- 參數：path mudlib 內目錄路徑；callback 可選，給了走 callback 形狀。
- 回傳：無 callback 回 promise，成功值為檔名陣列（只含檔名，不含路徑）；有 callback 回 0，完成時以結果呼叫 callback。
- 範例：`promise p = async_getdir("/data");`
- 注意：失敗時 promise 以空陣列 reject（callback 形狀收到空陣列）；路徑以 mudlib 目錄為根拼接。

### async_info
- 簽名：`mixed async_info([int summary])`
- 參數：summary 真值回摘要，省略或假值回明細。
- 回傳：摘要為 mapping（`suspended` 掛起幀數、`microtasks`/`pending_deliveries` 待處理數、`drain_budget`/`drain_eval_budget`、`drain_yields`、`drain_arms_loop`）；明細為掛起幀陣列，每列 mapping 含 `object`、`function`、`program`、`promise`、`awaiting`、`ready`、`id`、`file`、`line`。
- 範例：`write(sprintf("%O\n", async_info(1)));`
- 注意：除錯/監控用；`line` 目前恆 1、`acatch_depth` 恆 0，是相容形狀占位。

### async_read
- 簽名：`promise async_read(string path)` 或 `int async_read(string path, function callback)`
- 參數：path mudlib 內檔案路徑；callback 可選。
- 回傳：無 callback 回 promise，成功值為檔案內容字串（位元組原樣）；有 callback 回 0。
- 範例：`promise p = async_read("/data/save.dat");`
- 注意：讀取在背景執行緒做、結果經 microtask 送回；失敗 promise 以 -1 reject（callback 收到 -1）。

### async_write
- 簽名：`promise async_write(string path, string data [, int overwrite])` 或 callback 形狀（callback 放最後一個參數）
- 參數：path 路徑；data 內容；overwrite 真值覆寫，否則附加（append）；callback 可選。
- 回傳：無 callback 回 promise，成功值 0；有 callback 回 0。
- 範例：`promise p = async_write("/log/x.log", "hello\n");`
- 注意：目錄不存在會自動建立；失敗以 -1 reject。callback 判定看最後一個參數是否 function。

### async_yield
- 簽名：`promise async_yield()`
- 參數：無。
- 回傳：一個稍後自動 resolve（值 0）的 promise，供 async 函式 await 讓出執行。
- 範例：`await async_yield();`
- 注意：待處理 yield 上限 100000，超過丟錯；一般 async 函式內用即可，勿在同步脈絡空轉等待。

### break_cycles
- 簽名：`int break_cycles(mixed value)`
- 參數：value 任意值（陣列/mapping/class/function/promise 等複合值）。
- 回傳：切斷的循環參照數。
- 範例：`int n = break_cycles(data);`
- 注意：原地修改：循環參照處換成 0（mapping 鍵循環則移除該筆）；defer 函式與 coroutine 自身 promise 不切。存檔序列化前可用來清循環。

### call_out_promise
- 簽名：`promise call_out_promise(float|int delay [, mixed value])`
- 參數：delay 延遲秒數（可小數）；value resolve 值，省略 0。
- 回傳：delay 後 fulfilled 的 promise。
- 範例：`await call_out_promise(1.5, "done");`
- 注意：以背景計時器加 microtask 送達，精度為一般計時器等級；物件 destruct 不取消它。

### defer
- 簽名：`void defer(function fn)`
- 參數：fn 要延後執行的函式。
- 回傳：無（0）。
- 範例：`defer((: cleanup :));`
- 注意：登記在目前函式幀，函式結束（return/throw）時執行；無目前函式或 fn 非 function 丟錯。

### has_cycle
- 簽名：`int has_cycle(mixed value)`
- 參數：value 任意值。
- 回傳：含循環參照回 1，否則 0。
- 範例：`if (has_cycle(data)) break_cycles(data);`
- 注意：只偵測不修改；共用但無循環的子結構（DAG）不算循環。

### promise_all
- 簽名：`promise promise_all(mixed *items)`
- 參數：items promise 與一般值混合陣列（一般值視為已 resolve）。
- 回傳：全部成功後 fulfilled，值為依輸入順序的結果陣列；任一失敗立即以該理由 reject（不等其餘）；空陣列立即 fulfilled 空陣列。
- 範例：`promise p = promise_all(({ async_read("/a"), async_read("/b") }));`
- 注意：items 非陣列丟錯；輸入 promise 被 GC 回收視為以 `"*promise input was collected"` reject。

### promise_all_settled
- 簽名：`promise promise_all_settled(mixed *items)`
- 參數：同 `promise_all`。
- 回傳：全部 settle 後 fulfilled，值為每項一列 mapping：成功 `([ "status": 1, "value": v ])`，失敗/取消 `([ "status": 2或3, "reason": r ])`；空陣列 fulfilled 空陣列。
- 範例：`promise p = promise_all_settled(({ p1, p2 }));`
- 注意：本身不因輸入失敗而 reject。

### promise_any
- 簽名：`promise promise_any(mixed *items)`
- 參數：同 `promise_all`。
- 回傳：第一個成功者 fulfilled（值為其結果）；全部失敗才 reject，理由為各理由陣列；空陣列立即 reject（理由 `"promise_any: no promises"`）。
- 範例：`promise p = promise_any(({ fast, slow }));`
- 注意：取消（狀態 3）計入失敗。

### promise_cancel
- 簽名：`int promise_cancel(promise p)`
- 參數：p async 函式本體擁有的 promise。
- 回傳：成功發出取消回 1；已 settle 回 0。
- 範例：`promise_cancel(task);`
- 注意：p 非 async 本體擁有丟錯；取消後該 promise 以狀態 3 settle，理由為取消訊息字串。

### promise_catch
- 簽名：`promise promise_catch(promise p, function on_rejected)`
- 參數：p promise；on_rejected 失敗處理函式（收理由，回傳值成為新 promise 結果）。
- 回傳：新 promise。
- 範例：`promise q = promise_catch(p, (: handle_error :));`
- 注意：等價 `promise_then(p, 0, on_rejected)`；p 非 promise 或 handler 非 function 丟錯。

### promise_create
- 簽名：`promise promise_create()`
- 參數：無。
- 回傳：新的 pending promise。
- 範例：`promise p = promise_create(); promise_resolve(p, 42);`
- 注意：手動 settle 型 promise；建立後無人 settle 會一直 pending，可用 `promise_info` 查。

### promise_info
- 簽名：`mapping *promise_info()`
- 參數：無。
- 回傳：目前 pending 且有登記種類的 promise 清單，每列 mapping 含 `age`（存活秒數）、`kind`（來源種類字串）、`object`（擁有者物件或 0），依建立順序。
- 範例：`foreach (mapping m in promise_info()) write(m["kind"] + "\n");`
- 注意：會先觸發一次 GC 清理已回收者；監控/除錯用。

### promise_race
- 簽名：`promise promise_race(mixed *items)`
- 參數：同 `promise_all`。
- 回傳：第一個 settle 者決定結果（成功 fulfilled、失敗 reject，值/理由原樣）。
- 範例：`promise p = promise_race(({ work, call_out_promise(5, "timeout") }));`
- 注意：空陣列丟錯（永遠不會 settle）；輸掉的 promise 不會被自動取消。

### promise_reject
- 簽名：`promise promise_reject(promise p [, mixed reason])` 或 `promise promise_reject(mixed reason)`
- 參數：第一形狀手動 reject 既有 promise；第二形狀建立已 reject 的新 promise。reason 省略為 `"*promise rejected"`。
- 回傳：該 promise。
- 範例：`promise p = promise_reject("失敗原因");`
- 注意：已 settle、async 本體擁有、或 reason 是 promise 本身皆丟錯。

### promise_resolve
- 簽名：`promise promise_resolve(promise p [, mixed value])` 或 `promise promise_resolve(mixed value)`
- 參數：第一形狀手動 resolve 既有 promise（value 省略 0）；第二形狀建立已 fulfilled 的新 promise。
- 回傳：該 promise。
- 範例：`promise p = promise_resolve(42);`
- 注意：已 settle、async 本體擁有、或 value 是 promise 本身皆丟錯。

### promise_result
- 簽名：`mixed promise_result(promise p)`
- 參數：p promise。
- 回傳：fulfilled 的值或 rejected/cancelled 的理由；無值回 0。
- 範例：`if (promise_status(p) == 1) write(sprintf("%O\n", promise_result(p)));`
- 注意：p 仍 pending 時丟錯，先查 `promise_status`。

### promise_status
- 簽名：`int promise_status(promise p)`
- 參數：p promise。
- 回傳：狀態碼 0/1/2/3（見本節開頭）。
- 範例：`int st = promise_status(p);`
- 注意：p 非 promise 丟錯。

### promise_then
- 簽名：`promise promise_then(promise p [, function on_fulfilled [, function on_rejected]])`
- 參數：p promise；on_fulfilled 成功處理（收值）；on_rejected 失敗處理（收理由）；handler 可給 0/undefined 表示透傳。
- 回傳：新 promise，結果為 handler 回傳值（handler 回 promise 則跟隨它 settle）。
- 範例：`promise q = promise_then(p, (: show_result :), (: show_error :));`
- 注意：handler 在 microtask 中執行；handler 丟錯使新 promise reject。

### promisep
- 簽名：`int promisep(mixed value)`
- 參數：value 任意值。
- 回傳：是 promise 回 1，否則 0。
- 範例：`if (promisep(x)) await x;`
- 注意：型別判斷用，與 `intp`/`stringp` 同組。
