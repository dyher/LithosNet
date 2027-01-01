# LithosNet efun 高頻詳細（第一批）

> 繁體中文。格式：簽名／參數／回傳／範例／注意。
> 全量索引見 [efun索引.md](efun索引.md)，共 636 個；本批詳細 48 個高頻，其餘批次補齊。
> 參考 Neolith／FluffOS 文件形狀，行為以 LithosNet 實作為準，差異明說。

## 物件與互動

### write
- 簽名：`void write(string msg)`
- 參數：msg 要送給目前玩家（this_player）的文字。
- 回傳：無。
- 範例：`write("你好，歡迎來到世界。\n");`
- 注意：無 this_player 時不送；換行自己加。

### say
- 簽名：`void say(string msg [, object exclude])`
- 參數：msg 送給同房間其他人；exclude 可排除一個物件或陣列。
- 範例：`say(this_player()->query_name() + "走了進來。\n");`
- 注意：說話者自己不會收到。

### tell_object
- 簽名：`void tell_object(object ob, string msg)`
- 範例：`tell_object(target, "有人拍了你的肩膀。\n");`
- 注意：ob 必須是互動物件才看得到。

### shout
- 簽名：`void shout(string msg)`
- 範例：`shout("【系統】伺服器即將維護。\n");`
- 注意：全服廣播，慎用，頻繁呼叫會洗頻。

### this_player / this_object / previous_object
- 簽名：`object this_player()`、`object this_object()`、`object previous_object([int n])`
- 範例：`object me = this_player(); if (!me) return 0;`
- 注意：heart_beat／call_out 裡 this_player 可能為 0，務必檢查。

### environment
- 簽名：`object environment([object ob])`
- 範例：`object room = environment(this_player());`
- 注意：ob 省略時指 this_object；回傳 0 表示不在任何房間。

### all_inventory / present
- 簽名：`object *all_inventory([object ob])`、`object present(string id [, object ob])`
- 範例：`object sword = present("sword", this_player());`
- 注意：present 依 id() 比對，找不到回 0。

### move_object
- 簽名：`void move_object(object item, mixed dest)`（相容層亦有同名形狀）
- 範例：`move_object(sword, this_player());`
- 注意：dest 可為物件或檔名；移動失敗檢查環境是否接受。

### clone_object / destruct / new
- 簽名：`object clone_object(string file)`、`void destruct(object ob)`、`object new(string file, ...)`
- 範例：`object potion = clone_object("/obj/potion");`
- 注意：destruct 後物件失效，勿再引用；new 適合 class 形狀。

### call_out / remove_call_out / find_call_out
- 簽名：`int call_out(string func, int delay, ...)`、`int remove_call_out(string func)`
- 範例：`call_out("respawn", 60);`
- 注意：delay 單位秒；物件 destruct 後 call_out 不執行。

### set_heart_beat
- 簽名：`int set_heart_beat(int flag)`
- 範例：`set_heart_beat(1); // 之後每心跳呼叫 heart_beat()`
- 注意：不用時關閉省效能；MMORPG 實體 tick 另見 mmorpg_tick_register。

## 字串與陣列

### sprintf
- 簽名：`string sprintf(string fmt, ...)`
- 範例：`string s = sprintf("%s Lv.%d HP %d/%d", name, lv, hp, maxhp);`
- 注意：支援 %s %d %f 與寬度對齊，格式錯會出錯訊息。

### explode / implode
- 簽名：`string *explode(string str, string sep)`、`string implode(mixed *arr, string sep)`
- 範例：`string *parts = explode("a,b,c", ","); // ({ "a","b","c" })`
- 注意：sep 為空字串行為依實作，勿依賴。

### replace_string / strlen / lower_case / upper_case / capitalize
- 範例：`string s = replace_string("hello world", "world", "LPC");`
- 注意：replace_string 可帶次數參數限制取代次數。

### sizeof / member_array / sort_array / filter_array / map_array
- 簽名：`int sizeof(mixed x)`、`int member_array(mixed item, mixed *arr)`
- 範例：`int idx = member_array("sword", ids); if (idx == -1) write("沒有。\n");`
- 注意：member_array 找不到回 -1；sizeof 對 mapping 回鍵數。

### allocate / copy / deep_copy
- 範例：`int *a = allocate(10); mapping m = ([ "hp": 100 ]); mapping n = copy(m);`
- 注意：copy 是淺拷貝，巢狀結構用 deep_copy。

## Mapping

### keys / values / map_delete / mapp
- 範例：`mapping m = ([ 501: 3, "name": "藥水" ]); foreach (mixed k in keys(m)) write(k + "\n");`
- 注意：鍵可為數字 id（JSON 做不到，mapping 的優勢）。

## 數學與隨機

### random
- 簽名：`int random(int n)`
- 範例：`int dmg = 10 + random(11); // 10..20`
- 注意：回傳 0..n-1；n 必須大於 0。

### to_int / to_float / to_string
- 範例：`int n = to_int("42");`
- 注意：轉換失敗回 0，不丟例外，輸入驗證自己做。

## 檔案與存檔

### read_file / write_file / file_size / rm / rename / mkdir / get_dir
- 範例：`string txt = read_file("/data/notice.txt"); if (txt) write(txt);`
- 注意：路徑在 mudlib 根目錄內；write_file 可帶覆寫旗標，預設附加。

### save_object / restore_object
- 範例：`save_object("/data/player/" + id); restore_object("/data/player/" + id);`
- 注意：只存全域變數；nosave 變數不存。

## 系統與時間

### time / localtime / ctime
- 範例：`write(ctime(time()) + "\n");`
- 注意：time() 是 Unix 秒；localtime 回陣列形狀依 FluffOS。

### users / find_player / find_living / livings
- 範例：`object p = find_player("hero"); if (p) tell_object(p, "有人找你。\n");`
- 注意：find_player 依登入 id；離線回 0。

### query_ip_number / query_idle / interactive
- 範例：`if (interactive(me)) write(query_ip_number(me) + "\n");`
- 注意：非互動物件呼叫回空值，先檢查。

### catch / throw / error
- 範例：`mixed err = catch(clone_object("/no/such")); if (err) write("載入失敗。\n");`
- 注意：catch 回傳錯誤字串，成功回 0。

### typeof / intp / stringp / objectp / arrayp / mapp / functionp
- 範例：`if (stringp(x)) write(x);`
- 注意：型別檢查比 sizeof 安全，先驗型再操作。

## MMORPG 擴充（LithosNet）

### mmorpg_map_create / mmorpg_map_set_blocked / mmorpg_map_blocked
- 用途：建立地圖格網、設定阻擋格、查詢阻擋。
- 範例：`mmorpg_map_create("map10", 200, 200); mmorpg_map_set_blocked("map10", 5, 5, 1);`
- 注意：吃效能的格網在 driver 原生，LPC 只做設定；參數形狀以 lib 實際呼叫為準，詳細簽名下一批逐支對原始碼校準。

### mmorpg_entity_add / mmorpg_entity_move / mmorpg_entity_remove / mmorpg_entity_pos
- 用途：實體加入、移動、移除、查座標。
- 注意：移動同步與 AOI 由 driver 計算，LPC 處理玩法判定。

### mmorpg_aoi / mmorpg_aoi_diff / mmorpg_entities_in_range
- 用途：AOI 範圍查詢與進出差集。
- 注意：差集形狀給 client 增刪實體用，避免全量廣播。

### mmorpg_path / mmorpg_line_of_sight / mmorpg_distance2
- 用途：尋路、視線、距離平方。
- 範例：`mixed path = mmorpg_path("map10", x1, y1, x2, y2);`
- 注意：尋路在 driver 原生，勿在 LPC 逐格搜尋。

### mmorpg_pack / mmorpg_unpack / mmorpg_frame / mmorpg_unframe
- 用途：封包打包解包與 framing。
- 注意：協定形狀變更要在改版註明，client 同步更新。

### mmorpg_tick_register / mmorpg_tick_unregister
- 用途：註冊實體 tick 回呼，取代大量 heart_beat。
- 注意：tick 頻率與批次由 driver 調度，LPC 回呼保持輕量。

### mmorpg_password_hash / mmorpg_password_verify
- 用途：帳號密碼雜湊與驗證。
- 注意：勿自己用明文或弱雜湊存密碼。

### mmorpg_health（健康探針）
- 用途：開機自檢與健康狀態查詢。
- 注意：形狀見 docs/健康探針與watchdog.md。

## 待補批次形狀

- 第二批：ObjectEfuns 其餘、MiscEfuns 系統類逐支簽名校準。
- 第三批：Socket／Transport／Protocol 協定類附 client 對接範例。
- 第四批：Compat 相容層標明來源遊戲與棄用建議；FFI／Promise／Worker 附完整範例程式。
- 每批更新本檔覆蓋分母，直到 636/636 詳細。
