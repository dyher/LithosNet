# LithosNet efun 詳細（批次 B：物件/互動、雜項/系統）

> 繁體中文。格式：每支簽名／參數／回傳／LPC 範例／注意。
> 簽名與行為依 driver 原始碼校準：`src/NeolithSharp/Efuns/ObjectEfuns.cs`、`MiscEfuns.cs`，
> 後註冊覆寫者以實際生效版本為準（`PcreEfuns.cs` 的 pcre_*、`PromiseEfuns.cs` 的 promise_create）。
> 全量索引見 [efun索引.md](efun索引.md)。本批物件/互動 95 支、雜項/系統 132 支，合計 227 條；
> 其中 dump_file_descriptors、snoop 跨兩類重複，去重後 225 支。相容 stub 與未實作行為在「注意」明說，不假裝完整。

## 物件/互動（95）

### add_action
- 簽名：`void add_action(mixed func, string|string *verb [, int flag])`
- 參數：func 函式名或函式值；verb 動詞（可陣列一次多個）；flag 0 精確、1 前綴、2 起始字串（免空白）。
- 回傳：無（回 0）。
- 範例：`add_action("do_open", ({ "open", "開啟" }));`
- 注意：註冊到環境（環境有 enable_commands 時）否則 this_object；同名後註冊者優先比對。

### all_inventory
- 簽名：`object *all_inventory([object ob])`
- 參數：ob 容器，省略為 this_object。
- 回傳：ob 直接內容物陣列（不含巢狀、已 destruct 者除外）。
- 範例：`object *inv = all_inventory(this_player());`
- 注意：只一層；要遞迴用 deep_inventory。

### apply
- 簽名：`mixed apply(function f, mixed *args...)`
- 參數：f 函式值；其後為傳入引數。
- 回傳：f 的回傳值。
- 範例：`mixed r = apply((: add :), 1, 2);`
- 注意：等同直接呼叫函式值；f 非函式值會出錯。

### bind
- 簽名：`function bind(function f, object ob)`
- 參數：f 須為 lambda／efun／表達式函式；ob 新擁有者。
- 回傳：綁定到 ob 的函式值副本。
- 範例：`function g = bind((: write("hi\n") :), this_object());`
- 注意：master 有 valid_bind 時會先徵詢，拒絕丟例外；一般具名函式不可 bind。

### call_other
- 簽名：`mixed call_other(object|object *|string ob, string|mixed *func, mixed args...)`
- 參數：ob 目標（陣列則逐一呼叫）；func 函式名或 ({ 函式名, 引數... })。
- 回傳：目標函式回傳值；ob 為陣列時回陣列。
- 範例：`call_other(room, "query_name"); // 亦可 room->query_name()`
- 注意：日常寫法用 -> 語法即可；ob 非物件丟例外。

### children
- 簽名：`object *children(string file)`
- 參數：file 程式路徑。
- 回傳：該程式所有 clone 物件陣列。
- 範例：`object *mobs = children("/obj/monster");`
- 注意：不含藍圖（master copy）本身。

### clone_object
- 簽名：`object clone_object(string file, mixed args...)`
- 參數：file 程式路徑；args 傳給 create()。
- 回傳：新 clone 物件。
- 範例：`object potion = clone_object("/obj/potion");`
- 注意：檔案不存在丟例外；clone 尚未 move 前 environment 為 0。

### clonep
- 簽名：`int clonep([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：ob 是 clone 回 1，藍圖或非物件回 0。
- 範例：`if (clonep()) set_heart_beat(1);`
- 注意：常用於 create() 區分藍圖與實例。

### ctime
- 簽名：`string ctime([int timestamp])`
- 參數：timestamp Unix 秒，省略為現在。
- 回傳：UTC 時間字串，如 "Fri Jan 1 00:00:00 2027"。
- 範例：`write(ctime(time()) + "\n");`
- 注意：注意本實作以 UTC 格式化，非本地時區；要本地時間用 localtime／strftime。

### debug_info
- 簽名：`mixed debug_info(int what, mixed arg...)`
- 參數：what 查詢種類（FluffOS 形狀）。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`mixed x = debug_info(0, this_object());`
- 注意：勿依賴其內容；除錯資訊改用 program_info／memory_info。

### deep_inventory
- 簽名：`object *deep_inventory([object ob])`
- 參數：ob 容器，省略為 this_object。
- 回傳：遞迴全部內容物陣列（含巢狀容器內）。
- 範例：`object *all = deep_inventory(this_player());`
- 注意：有循環參照保護；量大時成本高，勿每心跳呼叫。

### destruct
- 簽名：`void destruct([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：無（回 0）。
- 範例：`destruct(sword);`
- 注意：destruct 後引用失效；其內容物與 call_out 一併清理。

### disable_commands
- 簽名：`void disable_commands()`
- 參數：無。
- 回傳：無（回 0）。
- 範例：`disable_commands(); // 昏迷時停用指令`
- 注意：同時移除他人註冊在自己身上的 action；恢復用 enable_commands。

### dump_file_descriptors
- 簽名：`mixed dump_file_descriptors()`
- 參數：無。
- 回傳：雜項版回空字串 ""（相容 stub；物件版回 0，後註冊者為準）。
- 範例：`write(dump_file_descriptors());`
- 注意：本實作不列 fd；勿解析其內容。

### dumpallobj
- 簽名：`string dumpallobj()`
- 參數：無。
- 回傳：全部物件清單字串（每行 物件名 (程式檔)）。
- 範例：`write(dumpallobj());`
- 注意：物件多時字串很長，僅供巫師除錯。

### enable_commands
- 簽名：`void enable_commands([int flag])`
- 參數：flag 非 0 時對內容物呼叫 init()。
- 回傳：無（回 0）。
- 範例：`enable_commands(); set_living_name("npc");`
- 注意：使物件能接收指令並成為 living；未設 living name 時預設 "living"。

### environment
- 簽名：`object environment([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：ob 所在容器／房間；無則 0。
- 範例：`object room = environment(this_player());`
- 注意：回 0 表示不在任何房間，移動前務必檢查。

### evaluate
- 簽名：`mixed evaluate(mixed f, mixed args...)`
- 參數：f 函式值或陣列形狀函式；args 引數。
- 回傳：f 的回傳值；f 非函式時原樣回 f。
- 範例：`int n = evaluate((: random(10) :));`
- 注意：適合「可能是值也可能是函式」的欄位（如 long 描述）。

### exec
- 簽名：`int exec(object new_ob [, object old_ob])`
- 參數：new_ob 接手連線的物件；old_ob 省略為 this_player。
- 回傳：成功 1，失敗 0。
- 範例：`exec(user_ob, login_ob); // 登入後換身`
- 注意：把互動 session 移到 new_ob 並更新 this_player；登入流程常用。

### export_uid
- 簽名：`int export_uid(object ob)`
- 參數：ob 目標物件。
- 回傳：成功 1；this_object 無 euid 或 ob 無效回 0。
- 範例：`export_uid(clone_object("/obj/item"));`
- 注意：把 this_object 的 euid 設為 ob 的 uid 與 euid。

### file_name
- 簽名：`string file_name([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：物件程式檔名（含 clone 編號形狀）；非物件回 0。
- 範例：`write(file_name(this_object()) + "\n");`
- 注意：要不含編號的藍圖名需自行切 # 後段。

### find_living
- 簽名：`object find_living(string name)`
- 參數：name living name（set_living_name 設定者）。
- 回傳：找到的 living 物件；無則 0。
- 範例：`object npc = find_living("guard");`
- 注意：以 living name 精確比對；同名取最後登錄者。

### find_object
- 簽名：`object find_object(string file [, int flag])`
- 參數：file 程式路徑；flag 非 0 且未載入時嘗試載入。
- 回傳：已載入的藍圖物件；無則 0。
- 範例：`object room = find_object("/room/inn");`
- 注意：不帶 flag 不會觸發載入；要確保存在用 load_object。

### find_player
- 簽名：`object find_player(string name)`
- 參數：name 名稱片段。
- 回傳：互動物件中 ObjectName 包含 name 者；無則 0。
- 範例：`object p = find_player("fang");`
- 注意：本實作是子字串比對而非精確 id，比對前自行確認。

### first_inventory
- 簽名：`object first_inventory([object ob])`
- 參數：ob 容器，省略為 this_object。
- 回傳：第一個內容物；空容器回 0。
- 範例：`for (object o = first_inventory(); o; o = next_inventory(o)) { }`
- 注意：與 next_inventory 串成走訪迴圈；走訪中勿 destruct 當前物件。

### functionp
- 簽名：`int functionp(mixed x)`
- 參數：x 任意值。
- 回傳：x 是函式值回 1，否則 0。
- 範例：`if (functionp(desc)) desc = evaluate(desc);`
- 注意：只判型別，不保證可呼叫成功。

### get_char
- 簽名：`int get_char(mixed func [, int flag, mixed args...])`
- 參數：func 回呼（函式名或函式值）；flag bit0=不回顯；args 額外引數。
- 回傳：成功註冊回 1，無 session 回 0。
- 範例：`get_char("on_key"); // 下一個按鍵交給 on_key`
- 注意：讀單一字元；作用在互動中的 this_player；取消用 remove_get_char。

### get_config
- 簽名：`mixed get_config(int|string slot)`
- 參數：slot 設定編號（字串槽 0..255、整數槽 256 起）或名稱。
- 回傳：對應設定值；未知字串槽回 ""、未知整數槽回 0。
- 範例：`int port = get_config(256);`
- 注意：編號超出 0..1000 丟例外；常用名稱形如 "port number"。

### geteuid
- 簽名：`string geteuid([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：ob 的 euid；未設回 0。
- 範例：`string e = geteuid();`
- 注意：權限檢查多半比對 euid 而非 uid。

### geteuid_obj
- 簽名：`string geteuid_obj(object ob)`
- 參數：ob 目標物件。
- 回傳：ob 的 euid，未設回空字串 ""。
- 範例：`write(geteuid_obj(ob) + "\n");`
- 注意：與 geteuid 差在未設時回 "" 而非 0。

### getuid
- 簽名：`string getuid([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：ob 的 uid；未設回 0。
- 範例：`string u = getuid(this_player());`
- 注意：uid 是建立者身分，euid 是目前有效身分。

### input_to
- 簽名：`int input_to(mixed func [, int flag, mixed args...])`
- 參數：func 回呼；flag bit0=不回顯（密碼）；args 額外引數。
- 回傳：成功註冊回 1，無 session 回 0。
- 範例：`input_to("on_name"); write("請輸入名字：");`
- 注意：讀一整行；回呼收到輸入字串；登入 daemon 亦可用。

### interactive
- 簽名：`int interactive([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：ob 有玩家連線回 1，否則 0。
- 範例：`if (interactive(ob)) tell_object(ob, "hi\n");`
- 注意：NPC 回 0；判斷能否收到 tell 用這個。

### lambda
- 簽名：`function lambda(mixed *args, mixed expr)`
- 參數：args 參數名陣列；expr 表達式。
- 回傳：函式值（本實作原樣回傳第一引數形狀，相容處理）。
- 範例：`function f = lambda(({ 'x }), ({ #'*, 'x, 2 }));`
- 注意：新程式建議用 (: :) 匿名函式語法，lambda 為舊形狀相容。

### living
- 簽名：`int living([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：ob 已 enable_commands 且有 living name 回 1，否則 0。
- 範例：`if (living(ob)) ob->heart_beat();`
- 注意：玩家與 NPC 皆可為 living；interactive 只指玩家。

### livings
- 簽名：`object *livings()`
- 參數：無。
- 回傳：所有有 living name 的物件陣列。
- 範例：`foreach (object o in livings()) o->reset();`
- 注意：含 NPC；只找玩家用 users。

### load_object
- 簽名：`object load_object(string file)`
- 參數：file 程式路徑（.lpc／.c 可省略）。
- 回傳：載入（或已載入）的藍圖物件；檔案不存在回 0。
- 範例：`object room = load_object("/room/inn");`
- 注意：與 find_object 差在會觸發載入與 create()。

### localtime
- 簽名：`mapping localtime([int timestamp])`
- 參數：timestamp Unix 秒，省略為現在。
- 回傳：本地時間 mapping：sec/min/hour/mday/mon(0起)/year/yday/wday/zone/gmtoff。
- 範例：`mapping t = localtime(time()); write(t["hour"] + "\n");`
- 注意：mon 與 yday 由 0 起算；wday 0 為星期日。

### memory_info
- 簽名：`int memory_info([object ob])`
- 參數：ob 省略回全域。
- 回傳：無引數回總記憶體位元組估計；帶 ob 回該物件估計。
- 範例：`write(memory_info() / 1024 + " KB\n");`
- 注意：為估計值（GC 總量加常數），勿當精確帳。

### message
- 簽名：`void message(string class, string msg, mixed targets...)`
- 參數：class 訊息類別；msg 文字；targets 目標（本實作忽略）。
- 回傳：無（回 0）。
- 範例：`message("say", "你好。\n", this_player());`
- 注意：本實作簡化：直接 write 給 this_player，不依 class／targets 分發。

### move_object
- 簽名：`void move_object([object ob,] mixed dest)`
- 參數：ob 省略為 this_object；dest 目標物件或檔名字串。
- 回傳：無（回 0）。
- 範例：`move_object(sword, this_player());`
- 注意：dest 不存在、ob 已 destruct、移入自己或子孫皆丟例外；移動後觸發 init()。

### new
- 簽名：`mixed new(string file, mixed args...) / class 形狀`
- 參數：file 程式路徑或 class 名；args 傳入。
- 回傳：新物件或 class 實例。
- 範例：`object o = new("/obj/potion");`
- 注意：編譯器對 new 有專門處理；clone_object 是等價的函式形狀。

### next_inventory
- 簽名：`object next_inventory(object ob)`
- 參數：ob 目前內容物。
- 回傳：同容器下一個未 destruct 的內容物；無則 0。
- 範例：`object nxt = next_inventory(o);`
- 注意：ob 無環境時回 0；走訪中移動物件會跳漏。

### notify_fail
- 簽名：`int notify_fail(string msg)`
- 參數：msg 指令失敗時顯示的訊息。
- 回傳：回設定結果（真值表示已設定）。
- 範例：`notify_fail("你打不開這扇門。\n"); return 0;`
- 注意：在 action 回 0 前呼叫，玩家看到的是這句而非預設失敗訊息。

### objectp
- 簽名：`int objectp(mixed x)`
- 參數：x 任意值。
- 回傳：x 是未 destruct 的物件回 1，否則 0。
- 範例：`if (objectp(ob)) write(file_name(ob));`
- 注意：已 destruct 的物件回 0，可當存活檢查。

### objects
- 簽名：`object *objects([function filter])`
- 參數：filter 可選過濾函式，收到物件回真值保留。
- 回傳：全部未 destruct 物件陣列。
- 範例：`object *rooms = objects((: $1->query_room() :));`
- 注意：全域走訪成本高，勿在心跳裡頻繁呼叫。

### origin
- 簽名：`string origin()`
- 參數：無。
- 回傳：目前呼叫來源字串（如 "local"、"call_other" 形狀）。
- 範例：`if (origin() == "call_other") return 0;`
- 注意：用於限制函式只能內部呼叫等防護。

### present
- 簽名：`object present(string|object id [, object ob])`
- 參數：id 物件 id 字串（可帶 " 2" 表第二個）或物件；ob 容器。
- 回傳：找到的物件；無則 0。
- 範例：`object sword = present("sword", this_player());`
- 注意：依各物件 id() 比對；不帶 ob 時找自己身上與環境，環境本身最後也答 id()。

### previous_object
- 簽名：`object previous_object()`
- 參數：無（本實作忽略 FluffOS 的層數引數）。
- 回傳：呼叫者物件；無則 0。
- 範例：`object caller = previous_object();`
- 注意：權限檢查常用；注意 call_out／heart_beat 裡可能為 0。

### query_heart_beat
- 簽名：`int query_heart_beat([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：ob 的 heart beat 設定值（0 為關）。
- 範例：`if (!query_heart_beat()) set_heart_beat(1);`
- 注意：回傳的是設定值而非是否正在執行。

### query_idle
- 簽名：`int query_idle(object ob)`
- 參數：ob 玩家物件。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`int idle = query_idle(this_player());`
- 注意：勿用它做閒置踢人判斷，目前不計時。

### query_ip_name
- 簽名：`string query_ip_name([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：連線位址字串；非互動物件回 0。
- 範例：`write(query_ip_name(this_player()) + "\n");`
- 注意：本實作回 IP 位址本身，不做反查主機名。

### query_ip_number
- 簽名：`string query_ip_number([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：連線 IP 字串；非互動物件回 0。
- 範例：`string ip = query_ip_number();`
- 注意：回 0 而非空字串，串接前先檢查。

### query_ip_port
- 簽名：`int query_ip_port([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：連線來源 port；非互動回 0。
- 範例：`int p = query_ip_port(this_player());`
- 注意：是對方來源 port，不是伺服器監聽 port。

### query_notify_fail
- 簽名：`string query_notify_fail()`
- 參數：無。
- 回傳：目前設定的 notify_fail 訊息；無則 0。
- 範例：`string m = query_notify_fail();`
- 注意：只在有 this_player session 時有值。

### query_shadowing
- 簽名：`object query_shadowing([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：ob 正在 shadow 的物件；無則 0。
- 範例：`object victim = query_shadowing();`
- 注意：與 shadow(ob, 0) 查法等價。

### query_snoop
- 簽名：`object query_snoop(object ob)`
- 參數：ob 玩家物件。
- 回傳：本實作一律回 0（snoop 未實作）。
- 範例：`object s = query_snoop(this_player());`
- 注意：勿依賴；監聽功能目前不存在。

### query_verb
- 簽名：`string query_verb()`
- 參數：無。
- 回傳：目前執行中指令的動詞；非指令情境回 0。
- 範例：`if (query_verb() == "open") { }`
- 注意：同一個 action 綁多動詞時用它分辨。

### recompile_object
- 簽名：`int recompile_object([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：重編成功回真值，ob 無效回 0。
- 範例：`recompile_object(this_object());`
- 注意：熱更新程式碼；變數值保留與否依實作，重要狀態先存檔。

### reload_object
- 簽名：`int reload_object(object ob)`
- 參數：ob 目標物件（字串檔名亦可）。
- 回傳：成功 1，找不到 0。
- 範例：`reload_object("/room/inn");`
- 注意：使程式失效、變數重置並重跑初始化；玩家物件勿亂 reload。

### remove
- 簽名：`mixed remove()`
- 參數：無。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`remove();`
- 注意：舊 lib 的移除慣例函式名；實際移除請用 destruct。

### remove_action
- 簽名：`int remove_action(mixed func [, string verb])`
- 參數：func 函式名或函式值；verb 可選限定動詞。
- 回傳：有移除回 1，無回 0。
- 範例：`remove_action("do_open", "open");`
- 注意：只移除 this_object 上註冊的 action。

### remove_get_char
- 簽名：`int remove_get_char([object ob])`
- 參數：ob 省略為 this_player。
- 回傳：取消成功 1；無待輸入 -1；指定 ob 無 session -2；未指定且無 session -3。
- 範例：`remove_get_char();`
- 注意：同時可取消 input_to 的待輸入狀態。

### remove_shadow
- 簽名：`int remove_shadow(object ob)`
- 參數：ob shadow 物件。
- 回傳：成功 1，ob 未 shadow 任何人回 0。
- 範例：`remove_shadow(shadow_ob);`
- 注意：鏈中間移除會自動接回上下層。

### replace_program
- 簽名：`void replace_program(string file)`
- 參數：file 必須是 this_object 已 inherit 的程式。
- 回傳：無（回 0）；不合條件丟例外。
- 範例：`replace_program("/inherit/room");`
- 注意：把自身程式換成父程式省記憶體；表面相同時為 no-op；生效時點為延後套用。

### replaceable
- 簽名：`int replaceable([object ob])`
- 參數：ob 可選。
- 回傳：本實作一律回 1。
- 範例：`if (replaceable()) replace_program("/inherit/base");`
- 注意：表示可 replace_program；實際條件仍由 replace_program 檢查。

### request_term_type
- 簽名：`mixed request_term_type()`
- 參數：無。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`request_term_type();`
- 注意：終端機型別協商未實作，勿等回呼。

### reset
- 簽名：`mixed reset()`
- 參數：無。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`reset();`
- 注意：房間 reset 由 driver 呼叫物件的 reset() 函式，與此 efun 不同。

### rusage
- 簽名：`mapping rusage()`
- 參數：無。
- 回傳：資源用量 mapping：utime/stime/maxrss 等（毫秒／KB，部分欄位固定 0）。
- 範例：`mapping r = rusage(); write(r["utime"] + "\n");`
- 注意：受限平台（如 Android）取不到時回 0。

### say
- 簽名：`void say(string msg [, object|object *exclude])`
- 參數：msg 訊息；exclude 排除的物件或陣列。
- 回傳：無（回 0）。
- 範例：`say("有人走了進來。\n");`
- 注意：送給同房間（含巢狀內容物）其他人，說話者自己不收；非互動者走 catch_tell。

### set_author
- 簽名：`mixed set_author(string name)`
- 參數：name 作者名。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`set_author("fang");`
- 注意：僅相容舊 lib 呼叫，不記錄。

### set_config
- 簽名：`void set_config(int slot, mixed value)`
- 參數：slot 設定編號；value 新值。
- 回傳：無（回 0）。
- 範例：`set_config(258, 3600); // time to clean up`
- 注意：只支援部分槽位（258/259/264/266/267/269/270/282/283/289/306/11/12），其餘靜默忽略；編號超出範圍丟例外。

### set_euid
- 簽名：`void set_euid(object ob, string euid)`
- 參數：ob 目標；euid 新有效身分。
- 回傳：無（回 0）。
- 範例：`set_euid(ob, "admin");`
- 注意：直接改他人 euid 屬特權操作，mudlib 應自行把關。

### set_heart_beat
- 簽名：`int set_heart_beat(int flag)`
- 參數：flag 非 0 開啟、0 關閉（數值即間隔倍率形狀）。
- 回傳：無（回 0）。
- 範例：`set_heart_beat(1); // 之後每心跳呼叫 heart_beat()`
- 注意：不用時關閉省效能；MMORPG 實體 tick 另見 mmorpg_tick_register。

### set_hide
- 簽名：`void set_hide([int flag])`
- 參數：flag 省略或非 0 為隱藏，0 為顯示。
- 回傳：無（回 0）。
- 範例：`set_hide(1);`
- 注意：隱藏物件不列入一般清單顯示（依 mudlib 慣例）。

### set_living_name
- 簽名：`void set_living_name(string name)`
- 參數：name living 名稱。
- 回傳：無（回 0）。
- 範例：`set_living_name("guard");`
- 注意：find_living 靠它找人；須先 enable_commands 才算 living。

### set_prompt
- 簽名：`void set_prompt(string prompt)`
- 參數：prompt 提示字串。
- 回傳：無（回 0）。
- 範例：`set_prompt("> ");`
- 注意：只對有 session 的 this_object 有效。

### set_this_player
- 簽名：`void set_this_player(object ob)`
- 參數：ob 新的 this_player。
- 回傳：無（回 0）。
- 範例：`set_this_player(user_ob);`
- 注意：特權操作，登入／切換身分時用；亂設會讓 write 送錯人。

### set_uid
- 簽名：`void set_uid(object ob, string uid)`
- 參數：ob 目標；uid 新建立者身分。
- 回傳：無（回 0）。
- 範例：`set_uid(ob, "fang");`
- 注意：與 set_euid 同屬特權，mudlib 自行把關。

### seteuid
- 簽名：`int seteuid([string euid])`
- 參數：euid 新有效身分；省略或非字串則清空。
- 回傳：成功回 1；無 this_object 回 0。
- 範例：`seteuid("admin");`
- 注意：作用在 this_object；清空後 export_uid 會失敗。

### shadow
- 簽名：`object shadow(object ob [, int flag])`
- 參數：ob 被 shadow 者；flag 為 0 時改為查詢。
- 回傳：成功回 ob；查詢時回 ob 的 shadow 或 0。
- 範例：`shadow(target); // 之後 target 的呼叫先過我`
- 注意：不能 shadow 自己、shadow、master 或含 nomask 函式者，違者丟例外；已 shadow 者會 shadow 其 shadow。

### shout
- 簽名：`void shout(string msg)`
- 參數：msg 全服訊息。
- 回傳：無（回 0）。
- 範例：`shout("【系統】即將維護。\n");`
- 注意：注意：本實作目前為 no-op，不實際廣播；全服通知請自行走 users() 迴圈 tell_object。

### shutdown
- 簽名：`void shutdown([int code])`
- 參數：code 結束碼形狀（本實作傳給 driver）。
- 回傳：無（回 0），程序隨後結束。
- 範例：`shutdown(0);`
- 注意：特權操作，呼叫前先存檔；無引數時依實作取預設。

### snoop
- 簽名：`mixed snoop(object snooper, object target)`
- 參數：snooper 監聽者；target 被監聽者。
- 回傳：本實作一律回 0（未實作）。
- 範例：`snoop(this_player(), target);`
- 注意：監聽功能不存在，勿依賴其回傳判斷。

### swap
- 簽名：`mixed swap()`
- 參數：無。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`swap();`
- 注意：舊 driver 的物件換出概念，現代實作不需。

### tell_object
- 簽名：`void tell_object(object ob, string msg)`
- 參數：ob 接收者；msg 文字。
- 回傳：無（回 0）。
- 範例：`tell_object(target, "有人拍了你的肩膀。\n");`
- 注意：互動者直接收到；非互動者若有 catch_tell 則呼叫之。

### tell_room
- 簽名：`void tell_room(object|string room, string msg [, object|object *exclude])`
- 參數：room 房間物件或檔名；msg 文字；exclude 排除者。
- 回傳：無（回 0）。
- 範例：`tell_room(environment(), "門開了。\n", ({ this_player() }));`
- 注意：只送房間內 enable_commands 的內容物；字串房名會觸發載入。

### this_interactive
- 簽名：`object this_interactive()`
- 參數：無。
- 回傳：目前互動中的玩家物件；無則 0。
- 範例：`object me = this_interactive();`
- 注意：與 this_player 差在保證互動；指令情境兩者多半相同。

### this_object
- 簽名：`object this_object()`
- 參數：無。
- 回傳：目前執行程式所屬物件；無則 0。
- 範例：`object me = this_object();`
- 注意：函式值被 bind 後 this_object 隨擁有者改變。

### this_player
- 簽名：`object this_player()`
- 參數：無。
- 回傳：目前玩家物件；heart_beat／call_out 中可能為 0。
- 範例：`object me = this_player(); if (!me) return 0;`
- 注意：務必檢查 0，勿假設永遠有玩家。

### time
- 簽名：`int time()`
- 參數：無。
- 回傳：目前 Unix 時間（秒）。
- 範例：`int now = time();`
- 注意：要毫秒／奈秒精度用 time_ns。

### uptime
- 簽名：`int uptime()`
- 參數：無。
- 回傳：driver 已運行秒數。
- 範例：`write(uptime() / 3600 + " 小時\n");`
- 注意：自 driver 啟動起算，非 mudlib 載入時間。

### userp
- 簽名：`int userp([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：ob 是互動玩家回 1，否則 0。
- 範例：`if (userp(ob)) write("玩家\n");`
- 注意：本實作與 interactive 等價。

### users
- 簽名：`object *users()`
- 參數：無。
- 回傳：所有互動玩家物件陣列。
- 範例：`foreach (object u in users()) tell_object(u, msg);`
- 注意：全服廣播的實際做法（shout 目前 no-op）。

### write
- 簽名：`void write(string msg)`
- 參數：msg 送給 this_player 的文字。
- 回傳：無（回 0）。
- 範例：`write("你好，歡迎來到世界。\n");`
- 注意：無 this_player 時不送；換行自己加。

## 雜項/系統（132）

### __template_coerce
- 簽名：`string __template_coerce(mixed x)`
- 參數：x 任意值（模板字串插值用）。
- 回傳：轉成字串，超長截斷至 max string length。
- 範例：`string s = __template_coerce(3.5);`
- 注意：driver 內部用，mudlib 不應直接呼叫；浮點以 G6 格式。

### base64_decode
- 簽名：`string base64_decode(string s)`
- 參數：s Base64 字串。
- 回傳：解碼後字串（位元組）。
- 範例：`string raw = base64_decode("aGk="); // "hi"`
- 注意：格式錯誤丟例外；二進位內容建議再轉 buffer。

### base64_encode
- 簽名：`string base64_encode(string s)`
- 參數：s 原始字串。
- 回傳：Base64 字串。
- 範例：`string b = base64_encode("hi"); // "aGk="`
- 注意：以字串位元組編碼；buffer 內容先轉字串。

### buffer_transcode
- 簽名：`buffer buffer_transcode(string|buffer|int *data, string from, string to)`
- 參數：data 資料；from／to 編碼名（如 "utf-8"、"big5"）。
- 回傳：轉碼後 buffer。
- 範例：`buffer b = buffer_transcode(txt, "utf-8", "big5");`
- 注意：支援表格式字集與系統編碼；編碼名不識別會丟例外。

### cache_stats
- 簽名：`string cache_stats()`
- 參數：無。
- 回傳：本實作回空字串 ""（相容 stub）。
- 範例：`write(cache_stats());`
- 注意：勿解析內容。

### call_out
- 簽名：`int call_out(mixed func, int|float delay, mixed args...) / promise call_out(int|float delay)`
- 參數：func 函式名或函式值；delay 延遲秒（可小數）；args 引數。單一數字引數形狀回 promise。
- 回傳：handle 整數；單引數形狀回 promise。
- 範例：`call_out("respawn", 60);`
- 注意：物件 destruct 後不執行；取消／查詢用 remove_call_out／find_call_out。

### call_out_info
- 簽名：`mixed *call_out_info()`
- 參數：無。
- 回傳：待執行 call_out 陣列，每筆 ({ 物件, 函式名, 剩餘秒 })。
- 範例：`mixed *info = call_out_info();`
- 注意：全域清單，僅供巫師除錯。

### call_out_walltime
- 簽名：`int call_out_walltime(mixed func, int|float delay, mixed args...)`
- 參數：同 call_out。
- 回傳：handle 整數；單引數形狀回 promise。
- 範例：`call_out_walltime("save_all", 300);`
- 注意：本實作與 call_out 同路徑（牆鐘語意相容）。

### call_stack
- 簽名：`mixed *call_stack([int mode])`
- 參數：mode 0 檔名、1 物件、2 函式名、3 origin、4 檔名:行。
- 回傳：呼叫堆疊陣列（由外而內）。
- 範例：`string *files = call_stack(0);`
- 注意：mode 超出 0..4 丟例外。

### catch
- 簽名：`mixed catch(expr)`
- 參數：expr 表達式（語法形狀）。
- 回傳：無錯誤回 0；有錯誤回錯誤字串。
- 範例：`mixed err = catch(load_object("/bad")); if (err) write(err);`
- 注意：catch 是編譯器語法，efun 註冊僅相容；勿當一般函式傳值。

### check_memory
- 簽名：`string check_memory()`
- 參數：無。
- 回傳：記憶體用量字串（位元組）。
- 範例：`write(check_memory());`
- 注意：GC 總量估計，格式勿解析。

### classes
- 簽名：`mixed *classes([object ob [, int detail]])`
- 參數：ob 省略為 this_object；detail 非 0 附欄位明細。
- 回傳：class 名陣列；detail 時每筆 ({ 名, ({ 欄位, 型別 })... })。
- 範例：`string *cs = classes();`
- 注意：ob 無效回空陣列。

### clear_debug_level
- 簽名：`mixed clear_debug_level(string name)`
- 參數：name 除錯類別。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`clear_debug_level("calls");`
- 注意：除錯等級未實作。

### command
- 簽名：`mixed command(string input)`
- 參數：input 指令字串（含動詞與參數）。
- 回傳：action 回傳值；無人處理回 0。
- 範例：`command("open door");`
- 注意：以 this_object 身分執行；比對順序：自己、環境、環境內容物、自己內容物，後註冊優先。

### commands
- 簽名：`mixed *commands([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：action 陣列，每筆 ({ 動詞, flag, 擁有者, 函式名 })。
- 範例：`mixed *cmds = commands(this_player());`
- 注意：函式值註冊者函式名顯示 "<function>"。

### compress
- 簽名：`buffer compress(string|buffer data)`
- 參數：data 原始資料。
- 回傳：zlib 壓縮後 buffer。
- 範例：`buffer z = compress(long_text);`
- 注意：與 uncompress 成對；小資料壓縮後可能變大。

### compressedp
- 簽名：`int compressedp(mixed x)`
- 參數：x 任意值。
- 回傳：x 是 buffer 回 1，否則 0。
- 範例：`if (compressedp(z)) z = uncompress(z);`
- 注意：本實作僅判 buffer 型別，不驗證內容是否真壓縮。

### debug_levels
- 簽名：`mapping debug_levels()`
- 參數：無。
- 回傳：本實作回空 mapping（相容 stub）。
- 範例：`mapping lv = debug_levels();`
- 注意：除錯等級未實作。

### debug_message
- 簽名：`void debug_message(string msg)`
- 參數：msg 除錯訊息。
- 回傳：無（回 0）。
- 範例：`debug_message("checkpoint");`
- 注意：本實作以 write 送出並自動加換行。

### deep_inherit_list
- 簽名：`string *deep_inherit_list([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：遞迴全部 inherit 檔名陣列（附 .lpc，去重）。
- 範例：`string *inh = deep_inherit_list();`
- 注意：只列已載入程式能追到的父程式。

### disable_wizard
- 簽名：`void disable_wizard()`
- 參數：無。
- 回傳：無（回 0）。
- 範例：`disable_wizard();`
- 注意：清除 this_object 的 wizard 標記；wizardp 據此判斷。

### dump_file_descriptors
- 簽名：`mixed dump_file_descriptors()`
- 參數：無。
- 回傳：雜項版回空字串 ""（相容 stub；物件版回 0，後註冊者為準）。
- 範例：`write(dump_file_descriptors());`
- 注意：本實作不列 fd；勿解析其內容。

### ed
- 簽名：`mixed ed([string file])`
- 參數：file 可選檔名。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`ed("/data/note.txt");`
- 注意：互動編輯器未接上；程式化編輯用 ed_start／ed_cmd。

### ed_cmd
- 簽名：`int ed_cmd(string cmd)`
- 參數：cmd ed 指令（w 存檔、x 存檔離開、q/Q 離開、. 結束輸入、Ns/pat/rep/[g] 取代、Nc 改行）。
- 回傳：成功回 1；未知指令丟例外。
- 範例：`ed_cmd("1s/old/new/g"); ed_cmd("x");`
- 注意：須先 ed_start；未在編輯中呼叫丟例外。

### ed_start
- 簽名：`int ed_start(string file)`
- 參數：file 要編輯的檔案（mudlib 內路徑）。
- 回傳：成功回 1；已在編輯中丟例外。
- 範例：`ed_start("/data/note.txt");`
- 注意：檔案不存在視為空檔；內容載入 this_object 屬性。

### enable_wizard
- 簽名：`void enable_wizard()`
- 參數：無。
- 回傳：無（回 0）。
- 範例：`enable_wizard();`
- 注意：只對有 session 的 this_object 設 wizard 標記。

### error
- 簽名：`void error(string msg)`
- 參數：msg 錯誤訊息。
- 回傳：不回傳，丟例外（訊息自動補 * 前綴與換行）。
- 範例：`error("參數錯誤");`
- 注意：可用 catch 捕捉；一般流程控制請用 return。

### eval_cost
- 簽名：`int eval_cost()`
- 參數：無。
- 回傳：剩餘 eval 額度。
- 範例：`write(eval_cost() + "\n");`
- 注意：額度耗盡會丟例外；上限見 max_eval_cost。

### event
- 簽名：`void event(object|object *targets, string name, mixed args...)`
- 參數：targets 目標；name 事件名；args 引數。
- 回傳：無（回 0）。
- 範例：`event(users(), "login", this_player());`
- 注意：呼叫各目標的 event_<name>，第一引數固定為 this_object。

### fetch_variable
- 簽名：`mixed fetch_variable(string name [, object ob])`
- 參數：name 變數名；ob 省略為 this_object。
- 回傳：該全域變數目前值。
- 範例：`mixed hp = fetch_variable("hp", npc);`
- 注意：變數不存在丟例外；繞過存取控制，慎用。

### find_call_out
- 簽名：`int find_call_out(mixed func|int handle)`
- 參數：func 函式名／函式值，或 call_out 回的 handle。
- 回傳：剩餘秒數；找不到回 -1。
- 範例：`if (find_call_out("respawn") == -1) call_out("respawn", 60);`
- 注意：只查 this_object 的 call_out；handle 0 回 -1。

### from_json
- 簽名：`mixed from_json(string json)`
- 參數：json JSON 字串。
- 回傳：解碼後 LPC 值（mapping／陣列／數字／字串）。
- 範例：`mapping m = from_json("{\"hp\":100}");`
- 注意：與 json_decode 等價；格式錯誤丟例外。

### get_os_env
- 簽名：`string|undefined get_os_env(string name)`
- 參數：name 環境變數名。
- 回傳：值字串；未設定回 undefined。
- 範例：`string path = get_os_env("PATH");`
- 注意：白名單制：僅 PATH、FLUFFOS_TEST_RO、FLUFFOS_TEST_RW 可讀，其餘丟例外。

### has_gmcp
- 簽名：`int has_gmcp([object ob])`
- 參數：ob 可選。
- 回傳：本實作一律回 0（未協商）。
- 範例：`if (has_gmcp()) send_gmcp(data);`
- 注意：GMCP 未實作，勿依賴。

### has_msdp
- 簽名：`int has_msdp([object ob])`
- 參數：ob 可選。
- 回傳：本實作一律回 0（未協商）。
- 範例：`int ok = has_msdp();`
- 注意：MSDP 未實作。

### has_msp
- 簽名：`int has_msp([object ob])`
- 參數：ob 可選。
- 回傳：本實作一律回 0（未協商）。
- 範例：`int ok = has_msp();`
- 注意：MSP 未實作。

### has_mxp
- 簽名：`int has_mxp([object ob])`
- 參數：ob 可選。
- 回傳：本實作一律回 0（未協商）。
- 範例：`int ok = has_mxp();`
- 注意：MXP 未實作。

### has_zmp
- 簽名：`int has_zmp([object ob])`
- 參數：ob 可選。
- 回傳：本實作一律回 0（未協商）。
- 範例：`int ok = has_zmp();`
- 注意：ZMP 未實作。

### hook_attach
- 簽名：`int hook_attach(string point, mixed func [, mapping spec [, int flags]])`
- 參數：point 鉤點名；func 回呼；spec 規格（如 expires／label）；flags 旗標。
- 回傳：hook id 整數。
- 範例：`int id = hook_attach("apply_miss", (: on_miss :));`
- 注意：LithosNet 擴充；卸除用 hook_detach，查詢用 hook_query。

### hook_detach
- 簽名：`int hook_detach(int id)`
- 參數：id hook_attach 回的 id。
- 回傳：成功 1，失敗 0。
- 範例：`hook_detach(id);`
- 注意：重複卸除回 0。

### hook_list
- 簽名：`int *hook_list()`
- 參數：無。
- 回傳：目前所有 hook id 陣列。
- 範例：`int *ids = hook_list();`
- 注意：明細逐一用 hook_query。

### hook_proceed
- 簽名：`mixed hook_proceed([mixed *args])`
- 參數：args 可選，覆寫原引數陣列。
- 回傳：被鉤函式的原回傳值；不在 hook 中回 0。
- 範例：`mixed r = hook_proceed(); // 放行原呼叫`
- 注意：只能在 hook 回呼內呼叫；目標程式已被重編時丟例外。

### hook_query
- 簽名：`mapping hook_query(int id)`
- 參數：id hook id。
- 回傳：明細 mapping（point/flags/count/errors 等）；無此 id 回 0。
- 範例：`mapping h = hook_query(id);`
- 注意：eval_us 目前固定 0。

### id_matrix
- 簽名：`float *id_matrix()`
- 參數：無。
- 回傳：4x4 單位矩陣（16 個 float）。
- 範例：`float *m = id_matrix();`
- 注意：矩陣運算 efun 的起點形狀。

### in_edit
- 簽名：`mixed in_edit([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：編輯中回檔名，否則 0。
- 範例：`if (in_edit()) write("編輯中\n");`
- 注意：配合 ed_start／ed_cmd 狀態。

### in_input
- 簽名：`int in_input([object ob])`
- 參數：ob 省略為 this_player。
- 回傳：ob 正在 input_to／get_char 等待輸入回 1，否則 0。
- 範例：`if (!in_input()) write(prompt);`
- 注意：無 session 回 0。

### include_list
- 簽名：`string *include_list([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：程式 include 的檔名陣列（補 / 前綴）。
- 範例：`string *inc = include_list();`
- 注意：ob 無效回空陣列。

### inherit_list
- 簽名：`string *inherit_list([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：直接 inherit 檔名陣列（附 .lpc）。
- 範例：`string *inh = inherit_list();`
- 注意：遞迴版用 deep_inherit_list。

### inherits
- 簽名：`int inherits(string file, object ob)`
- 參數：file 父程式路徑；ob 物件。
- 回傳：ob（遞迴）inherit file 回 1，否則 0。
- 範例：`if (inherits("/inherit/room", ob)) { }`
- 注意：file 的 .lpc／.c 尾綴可有可無。

### is_daylight_savings_time
- 簽名：`int is_daylight_savings_time(string zone [, int timestamp])`
- 參數：zone 時區 id；timestamp 省略為現在。
- 回傳：該時刻在該時區為夏令時間回 1，否則 0。
- 範例：`int dst = is_daylight_savings_time("America/New_York");`
- 注意：時區 id 無效回 0。

### json_decode
- 簽名：`mixed json_decode(string json)`
- 參數：json JSON 字串。
- 回傳：解碼後 LPC 值。
- 範例：`mixed v = json_decode("[1,2,3]");`
- 注意：與 from_json 等價。

### json_encode
- 簽名：`string json_encode(mixed value)`
- 參數：value 任意 LPC 值。
- 回傳：JSON 字串。
- 範例：`string s = json_encode(([ "hp": 100 ]));`
- 注意：與 to_json 等價；mapping 數字鍵轉 JSON 會變字串鍵。

### log2
- 簽名：`float log2(float|int x)`
- 參數：x 正數。
- 回傳：以 2 為底的對數。
- 範例：`float n = log2(1024); // 10.0`
- 注意：x <= 0 丟例外。

### lookat_rotate
- 簽名：`float *lookat_rotate(float *matrix, ...)`
- 參數：matrix 16 個 float 的矩陣；其餘引數依 FluffOS 形狀。
- 回傳：本實作驗證後原樣回 matrix（未做變換）。
- 範例：`float *m = lookat_rotate(id_matrix());`
- 注意：注意：目前不實際旋轉，勿用於真實 3D 計算。

### lookat_rotate2
- 簽名：`float *lookat_rotate2(float *matrix, ...)`
- 參數：同 lookat_rotate。
- 回傳：本實作驗證後原樣回 matrix。
- 範例：`float *m = lookat_rotate2(id_matrix());`
- 注意：未做變換，相容形狀而已。

### malloc_status
- 簽名：`string malloc_status()`
- 參數：無。
- 回傳：回 "managed runtime"。
- 範例：`write(malloc_status());`
- 注意：託管執行期無 malloc 帳，勿解析。

### master
- 簽名：`object master()`
- 參數：無。
- 回傳：master 物件；未載入回 0。
- 範例：`object m = master();`
- 注意：valid_* 等權限回呼在 master 上。

### match_path
- 簽名：`mixed match_path(mapping table, string path)`
- 參數：table 路徑前綴到值的 mapping；path 待查路徑。
- 回傳：最長前綴相符的值；無相符回 0。
- 範例：`mixed v = match_path(([ "/room": 1 ]), "/room/inn");`
- 注意：路徑正規化：重複 / 合併、尾 / 去除。

### max_eval_cost
- 簽名：`int max_eval_cost()`
- 參數：無。
- 回傳：eval 額度上限。
- 範例：`write(max_eval_cost() + "\n");`
- 注意：調整用 set_eval_limit 或 set_config(264, n)。

### memory_summary
- 簽名：`mapping memory_summary()`
- 參數：無。
- 回傳：mapping：objects／programs／total（位元組）。
- 範例：`mapping s = memory_summary();`
- 注意：total 為 GC 估計。

### mud_status
- 簽名：`string mud_status([int flag])`
- 參數：flag 可選（本實作忽略）。
- 回傳：driver 狀態字串（物件數、程式數、uptime、efun 數、記憶體）。
- 範例：`write(mud_status());`
- 注意：格式勿解析，僅供顯示。

### network_stats
- 簽名：`mapping network_stats()`
- 參數：無。
- 回傳：mapping，connections 目前固定 0。
- 範例：`mapping s = network_stats();`
- 注意：相容 stub，勿當真實連線數。

### num_classes
- 簽名：`int num_classes([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：程式 class 數量。
- 範例：`int n = num_classes();`
- 注意：ob 無效回 0。

### pcre_match
- 簽名：`int pcre_match(string text, string pattern [, mapping|int flags]) / mixed *pcre_match(mixed *arr, string pattern [, int flag [, flags]])`
- 參數：text 待測字串、pattern 樣式；arr 形狀逐元素過濾，flag 2 為反選。
- 回傳：字串形狀相符回 1 不符 0；陣列形狀回相符元素陣列。
- 範例：`if (pcre_match(id, "^[a-z]+$")) write("合法\n");`
- 注意：由 PcreEfuns 後註冊覆寫 Misc 版；flags 支援 offset／anchored／partial 等鍵。

### pcre_replace
- 簽名：`string pcre_replace(string text, string pattern, string|string *replacement [, flags])`
- 參數：text 原文；pattern 樣式；replacement 取代字串（$1 參照群組）或群組取代陣列。
- 回傳：取代後字串。
- 範例：`string s = pcre_replace("a1b2", "[0-9]", "#"); // a#b#`
- 注意：預設全域取代；flags replace_global 0 改只換第一個；replace_literal 關閉 $ 參照。

### pcre_version
- 簽名：`string pcre_version()`
- 參數：無。
- 回傳：回 "10.43"（相容版本字串）。
- 範例：`write(pcre_version());`
- 注意：實際引擎為 .NET Regex，非真 PCRE。

### pluralize
- 簽名：`string pluralize(string phrase)`
- 參數：phrase 英文名詞片語。
- 回傳：複數形字串。
- 範例：`string p = pluralize("a sword"); // "swords"`
- 注意：含不規則表與 a/an 去除、of 片語處理；自訂用 update_pluralize。

### program_info
- 簽名：`mapping program_info([object ob])`
- 參數：ob 可選。
- 回傳：帶 ob 回 functions／variables／inherits 數；不帶回 objects／programs 總數。
- 範例：`mapping info = program_info(this_object());`
- 注意：僅計數，無明細。

### promise_create
- 簽名：`promise promise_create()`
- 參數：無。
- 回傳：新 promise 物件。
- 範例：`object p = promise_create();`
- 注意：由 PromiseEfuns 後註冊覆寫；完成／拒絕用 promise_resolve／promise_reject。

### query_charmode
- 簽名：`int query_charmode([object ob])`
- 參數：ob 玩家物件。
- 回傳：字元模式輸入中 1，否則 0；未帶引數 -1；ob 無 session -2。
- 範例：`int cm = query_charmode(this_player());`
- 注意：配合 get_char 狀態判斷。

### query_ed_mode
- 簽名：`int query_ed_mode()`
- 參數：無。
- 回傳：ed 模式值；未編輯回 -1。
- 範例：`int mode = query_ed_mode();`
- 注意：作用在 this_object 的編輯狀態。

### query_encoding
- 簽名：`string query_encoding([object ob])`
- 參數：ob 可選。
- 回傳：本實作一律回 "utf-8"。
- 範例：`write(query_encoding());`
- 注意：編碼固定 UTF-8，set_encoding 亦不改變。

### query_host_name
- 簽名：`string query_host_name()`
- 參數：無。
- 回傳：主機名字串；取不到回 "localhost"。
- 範例：`write(query_host_name());`
- 注意：是伺服器主機名，非玩家來源。

### query_load_average
- 簽名：`string query_load_average()`
- 參數：無。
- 回傳：本實作回 "0.00 0.00"（相容 stub）。
- 範例：`write(query_load_average());`
- 注意：勿當真實負載。

### query_notify_destruct
- 簽名：`int query_notify_destruct([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：ob 設定了 destruct 通知回 1，否則 0。
- 範例：`if (query_notify_destruct()) { }`
- 注意：設定用 set_notify_destruct。

### query_num
- 簽名：`string query_num(int n)`
- 參數：n 整數。
- 回傳：英文數字字串（千以下拼寫，千以上回數字字串）。
- 範例：`string s = query_num(42); // "forty-two"`
- 注意：負數加 minus 前綴。

### query_privs
- 簽名：`string query_privs([object ob])`
- 參數：ob 可選。
- 回傳：本實作一律回空字串 ""（相容 stub）。
- 範例：`string p = query_privs();`
- 注意：權限字串未實作，改用 geteuid 判斷。

### query_replaced_program
- 簽名：`string query_replaced_program([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：待套用的 replace_program 目標檔名；無則 0。
- 範例：`string f = query_replaced_program();`
- 注意：replace_program 延後套用期間才有值。

### query_reset
- 簽名：`int query_reset(object ob)`
- 參數：ob 目標物件。
- 回傳：ob 的 reset 計數。
- 範例：`int n = query_reset(room);`
- 注意：設定用 set_reset；ob 無效回 0。

### query_snooping
- 簽名：`object query_snooping(object ob)`
- 參數：ob 玩家物件。
- 回傳：本實作一律回 0（snoop 未實作）。
- 範例：`object s = query_snooping(ob);`
- 注意：勿依賴。

### receive
- 簽名：`mixed receive(string msg)`
- 參數：msg 訊息。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`receive("hi\n");`
- 注意：送訊息請用 write／tell_object。

### reclaim_objects
- 簽名：`int reclaim_objects()`
- 參數：無。
- 回傳：回收的物件數。
- 範例：`int n = reclaim_objects();`
- 注意：同時套用待處理的 replace_program；一般不需手動呼叫。

### refs
- 簽名：`int refs(mixed x)`
- 參數：x 任意值。
- 回傳：x 的參照計數估計。
- 範例：`write(refs(ob) + "\n");`
- 注意：除錯用，勿依其值做邏輯判斷。

### reg_assoc
- 簽名：`mixed *reg_assoc(string text, string *patterns, mixed *tokens [, mixed def])`
- 參數：text 原文；patterns 樣式陣列；tokens 對應標記；def 未相符片段標記（預設 0）。
- 回傳：({ 片段陣列, 標記陣列 })。
- 範例：`mixed *r = reg_assoc("a1b", ({ "[0-9]" }), ({ "num" }));`
- 注意：patterns 與 tokens 長度須相等，否則丟例外；取最早相符者。

### regexp
- 簽名：`int regexp(string text, string pattern) / mixed *regexp(mixed *arr, string pattern [, int flag])`
- 參數：text／arr 待測；pattern 樣式；flag 非 0 時陣列形狀附 1 起算索引。
- 回傳：字串形狀相符 1 不符 0；陣列形狀回相符元素（可交錯索引）。
- 範例：`string *hits = regexp(names, "^a");`
- 注意：樣式錯誤丟例外；PCRE 進階需求用 pcre_match。

### remove_call_out
- 簽名：`int remove_call_out([mixed func|int handle])`
- 參數：func／handle 指定一筆；省略移除 this_object 全部。
- 回傳：剩餘秒數；找不到 -1；全移除回 0。
- 範例：`remove_call_out("respawn");`
- 注意：只作用於 this_object 的 call_out。

### remove_interactive
- 簽名：`mixed remove_interactive(object ob)`
- 參數：ob 玩家物件。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`remove_interactive(ob);`
- 注意：斷線請走 mudlib 自己的流程。

### request_clean_up
- 簽名：`int request_clean_up([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：ob 有 clean_up() 並已標記回 1，否則 0。
- 範例：`request_clean_up(room);`
- 注意：只是標記，實際 clean_up 由 driver 排程呼叫。

### reset_eval_cost
- 簽名：`int reset_eval_cost()`
- 參數：無。
- 回傳：重設後回額度上限。
- 範例：`reset_eval_cost(); // 長迴圈分段用`
- 注意：濫用會繞過保護，僅限可信程式。

### rotate_x
- 簽名：`float *rotate_x(float *matrix, float angle)`
- 參數：matrix 16 float；angle 角度。
- 回傳：本實作驗證後原樣回 matrix（未做變換）。
- 範例：`float *m = rotate_x(id_matrix(), 1.0);`
- 注意：未實際旋轉，相容形狀。

### rotate_y
- 簽名：`float *rotate_y(float *matrix, float angle)`
- 參數：同 rotate_x。
- 回傳：本實作驗證後原樣回 matrix。
- 範例：`float *m = rotate_y(id_matrix(), 1.0);`
- 注意：未實際旋轉。

### rotate_z
- 簽名：`float *rotate_z(float *matrix, float angle)`
- 參數：同 rotate_x。
- 回傳：本實作驗證後原樣回 matrix。
- 範例：`float *m = rotate_z(id_matrix(), 1.0);`
- 注意：未實際旋轉。

### scale
- 簽名：`float *scale(float *matrix, float x, float y, float z)`
- 參數：matrix 16 float；x/y/z 縮放。
- 回傳：本實作驗證後原樣回 matrix（未做變換）。
- 範例：`float *m = scale(id_matrix(), 2.0, 2.0, 2.0);`
- 注意：未實際縮放，相容形狀。

### send_gmcp
- 簽名：`mixed send_gmcp(string data)`
- 參數：data GMCP 資料。
- 回傳：本實作一律回 0（未實作）。
- 範例：`send_gmcp("Core.Hello {}");`
- 注意：GMCP 未協商，資料不會送出。

### set_clean_up
- 簽名：`mixed set_clean_up(int flag)`
- 參數：flag 開關。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`set_clean_up(1);`
- 注意：clean_up 排程由 driver 管理。

### set_debug_level
- 簽名：`mixed set_debug_level(string name, int level)`
- 參數：name 類別；level 等級。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`set_debug_level("calls", 1);`
- 注意：除錯等級未實作。

### set_encoding
- 簽名：`string set_encoding(string encoding)`
- 參數：encoding 編碼名。
- 回傳：一律回 "utf-8"。
- 範例：`set_encoding("utf-8");`
- 注意：編碼固定 UTF-8，設定不生效。

### set_eval_limit
- 簽名：`int set_eval_limit(int n)`
- 參數：n 0 重設計數、-1 查剩餘、1 查上限、>1 設新上限。
- 回傳：依 n 回上限或剩餘額度。
- 範例：`int left = set_eval_limit(-1);`
- 注意：n < -1 丟例外。

### set_light
- 簽名：`int set_light(int level)`
- 參數：level 亮度增量（可負）。
- 回傳：所在環境樹的總亮度。
- 範例：`set_light(1); // 點燈`
- 注意：是累加而非設定；熄燈用 set_light(-1) 抵銷。

### set_malloc_mask
- 簽名：`mixed set_malloc_mask(int mask)`
- 參數：mask 遮罩。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`set_malloc_mask(0);`
- 注意：託管執行期無此概念。

### set_notify_destruct
- 簽名：`void set_notify_destruct([object ob,] int flag)`
- 參數：ob 省略為 this_object；flag 開關。
- 回傳：無（回 0）。
- 範例：`set_notify_destruct(1);`
- 注意：開啟後 destruct 時通知相關物件（依 mudlib 約定函式）。

### set_os_env
- 簽名：`int set_os_env(string name [, string value])`
- 參數：name 變數名；value 省略為清除。
- 回傳：成功回 1。
- 範例：`set_os_env("FLUFFOS_TEST_RW", "x");`
- 注意：白名單制：僅 FLUFFOS_TEST_RW 可寫，其餘丟例外；值存在 driver 內不寫回系統。

### set_privs
- 簽名：`mixed set_privs(object ob, string privs)`
- 參數：ob 目標；privs 權限字串。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`set_privs(ob, "admin");`
- 注意：權限字串未實作，改用 euid。

### set_reset
- 簽名：`void set_reset(object ob, int count)`
- 參數：ob 目標；count reset 計數。
- 回傳：無（回 0）。
- 範例：`set_reset(room, 0);`
- 注意：查詢用 query_reset。

### sha1
- 簽名：`string sha1(string|buffer data)`
- 參數：data 原始資料。
- 回傳：SHA-1 十六進位小寫字串。
- 範例：`string h = sha1("abc");`
- 注意：密碼儲存請用 mmorpg_password_hash，勿用裸 SHA-1。

### shallow_inherit_list
- 簽名：`string *shallow_inherit_list([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：直接 inherit 檔名陣列（附 .lpc）。
- 範例：`string *inh = shallow_inherit_list();`
- 注意：與 inherit_list 相同；遞迴版 deep_inherit_list。

### snoop
- 簽名：`mixed snoop(object snooper, object target)`
- 參數：同物件類 snoop。
- 回傳：本實作一律回 0（未實作）。
- 範例：`snoop(this_player(), target);`
- 注意：跨類重複條目，內容同物件/互動類。

### store_variable
- 簽名：`mixed store_variable(string name, mixed value [, object ob])`
- 參數：name 變數名；value 新值；ob 省略為 this_object。
- 回傳：回 value。
- 範例：`store_variable("hp", 100, npc);`
- 注意：變數不存在丟例外；繞過存取控制，慎用。

### strftime
- 簽名：`string strftime(string fmt [, int timestamp])`
- 參數：fmt 格式（%Y %m %d %H %M %S %B %b %A %a %Z %z %%）；timestamp 省略為現在。
- 回傳：格式化字串（UTC）。
- 範例：`string s = strftime("%Y-%m-%d %H:%M");`
- 注意：以 UTC 格式化；%Z 固定 UTC、%z 固定 +0000。

### strptime
- 簽名：`int strptime(string fmt, string text)`
- 參數：fmt 格式（%Y %m %d %H %M %S %B %b %A %a %p %I）；text 待解析。
- 回傳：Unix 秒（以 UTC 解讀）。
- 範例：`int t = strptime("%Y-%m-%d", "2027-01-01");`
- 注意：解析失敗或格式含不支援 % 丟例外。

### sys_network_ports
- 簽名：`mixed *sys_network_ports()`
- 參數：無。
- 回傳：監聽 port 陣列，每筆 ({ 序號, 種類, port, 是否 TLS })。
- 範例：`mixed *ports = sys_network_ports();`
- 注意：來自 driver 設定，非即時連線狀態。

### telnet_ga
- 簽名：`mixed telnet_ga()`
- 參數：無。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`telnet_ga();`
- 注意：Telnet Go-Ahead 未送出。

### telnet_msp_oob
- 簽名：`mixed telnet_msp_oob(string data)`
- 參數：data MSP 資料。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`telnet_msp_oob("!!SOUND(x)");`
- 注意：MSP 未實作。

### telnet_nop
- 簽名：`mixed telnet_nop()`
- 參數：無。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`telnet_nop();`
- 注意：Telnet NOP 未送出。

### test_load
- 簽名：`int test_load(string file)`
- 參數：file 程式路徑。
- 回傳：可載入回 1，檔案不存在回 0。
- 範例：`if (test_load("/room/new")) load_object("/room/new");`
- 注意：編譯錯誤會丟例外而非回 0，可用 catch 包。

### throw
- 簽名：`void throw(mixed value)`
- 參數：value 拋出值。
- 回傳：不回傳，丟例外並攜帶 value。
- 範例：`throw("bad input");`
- 注意：catch 捕捉到的是其文字形狀；與 error 差在不補 * 前綴。

### time_ns
- 簽名：`int time_ns()`
- 參數：無。
- 回傳：目前 Unix 奈秒（毫秒精度乘 1e6）。
- 範例：`int ns = time_ns();`
- 注意：實際精度到毫秒，末六位為 0。

### to_buffer
- 簽名：`buffer to_buffer(string|buffer|mixed *x)`
- 參數：x 字串、buffer 或陣列。
- 回傳：buffer 值。
- 範例：`buffer b = to_buffer("abc");`
- 注意：其他型別丟例外。

### to_json
- 簽名：`string to_json(mixed value)`
- 參數：value 任意 LPC 值。
- 回傳：JSON 字串。
- 範例：`string s = to_json(({ 1, 2, 3 }));`
- 注意：與 json_encode 等價。

### trace
- 簽名：`mixed trace(int flag)`
- 參數：flag 追蹤開關形狀。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`trace(1);`
- 注意：指令追蹤未實作；效能追蹤用 trace_start／trace_end。

### trace_end
- 簽名：`void trace_end()`
- 參數：無。
- 回傳：無（回 0）。
- 範例：`trace_end(); // 寫出 trace 檔`
- 注意：把 trace_start 指定的檔案寫出（Chrome trace 形狀）；未啟動時無作用。

### trace_start
- 簽名：`void trace_start(string file)`
- 參數：file 輸出檔（mudlib 內路徑）。
- 回傳：無（回 0）。
- 範例：`trace_start("/data/trace.json");`
- 注意：開始計數；trace_end 才寫檔。

### traceprefix
- 簽名：`mixed traceprefix(string prefix)`
- 參數：prefix 前綴。
- 回傳：本實作一律回 0（相容 stub）。
- 範例：`traceprefix("obj");`
- 注意：追蹤前綴未實作。

### translate
- 簽名：`float *translate(float *matrix, float x, float y, float z)`
- 參數：matrix 16 float；x/y/z 位移。
- 回傳：本實作驗證後原樣回 matrix（未做變換）。
- 範例：`float *m = translate(id_matrix(), 1.0, 0.0, 0.0);`
- 注意：未實際平移，相容形狀。

### uncompress
- 簽名：`buffer uncompress(string|buffer data)`
- 參數：data zlib 壓縮資料。
- 回傳：解壓後 buffer。
- 範例：`buffer raw = uncompress(z);`
- 注意：資料損壞丟例外；解壓結果上限 400000 位元組。

### update_pluralize
- 簽名：`int update_pluralize(string word [, string plural]) / int update_pluralize(mapping table)`
- 參數：word 單字、plural 自訂複數（省略為移除自訂）；或整表 mapping 覆寫。
- 回傳：成功回 1。
- 範例：`update_pluralize("sword", "swords");`
- 注意：master 有 valid_pluralize 時先徵詢；單字驗證：非空、無空白、64 位元組內，違者丟例外。

### version
- 簽名：`string version()`
- 參數：無。
- 回傳：driver 版本字串。
- 範例：`write(version() + "\n");`
- 注意：回 "Neolith-Sharp (FluffOS-compatible LPC driver)"。

### virtualp
- 簽名：`int virtualp([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：ob 是 virtual 物件回 1，否則 0。
- 範例：`if (virtualp(room)) { }`
- 注意：virtual 物件由 master 的 compile_object 產生。

### wizardp
- 簽名：`int wizardp([object ob])`
- 參數：ob 省略為 this_object。
- 回傳：ob 有 wizard 標記回 1，否則 0。
- 範例：`if (wizardp(this_player())) { }`
- 注意：標記由 enable_wizard 設定，非帳號等級本身。

### zone_names
- 簽名：`string *zone_names()`
- 參數：無。
- 回傳：系統時區 id 陣列（排序、去重）。
- 範例：`string *zones = zone_names();`
- 注意：內容依作業系統而異。

### zone_offset
- 簽名：`int zone_offset(string zone [, int timestamp])`
- 參數：zone 時區 id；timestamp 省略為現在。
- 回傳：該時區在該時刻的 UTC 偏移秒數；時區無效回 0。
- 範例：`int off = zone_offset("Asia/Taipei"); // 28800`
- 注意：含夏令時間影響，指定 timestamp 才準。

### zonetime
- 簽名：`string zonetime(string zone [, int timestamp])`
- 參數：zone 時區 id；timestamp 省略為現在。
- 回傳：該時區時間字串。
- 範例：`write(zonetime("Asia/Taipei"));`
- 注意：時區 id 無效時退回 UTC。
