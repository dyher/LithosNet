# LithosNet efun 詳細文件（批次 A）

> 繁體中文。本批涵蓋索引中「陣列、Mapping、數學、字串、檔案、資料庫」六類，
> 共 158 個條目位置（其中 7 支跨類重複列出：`mapp`、`pointerp`、`floatp`、`intp`（三類）、
> `stringp`、`to_int`、`to_float`，故不重複計 150 支）。
> 簽名與行為以 LithosNet driver 原始碼（`src/NeolithSharp/Efuns/` 對應檔案）校準，
> 與 FluffOS／Neolith 原文件不同之處在「注意」明說。未實作或僅相容形狀者亦明說，不假裝完整。
> 全量索引見 [efun索引.md](efun索引.md)，高頻入門見 [efun-高頻詳細.md](efun-高頻詳細.md)。
>
> 通用約定：`mixed` 為任意型別；`mixed *` 為陣列；回傳 `0` 表示假／失敗／無值（視條目）；
> 函式參數 `function fn` 可傳函式指標 `(: ... :)`，多數陣列 efun 亦接受函式名稱字串
> （呼叫 this_object 同名函式，或 efun 名稱），或 `"函式名", 物件或路徑` 形狀（見 map／filter）。

## 陣列（32）

### allocate
- 簽名：`mixed *allocate(int size [, mixed fill])`
- 參數：`size` 元素個數；`fill` 省略時元素皆為 `0`，給一般值時每格填同一個值，給函式時逐格以索引呼叫 `fill(i)` 取值。
- 回傳：新陣列。
- 範例：`int *hp = allocate(5, 100); // ({ 100,100,100,100,100 })`；`int *sq = allocate(4, (: $1 * $1 :)); // ({ 0,1,4,9 })`
- 注意：`size` 小於 0 或超過設定上限（MaxArraySize）丟出執行期錯誤。`fill` 為陣列／mapping 時每格共用同一參考，改一格全改，要各自獨立請用函式形狀或 `deep_copy`。

### allocate_mapping
- 簽名：`mapping allocate_mapping(int size [, function fn])`
- 參數：`size` 預期鍵數（相容形狀）；`fn` FluffOS 的鍵值產生函式形狀。
- 回傳：空 mapping `([ ])`。
- 範例：`mapping m = allocate_mapping(16); m["hp"] = 100;`
- 注意：LithosNet 目前忽略 `size` 與 `fn`，一律回空 mapping（原始碼明註未完整支援），不要依賴 `fn` 預填內容。

### array_difference
- 簽名：`mixed *array_difference(mixed *a, mixed *b)`
- 參數：`a`、`b` 兩個陣列。
- 回傳：在 `a` 中但不在 `b` 中的元素，去重後依 `a` 的順序。
- 範例：`mixed *r = array_difference(({ 1,2,2,3 }), ({ 2 })); // ({ 1,3 })`
- 注意：非陣列參數當空陣列處理，不丟錯誤；比對用值相等（`==` 語意）。

### array_intersect
- 簽名：`mixed *array_intersect(mixed *a, mixed *b)`
- 參數：`a`、`b` 兩個陣列。
- 回傳：同時出現在兩邊的元素，去重後依 `a` 的順序。
- 範例：`mixed *r = array_intersect(({ 1,2,3 }), ({ 2,3,4 })); // ({ 2,3 })`
- 注意：非陣列參數當空陣列處理。

### array_subset
- 簽名：`int array_subset(mixed *a, mixed *b)`
- 參數：`a`、`b` 兩個陣列。
- 回傳：`a` 的每個元素都在 `b` 中時回 `1`，否則 `0`（空 `a` 回 `1`）。
- 範例：`if (array_subset(({ "sword" }), ids)) write("齊了。\n");`
- 注意：回傳是 int 不是陣列；非陣列參數當空陣列。

### array_sum
- 簽名：`mixed array_sum(mixed *arr)`
- 參數：`arr` 要加總的陣列。
- 回傳：由左至右以 LPC `+` 累加的結果；空陣列或非陣列回 `0`。
- 範例：`int total = array_sum(({ 10, 20, 30 })); // 60`
- 注意：元素可為字串（`+` 串接）或陣列（`+` 合併），型別不合時依 `+` 規則丟錯誤；第一個元素直接作為起點，不做型別轉換。

### array_union
- 簽名：`mixed *array_union(mixed *a, mixed *b)`
- 參數：`a`、`b` 兩個陣列。
- 回傳：聯集：`a` 全部元素（原樣保留，含 `a` 內部重複）加上 `b` 中未出現過的元素。
- 範例：`mixed *r = array_union(({ 1,2 }), ({ 2,3 })); // ({ 1,2,3 })`
- 注意：只對 `b` 加入的部分去重，`a` 本身的重複不會被清掉。

### array_xor
- 簽名：`mixed *array_xor(mixed *a, mixed *b)`
- 參數：`a`、`b` 兩個陣列。
- 回傳：對稱差：只出現在其中一邊的元素，去重，先 `a` 後 `b` 的順序。
- 範例：`mixed *r = array_xor(({ 1,2 }), ({ 2,3 })); // ({ 1,3 })`
- 注意：非陣列參數當空陣列處理。

### arrayp
- 簽名：`int arrayp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是陣列回 `1`，否則 `0`。
- 範例：`if (arrayp(data)) write("共 " + sizeof(data) + " 筆\n");`
- 注意：與 `pointerp` 完全相同，舊 lib 慣用 `pointerp`。

### copy
- 簽名：`mixed copy(mixed x)`
- 參數：`x` 任意值。
- 回傳：深拷貝：陣列、mapping（鍵與值）、buffer、class 逐層複製；其他型別原樣回傳。
- 範例：`mapping m = ([ "bag": ({ "sword" }) ]); mapping n = copy(m); n["bag"] += ({ "shield" }); // m 不受影響`
- 注意：LithosNet 的 `copy` 依 FluffOS 語意是深拷貝（不是淺拷貝），與 `deep_copy` 行為相同；巢狀深度超過 100 層丟錯誤；mapping 超過上限（MaxMappingSize）丟錯誤。

### deep_copy
- 簽名：`mixed deep_copy(mixed x)`
- 參數：`x` 任意值。
- 回傳：深拷貝，規則同 `copy`。
- 範例：`mixed *a = ({ ({ 1,2 }) }); mixed *b = deep_copy(a); b[0][0] = 99; // a[0][0] 仍為 1`
- 注意：物件（object）不複製，仍是同一參考；深度超過 100 層丟錯誤。

### each
- 簽名：`mixed *each(mapping m)`
- 參數：`m` 要逐筆走訪的 mapping。
- 回傳：下一筆 `({ 鍵, 值 })`；走完或 `m` 非 mapping 回空陣列 `({ })`。
- 範例：`mixed *e; while (sizeof(e = each(m))) write(e[0] + "=" + e[1] + "\n");`
- 注意：走訪狀態由 driver 依 mapping 記錄，同一 mapping 同時只能有一條走訪；走訪中增刪鍵的結果未定義，勿依賴。現代寫法建議用 `foreach (mixed k, mixed v in m)` 或 `keys()`。

### element_of
- 簽名：`mixed element_of(mixed *arr)`
- 參數：`arr` 非空陣列。
- 回傳：隨機挑一個元素。
- 範例：`string loot = element_of(({ "藥水", "卷軸", "金幣" }));`
- 注意：空陣列或非陣列丟執行期錯誤，先檢查 `sizeof`。

### filter
- 簽名：`mixed filter(mixed *arr, function fn, mixed extra...)`；亦可 `filter(mapping m, function fn, ...)`
- 參數：`arr`／`m` 來源；`fn` 判斷函式，陣列時以 `fn(元素, extra...)` 呼叫，mapping 時以 `fn(鍵, 值, extra...)` 呼叫；`fn` 亦可為函式名稱字串，或 `"名稱", 物件或路徑` 形狀。
- 回傳：判斷為真（非 0）的元素組成的新陣列；來源為 mapping 時回新 mapping。
- 範例：`int *alive = filter(hps, (: $1 > 0 :));`
- 注意：與 `filter_array` 相同；來源既非陣列也非 mapping 丟錯誤；不修改原陣列。

### filter_array
- 簽名：`mixed filter_array(mixed *arr, function fn, mixed extra...)`
- 參數：同 `filter`。
- 回傳：同 `filter`。
- 範例：`object *players = filter_array(users(), (: interactive($1) :));`
- 注意：`filter` 的別名，行為完全相同。

### flat_array
- 簽名：`mixed *flat_array(mixed *arr)`
- 參數：`arr` 陣列。
- 回傳：攤平一層的新陣列：元素是陣列的展開其元素，其餘原樣保留。
- 範例：`mixed *r = flat_array(({ ({ 1,2 }), 3, ({ 4 }) })); // ({ 1,2,3,4 })`
- 注意：只攤一層，深層巢狀需重複呼叫；非陣列參數原樣回傳。

### keys
- 簽名：`mixed *keys(mapping m)`
- 參數：`m` mapping。
- 回傳：所有鍵組成的陣列，順序與 `values` 對應。
- 範例：`foreach (mixed id in keys(inventory)) write(id + "\n");`
- 注意：非 mapping 回空陣列；鍵可為 int／string 等任意可雜湊值。別名 `m_indices`。

### map
- 簽名：`mixed map(mixed *arr, function fn, mixed extra...)`；亦可 mapping 或 string 來源
- 參數：`arr` 來源；`fn` 以 `fn(元素, extra...)` 呼叫（mapping 時 `fn(鍵, 值, extra...)`）；`fn` 形狀同 `filter`。
- 回傳：每個元素經 `fn` 轉換後的新陣列；mapping 來源回同鍵新值的 mapping；string 來源逐字（grapheme）以碼點呼叫，回傳 0 保留原字、回傳碼點換成該字，回新字串。
- 範例：`int *doubled = map(({ 1,2,3 }), (: $1 * 2 :)); // ({ 2,4,6 })`
- 注意：與 `map_array` 相同；來源型別不合丟錯誤；不修改原陣列。

### map_array
- 簽名：`mixed map_array(mixed *arr, function fn, mixed extra...)`
- 參數：同 `map`。
- 回傳：同 `map`。
- 範例：`string *names = map_array(users(), (: $1->query_name() :));`
- 注意：`map` 的別名，行為完全相同（含 mapping／string 來源）。

### map_delete
- 簽名：`void map_delete(mapping m, mixed key)`
- 參數：`m` mapping（就地修改）；`key` 要刪的鍵。
- 回傳：`0`。
- 範例：`map_delete(cooldowns, "fireball");`
- 注意：鍵不存在不丟錯誤；`m` 非 mapping 亦不丟錯誤（直接回 0）。

### mapp
- 簽名：`int mapp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是 mapping 回 `1`，否則 `0`。
- 範例：`if (mapp(data) && data["hp"]) ...`
- 注意：Mapping 類亦列此支，行為相同。

### max
- 簽名：`mixed max(mixed *arr [, int return_index])` 或 `mixed max(mixed a, mixed b)`
- 參數：陣列形狀找最大值，`return_index` 非 0 時改回最大值的索引；雙參數形狀回較大者。
- 回傳：最大值（或其索引）。
- 範例：`int best = max(({ 3,9,5 })); // 9`；`int idx = max(({ 3,9,5 }), 1); // 1`
- 注意：空陣列丟執行期錯誤；比較用 LPC 比較規則，型別混雜可能丟錯誤；並列時取先出現者。

### member_array
- 簽名：`int member_array(mixed needle, mixed *arr [, int start [, int flags]])`
- 參數：`needle` 要找的值；`arr` 陣列（亦可為 string／buffer，此時 `needle` 為 byte 值 0–255）；`start` 起始索引；`flags` 位元旗標：`2` 反向搜尋、`4` 把 `needle` 當判斷函式逐元素呼叫。
- 回傳：找到的索引，找不到回 `-1`。
- 範例：`if (member_array("sword", ids) == -1) write("沒有這把劍。\n");`
- 注意：第二參數才是陣列（順序勿顛倒）；反向搜尋時 `start` 是自尾端往前的偏移；string／buffer 形狀 `needle` 超出 0–255 直接回 `-1`。

### min
- 簽名：`mixed min(mixed *arr [, int return_index])` 或 `mixed min(mixed a, mixed b)`
- 參數：同 `max`，改找最小值。
- 回傳：最小值（或其索引）。
- 範例：`int dmg = min(({ 10, 3, 7 })); // 3`
- 注意：空陣列丟執行期錯誤；並列時取先出現者。

### pointerp
- 簽名：`int pointerp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是陣列回 `1`，否則 `0`。
- 範例：`if (pointerp(arg)) ...`
- 注意：與 `arrayp` 相同；Mapping 類亦列此支。

### reverse_array
- 簽名：`mixed *reverse_array(mixed *arr)`
- 參數：`arr` 陣列。
- 回傳：元素順序反轉的新陣列。
- 範例：`mixed *r = reverse_array(({ 1,2,3 })); // ({ 3,2,1 })`
- 注意：非陣列回 `0`；不修改原陣列。

### shuffle
- 簽名：`mixed *shuffle(mixed *arr)`
- 參數：`arr` 陣列。
- 回傳：隨機洗牌後的新陣列（Fisher–Yates）。
- 範例：`mixed *deck = shuffle(allocate(52, (: $1 :)));`
- 注意：非陣列回 `0`；不修改原陣列；用一般亂數，抽獎等需防作弊情境請改 `secure_random` 自行洗。

### sizeof_array
- 簽名：`int sizeof_array(mixed *arr)`
- 參數：`arr` 陣列。
- 回傳：元素個數；非陣列回 `0`。
- 範例：`int n = sizeof_array(items);`
- 注意：只認陣列；mapping／string 請用 `sizeof`（通用）。

### sort_array
- 簽名：`mixed *sort_array(mixed *arr [, int direction | function cmp])`
- 參數：`arr` 陣列；第二參數省略或 `0`／正數為自然升序，負數為降序；給函式時為比較函式 `cmp(a, b)`，回傳負／0／正表示 a 在前／相等／在後。
- 回傳：排序後的新陣列。
- 範例：`int *r = sort_array(({ 3,1,2 })); // ({ 1,2,3 })`；`object *r2 = sort_array(users(), (: $1->query_level() - $2->query_level() :));`
- 注意：非陣列丟錯誤；不修改原陣列；自然序用 LPC 比較規則，型別混雜可能丟錯誤；函式形狀為插入排序，大陣列效能較差。

### unique_array
- 簽名：`mixed *unique_array(mixed *arr, mixed sep)`
- 參數：`arr` 陣列；`sep` 分組鍵：給 `0` 以元素本身分組，給函式／名稱以 `sep(元素)` 的回傳分組。
- 回傳：陣列的陣列，每組一個子陣列，組序依首次出現順序，組內保留原順序。
- 範例：`mixed *g = unique_array(({ "a","b","a" }), 0); // ({ ({ "a","a" }), ({ "b" }) })`
- 注意：`sep` 為必填（傳 `0` 表示用元素本身）；非陣列丟錯誤。

### unique_mapping
- 簽名：`mapping unique_mapping(mixed *arr, function fn)`
- 參數：`arr` 陣列；`fn` 以 `fn(元素)` 回傳分組鍵（函式／名稱形狀同 `map`）。
- 回傳：mapping，鍵為分組鍵、值為該組元素陣列；鍵依自然序排序。
- 範例：`mapping by_lv = unique_mapping(users(), (: $1->query_level() :));`
- 注意：組內元素順序與原陣列相反（逐筆插到組首）；`fn` 為名稱字串且呼叫失敗時該元素歸入鍵 `0`；非陣列丟錯誤。

### values
- 簽名：`mixed *values(mapping m)`
- 參數：`m` mapping。
- 回傳：所有值組成的陣列，順序與 `keys` 對應。
- 範例：`int total = array_sum(values(prices));`
- 注意：非 mapping 回空陣列。別名 `m_values`。

## Mapping（22）

> 本類依索引歸類，含 mapping 操作、型別判斷（`*p`）與型別轉換（`to_*`）。

### allocate_buffer
- 簽名：`buffer allocate_buffer(int size)`
- 參數：`size` 位元組數，內容填 0。
- 回傳：新 buffer。
- 範例：`buffer b = allocate_buffer(16); write_buffer(b, 0, "PKT");`
- 注意：`size` 小於 0 或大於 16 MiB（16777216）丟執行期錯誤。

### buffer_to_string
- 簽名：`string buffer_to_string(buffer b)`
- 參數：`b` buffer。
- 回傳：位元組原樣轉成的字串；非 buffer 回空字串 `""`。
- 範例：`string s = buffer_to_string(read_buffer("/data/blob.bin"));`
- 注意：不做編碼轉換，位元組即字串內容；反向操作為 `string_to_buffer`（已註冊但未列入本批索引類別）；需依字元集解碼請用 `string_decode`。

### bufferp
- 簽名：`int bufferp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是 buffer 回 `1`，否則 `0`。
- 範例：`if (bufferp(data)) write("位元組數 " + sizeof(data) + "\n");`
- 注意：字串不是 buffer，兩者分開判斷。

### classp
- 簽名：`int classp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是 class 實例回 `1`，否則 `0`。
- 範例：`if (classp(point)) write(point->x + "\n");`
- 注意：`assemble_class` 產生的無名 class 亦回 `1`。

### floatp
- 簽名：`int floatp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是 float 回 `1`，否則 `0`（int 回 `0`）。
- 範例：`if (floatp(ratio)) ...`
- 注意：字串類亦列此支，行為相同。

### functionp
- 簽名：`int functionp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是函式指標回 `1`，否則 `0`。
- 範例：`if (functionp(cb)) evaluate(cb);`
- 注意：函式名稱字串不是函式指標，回 `0`。

### intp
- 簽名：`int intp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是 int 回 `1`，否則 `0`。
- 範例：`if (intp(arg)) hp = arg;`
- 注意：undefined（未賦值）與已 destruct 的物件亦回 `1`（FluffOS 相容語意，兩者在 LPC 中皆視同 0）；數學、字串類亦列此支。

### m_indices
- 簽名：`mixed *m_indices(mapping m)`
- 參數：`m` mapping。
- 回傳：所有鍵組成的陣列。
- 範例：`mixed *ids = m_indices(prices);`
- 注意：`keys` 的別名；非 mapping 回空陣列。

### m_sizeof
- 簽名：`int m_sizeof(mapping m)`
- 參數：`m` mapping。
- 回傳：鍵的個數；非 mapping 回 `0`。
- 範例：`int n = m_sizeof(inventory);`
- 注意：與 `sizeof(m)` 對 mapping 的結果相同。

### m_values
- 簽名：`mixed *m_values(mapping m)`
- 參數：`m` mapping。
- 回傳：所有值組成的陣列，順序與 `m_indices` 對應。
- 範例：`mixed *vals = m_values(prices);`
- 注意：`values` 的別名；非 mapping 回空陣列。

### mapp
- 簽名：`int mapp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是 mapping 回 `1`，否則 `0`。
- 範例：`if (mapp(data)) ...`
- 注意：陣列類亦列此支，行為相同。

### nullp
- 簽名：`int nullp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是 undefined（未賦值／無回傳值）回 `1`，否則 `0`。
- 範例：`if (nullp(m["missing"])) write("沒這個鍵\n");`
- 注意：整數 `0` 不是 undefined，`nullp(0)` 回 `0`；與 `undefinedp` 相同。

### objectp
- 簽名：`int objectp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是未 destruct 的物件回 `1`，否則 `0`。
- 範例：`if (objectp(target)) target->die();`
- 注意：已 destruct 的物件回 `0`（視同 0），可直接用來檢查物件是否還活著。

### pointerp
- 簽名：`int pointerp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是陣列回 `1`，否則 `0`。
- 範例：`if (pointerp(arg)) ...`
- 注意：與 `arrayp` 相同；陣列類亦列此支。

### stringp
- 簽名：`int stringp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是字串回 `1`，否則 `0`。
- 範例：`if (stringp(name) && strlen(name)) ...`
- 注意：buffer 回 `0`；字串類亦列此支。

### to_array
- 簽名：`mixed *to_array(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 已是陣列則原樣回傳（同一參考），否則回單元素陣列 `({ x })`。
- 範例：`mixed *list = to_array(arg); // arg 單值或陣列都可走 foreach`
- 注意：字串不會被拆成字元陣列，而是包成單元素。

### to_float
- 簽名：`float to_float(mixed x)`
- 參數：`x` 任意值。
- 回傳：float 值：int 直接轉、字串解析開頭的數字部分（含小數與指數），其餘型別或解析失敗回 `0.0`。
- 範例：`float r = to_float("3.5倍"); // 3.5`
- 注意：只解析字串開頭（略過前導空白與正負號），尾巴雜字忽略；失敗回 `0.0` 不丟錯誤，輸入驗證自己做；字串類亦列此支。

### to_int
- 簽名：`int to_int(mixed x)`
- 參數：`x` 任意值。
- 回傳：int 值：float 截斷小數、字串解析開頭整數、buffer 回其長度，其餘型別或解析失敗回 `0`。
- 範例：`int n = to_int("42件"); // 42`；`int m = to_int(3.9); // 3`
- 注意：字串小數部分不解析（`to_int("3.9")` 為 `3`）；失敗回 `0` 不丟錯誤；字串類亦列此支。

### to_mapping
- 簽名：`mapping to_mapping(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 已是 mapping 則原樣回傳，否則回空 mapping。
- 範例：`mapping m = to_mapping(data); // 保證可安全讀 m["hp"]`
- 注意：不做內容轉換，陣列傳入也只回空 mapping，勿期待自動配對。

### to_string
- 簽名：`string to_string(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 的文字表示（與字串串接 `"" + x` 相同規則）。
- 範例：`string s = to_string(123); // "123"`
- 注意：陣列／mapping 的文字表示僅供顯示除錯，存檔序列化請用 `save_variable`。

### typeof
- 簽名：`string typeof(mixed x)`
- 參數：`x` 任意值。
- 回傳：型別名稱字串：`"int"`、`"float"`、`"string"`、`"array"`、`"mapping"`、`"object"`、`"function"`、`"buffer"`、`"class"`、`"promise"`。
- 範例：`write(typeof(data) + "\n");`
- 注意：undefined 與已 destruct 物件回 `"int"`。

### undefinedp
- 簽名：`int undefinedp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是 undefined 回 `1`，否則 `0`。
- 範例：`if (undefinedp(m["key"])) m["key"] = 0;`
- 注意：與 `nullp` 相同；整數 `0` 回 `0`。

## 數學（29）

> 三角函數與反三角函數皆用弧度。向量類（`distance`、`dotprod`、`norm`、`angle`）
> 的向量為數字陣列，元素須為 int／float，兩向量長度須一致，否則丟執行期錯誤。

### abs
- 簽名：`mixed abs(mixed x)`
- 參數：`x` int 或 float。
- 回傳：絕對值，型別與輸入相同；非數字回 `0`。
- 範例：`int d = abs(hp - maxhp);`
- 注意：字串等非數字不丟錯誤、直接回 `0`，傳入前自行驗證。

### acos
- 簽名：`float acos(float x)`
- 參數：`x` 介於 -1 與 1 之間。
- 回傳：反餘弦值（弧度，0 到 π）。
- 範例：`float a = acos(0.5); // 約 1.047`
- 注意：`x` 超出 [-1, 1] 丟執行期錯誤（domain error），浮點誤差可能讓 `dot/(|u||v|)` 略超界，先夾值。

### angle
- 簽名：`float angle(float *u, float *v)`
- 參數：`u`、`v` 同維度數字陣列。
- 回傳：兩向量夾角（弧度，0 到 π）。
- 範例：`float a = angle(({ 1,0 }), ({ 0,1 })); // 約 1.571（90 度）`
- 注意：任一向量為零向量丟執行期錯誤。

### asin
- 簽名：`float asin(float x)`
- 參數：`x` 介於 -1 與 1 之間。
- 回傳：反正弦值（弧度，-π/2 到 π/2）。
- 範例：`float a = asin(1.0); // 約 1.571`
- 注意：超出 [-1, 1] 丟執行期錯誤。

### atan
- 簽名：`float atan(float x)` 或 `float atan(float y, float x)`
- 參數：單參數為比值；雙參數為 `y`、`x` 座標分量（atan2 語意，依象限定角度）。
- 回傳：反正切值（弧度；雙參數形狀 -π 到 π）。
- 範例：`float dir = atan(dy, dx); // 朝向角`
- 注意：算方向角請用雙參數形狀，單參數分不出象限。

### ceil
- 簽名：`float ceil(float x)`
- 參數：`x` 數字。
- 回傳：不小於 `x` 的最小整數值（仍為 float）。
- 範例：`float pages = ceil(7.2); // 8.0`；`int n = to_int(ceil(items / 10.0));`
- 注意：回傳 float，要 int 再 `to_int`。

### cos
- 簽名：`float cos(float x)`
- 參數：`x` 弧度。
- 回傳：餘弦值。
- 範例：`float dx = cos(dir) * speed;`
- 注意：角度轉弧度乘 `3.14159265 / 180.0`。

### distance
- 簽名：`float distance(float *u, float *v)`
- 參數：`u`、`v` 同維度數字陣列（座標點）。
- 回傳：兩點歐氏距離。
- 範例：`float d = distance(({ x1, y1 }), ({ x2, y2 })); if (d <= 5.0) ...`
- 注意：維度不一致或元素非數字丟錯誤；只需比較遠近時可用距離平方省開根號，但本 efun 直接回距離。

### dotprod
- 簽名：`float dotprod(float *u, float *v)`
- 參數：`u`、`v` 同維度數字陣列。
- 回傳：內積。
- 範例：`float facing = dotprod(forward, to_target); // >0 表示在前方`
- 注意：維度不一致丟錯誤。

### dump_prog
- 簽名：`mixed dump_prog([object ob [, int flag [, string file]]])`
- 參數：`ob` 目標物件（省略為 this_object）；`flag` 相容形狀（忽略）；`file` 給路徑時把傾印寫入該檔（mudlib 內相對路徑，自動建目錄）。
- 回傳：未給 `file` 回傾印字串（程式名、函式清單與逐行 bytecode）；給 `file` 回 `0`。
- 範例：`write(dump_prog(this_object()));`；`dump_prog(room, 0, "/log/room.dump");`
- 注意：除錯用途，輸出格式為 LithosNet 自有形狀，不保證與 FluffOS 相同；物件不存在回空字串。

### exp
- 簽名：`float exp(float x)`
- 參數：`x` 指數。
- 回傳：e 的 `x` 次方。
- 範例：`float decay = exp(-0.1 * seconds);`
- 注意：`x` 過大回傳溢位為無限大（inf），後續運算自行防護。

### floor
- 簽名：`float floor(float x)`
- 參數：`x` 數字。
- 回傳：不大於 `x` 的最大整數值（仍為 float）。
- 範例：`int grid = to_int(floor(x / 32.0));`
- 注意：負數向更小方向取整（`floor(-1.5)` 為 `-2.0`），與 `to_int` 截斷不同。

### intp
- 簽名：`int intp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是 int 回 `1`，否則 `0`。
- 範例：`if (intp(arg)) ...`
- 注意：undefined 與已 destruct 物件亦回 `1`；Mapping、字串類亦列此支。

### log
- 簽名：`float log(float x)`
- 參數：`x` 必須大於 0。
- 回傳：自然對數（以 e 為底）。
- 範例：`float v = log(2.718281828); // 約 1.0`
- 注意：`x <= 0` 丟執行期錯誤；換底公式 `log(x) / log(底)`。

### log10
- 簽名：`float log10(float x)`
- 參數：`x` 必須大於 0。
- 回傳：以 10 為底的對數。
- 範例：`int digits = to_int(floor(log10(n))) + 1;`
- 注意：`x <= 0` 丟執行期錯誤。

### matrix
- 簽名：`mixed *matrix(mixed *a, ...)`
- 參數：相容形狀參數。
- 回傳：第一個參數若為陣列原樣回傳，否則回空陣列。
- 範例：`mixed *m = matrix(({ 1,2 }), ({ 3,4 })); // ({ 1,2 })，僅相容形狀`
- 注意：LithosNet 未實作矩陣運算，此支僅讓舊 lib 呼叫不致出錯、保持型別正確，不要依賴它算任何東西。

### norm
- 簽名：`float norm(float *u)`
- 參數：`u` 數字陣列（向量）。
- 回傳：向量長度（各分量平方和開根號）。
- 範例：`float len = norm(({ 3, 4 })); // 5.0`
- 注意：元素非數字或非陣列丟錯誤。

### perf_counter_ns
- 簽名：`int perf_counter_ns()`
- 參數：無。
- 回傳：單調遞增的高解析計數，單位奈秒。
- 範例：`int t0 = perf_counter_ns(); do_work(); write("耗時 " + (perf_counter_ns() - t0) / 1000000 + " ms\n");`
- 注意：起點任意，只有兩次呼叫的差值有意義；不可當牆上時鐘。

### pow
- 簽名：`float pow(float base, float exp)`
- 參數：`base` 底數；`exp` 指數。
- 回傳：`base` 的 `exp` 次方（float）。
- 範例：`float area = pow(r, 2.0) * 3.14159265;`
- 注意：負底數配小數指數等無定義情形回 NaN，不丟錯誤；整數次方可用 `*` 連乘保持 int。

### random
- 簽名：`int random(int n)`
- 參數：`n` 上限（不含）。
- 回傳：`0` 到 `n-1` 的隨機整數；`n <= 0` 回 `0`。
- 範例：`int dmg = 10 + random(11); // 10..20`
- 注意：一般遊戲亂數，非密碼學安全；抽獎、防作弊請用 `secure_random`。

### real_time
- 簽名：`int real_time()`
- 參數：無。
- 回傳：目前 Unix 時間（秒，UTC epoch）。
- 範例：`int now = real_time();`
- 注意：不受 mudlib 內時間偏移影響的真實牆上時間；遊戲內時間請用 lib 自己的時間系統。

### restore_variable
- 簽名：`mixed restore_variable(string s)`
- 參數：`s` 由 `save_variable` 產生的序列化字串。
- 回傳：還原後的值（int／float／string／array／mapping／class 等）。
- 範例：`mixed data = restore_variable(read_file("/data/state.txt"));`
- 注意：還原受陣列／mapping 大小上限約束；格式損壞時的行為依序列化器，外部輸入先驗證；物件參考不保存。

### round
- 簽名：`float round(float x)`
- 參數：`x` 數字。
- 回傳：四捨五入到整數值（仍為 float）；恰 .5 時取偶數（banker's rounding，如 `round(2.5)` 為 `2.0`、`round(3.5)` 為 `4.0`）。
- 範例：`int price = to_int(round(base * 1.05));`
- 注意：.5 取偶與一般直覺不同，金額計算需注意。

### save_variable
- 簽名：`string save_variable(mixed x)`
- 參數：`x` 任意可序列化值。
- 回傳：序列化字串，可用 `restore_variable` 還原。
- 範例：`write_file("/data/state.txt", save_variable(([ "hp": 100 ])), 1);`
- 注意：物件、函式等參考型別不保證可還原；存玩家資料優先用 `save_object` 或資料庫。

### secure_random
- 簽名：`int secure_random(int n)`
- 參數：`n` 上限（不含），必須大於 0。
- 回傳：`0` 到 `n-1` 的密碼學安全隨機整數。
- 範例：`int roll = secure_random(100); // 抽獎、防作弊`
- 注意：`n <= 0` 丟執行期錯誤（與 `random` 回 0 不同）；效能成本高於 `random`，一般戰鬥亂數不必用。

### sin
- 簽名：`float sin(float x)`
- 參數：`x` 弧度。
- 回傳：正弦值。
- 範例：`float dy = sin(dir) * speed;`
- 注意：角度先轉弧度。

### sprintf_number
- 簽名：`mixed sprintf_number(mixed x, ...)`
- 參數：相容形狀參數。
- 回傳：第一個參數原樣回傳。
- 範例：`mixed v = sprintf_number(1234); // 1234，僅相容形狀`
- 注意：LithosNet 未實作數字格式化，此支僅相容形狀；千分位等格式請用 `sprintf` 自行處理。

### sqrt
- 簽名：`float sqrt(float x)`
- 參數：`x` 必須不小於 0。
- 回傳：平方根。
- 範例：`float d = sqrt(dx * dx + dy * dy);`
- 注意：`x < 0` 丟執行期錯誤。

### tan
- 簽名：`float tan(float x)`
- 參數：`x` 弧度。
- 回傳：正切值。
- 範例：`float slope = tan(dir);`
- 注意：接近 π/2 奇數倍時值趨近無限大，數值不穩定。

## 字串（44）

> 字串長度與索引以 grapheme cluster（使用者感知字元）為單位，非位元組：
> 中文字、組合字元各算 1。顯示寬度另見 `strwidth`。

### assemble_class
- 簽名：`class assemble_class(mixed *fields)`
- 參數：`fields` 欄位值陣列。
- 回傳：無名 class，欄位依序為陣列元素；非陣列回空欄位 class。
- 範例：`class c = assemble_class(({ 10, 20 })); write(fetch_class_member(c, 0) + "\n"); // 10`
- 注意：低階 efun，一般程式用 `new(class 名稱, ...)`；欄位存取用 `fetch_class_member`／`store_class_member`。

### base_name
- 簽名：`string base_name([object|string ob])`
- 參數：`ob` 物件或檔名字串，省略為 this_object。
- 回傳：去掉 clone 編號（`#數字`）的程式檔名，如 `"/obj/sword"`。
- 範例：`if (base_name(target) == "/obj/sword") ...`
- 注意：參數型別不合回 `0`；字串參數會先正規化路徑。

### capitalize
- 簽名：`string capitalize(string s)`
- 參數：`s` 字串。
- 回傳：第一個位元組轉大寫的新字串，其餘不變。
- 範例：`string s = capitalize("sword"); // "Sword"`
- 注意：僅 ASCII 安全；首字為多位元組字元（中文等）時不要用，可能破壞編碼。

### char_to_utf8
- 簽名：`string char_to_utf8(int codepoint)` 或 `string char_to_utf8(int *codepoints)`
- 參數：單一 Unicode 碼點，或碼點陣列。
- 回傳：對應的 UTF-8 字串。
- 範例：`string s = char_to_utf8(0x528D); // "劍"`；`string t = char_to_utf8(({ 72, 105 })); // "Hi"`
- 注意：無效碼點（負數、超過 0x10FFFF、代理區）丟執行期錯誤；反向見 `utf8_to_char`。

### clear_bit
- 簽名：`string clear_bit(string bits, int bit)`
- 參數：`bits` 位元字串（每字元打包 6 位元，MudOS 格式）；`bit` 位元索引（0 起）。
- 回傳：清除該位元後的新字串。
- 範例：`flags = clear_bit(flags, 3);`
- 注意：`bit` 小於 0 或大於 12000 丟錯誤；超出字串長度的位元回原字串不變（不延長，與 `set_bit` 不同）；字元不在合法位元圖樣範圍丟錯誤。

### crypt
- 簽名：`string crypt(string text [, string seed])`
- 參數：`text` 明文（通常密碼）；`seed` 鹽值／先前 crypt 結果，省略或空字串自動產生。
- 回傳：Unix crypt 雜湊字串。
- 範例：`string h = crypt(password); if (crypt(input, h) == h) write("密碼正確\n");`
- 注意：驗證方式是把存下的雜湊當 seed 再算一次比對；舊式 crypt 強度有限，新帳號密碼建議用 `mmorpg_password_hash`（MMORPG 引擎類）。

### explode
- 簽名：`string *explode(string s, string sep)`
- 參數：`s` 原字串；`sep` 分隔字串。
- 回傳：切分後的字串陣列。
- 範例：`string *parts = explode("a,b,c", ","); // ({ "a","b","c" })`
- 注意：`sep` 為空字串時逐 grapheme 切分；`s` 為空字串回空陣列；開頭／結尾連續分隔的空欄位處理受 driver 設定（ReversibleExplodeString／SaneExplodeString）影響，需精確往返（`implode(explode(s, sep), sep) == s`）請用 `explode_reversible`。

### explode_reversible
- 簽名：`string *explode_reversible(string s, string sep)`
- 參數：同 `explode`。
- 回傳：切分陣列，保留所有空欄位，保證 `implode(結果, sep)` 還原原字串。
- 範例：`string *p = explode_reversible(",a,,b,", ","); // ({ "","a","","b","" })`
- 注意：`s` 為空字串仍回空陣列（往返例外）；`sep` 空字串逐 grapheme 切分。

### fetch_class_member
- 簽名：`mixed fetch_class_member(class c, int index)`
- 參數：`c` class 實例；`index` 欄位索引（0 起，依宣告順序）。
- 回傳：該欄位值。
- 範例：`mixed x = fetch_class_member(point, 0);`
- 注意：`c` 非 class 或索引越界丟執行期錯誤；一般程式直接用 `point->x`。

### floatp
- 簽名：`int floatp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是 float 回 `1`，否則 `0`。
- 範例：`if (floatp(ratio)) ...`
- 注意：Mapping 類亦列此支，行為相同。

### function_exists
- 簽名：`string function_exists(string name [, object ob [, int include_private]])`
- 參數：`name` 函式名；`ob` 目標物件（省略 this_object）；`include_private` 非 0 時連 private／protected／static 一併算。
- 回傳：定義該函式的程式檔名（去副檔名）；不存在或被可見性排除回 `0`。
- 範例：`if (function_exists("query_hp", target)) hp = target->query_hp();`
- 注意：預設不含 private／protected／static；繼承來的函式回傳其定義檔而非 `ob` 本身。

### function_owner
- 簽名：`object function_owner(function fn)`
- 參數：`fn` 函式指標。
- 回傳：該函式所屬物件；非函式指標回 `0`。
- 範例：`object owner = function_owner(cb);`
- 注意：efun 指標等無所屬物件者回 `0`。

### functions
- 簽名：`mixed *functions(object ob [, int flag])`
- 參數：`ob` 物件；`flag` 位元旗標：`1` 回詳細列、`2` 只列 `ob` 自身程式定義的函式（不含繼承）。
- 回傳：預設函式名稱字串陣列；`flag & 1` 時每列為 `({ 名稱, 參數個數, 回傳型別, 參數型別... })`。
- 範例：`string *fns = functions(this_object());`
- 注意：內部函式（名稱含 `@` 或以 `__` 開頭）不列出；`ob` 無效回空陣列。

### hash
- 簽名：`int hash(string s [, int max])` 或 `string hash(string algo, string data)`
- 參數：整數形狀：`s` 字串、`max` 給正數時結果取餘數落在 `[0, max)`；字串形狀：`algo` 演算法名、`data` 資料。
- 回傳：整數形狀回穩定雜湊值（31 進位累加）；字串形狀回小寫 hex 摘要，支援 `md5`、`sha1`、`sha224`、`sha256`、`sha384`、`sha512`、`sha3-224`、`sha3-256`、`sha3-384`、`sha3-512`、`md4`、`ripemd160`、`blake2s256`、`blake2b512`、`sm3`。
- 範例：`int bucket = hash(name, 64);`；`string digest = hash("sha256", data);`
- 注意：兩形狀以第二參數型別區分（字串＝演算法形狀）；未知演算法丟錯誤；整數形狀僅供分桶等用途，非密碼學雜湊。

### implode
- 簽名：`string implode(string *arr, string sep)` 或 `mixed implode(mixed *arr, function fn [, mixed init])`
- 參數：字串形狀：`arr` 字串陣列、`sep` 分隔字串（省略為空）；函式形狀：`fn` 摺疊函式 `fn(累積值, 元素)`、`init` 起始值（省略以第一元素為起點）。
- 回傳：串接後字串；函式形狀回摺疊結果（空陣列回 `init`，未給 `init` 回 `0`）。
- 範例：`string s = implode(({ "a","b","c" }), ","); // "a,b,c"`；`int sum = implode(({ 1,2,3 }), (: $1 + $2 :), 0); // 6`
- 注意：字串形狀下非字串元素被跳過（不轉字串、不留分隔）；非函式分隔時傳第三參數丟錯誤。

### intp
- 簽名：`int intp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是 int 回 `1`，否則 `0`。
- 範例：`if (intp(arg)) ...`
- 注意：undefined 與已 destruct 物件亦回 `1`；Mapping、數學類亦列此支。

### lower_case
- 簽名：`string lower_case(string s)`
- 參數：`s` 字串。
- 回傳：轉小寫的新字串。
- 範例：`string cmd = lower_case(input);`
- 注意：逐位元組轉換，僅 ASCII 安全；含中文等 UTF-8 內容時勿用，可能破壞多位元組序列。

### ltrim
- 簽名：`string ltrim(string s [, string chars])`
- 參數：`s` 字串；`chars` 要去掉的字元集合，省略為空白字元（空格、tab、換行、CR）。
- 回傳：去掉開頭指定字元的新字串。
- 範例：`string s = ltrim("  hello  "); // "hello  "`
- 注意：`chars` 是字元集合不是前綴字串；以字元（UTF-16 code unit）比對，中文集合亦可。

### next_bit
- 簽名：`int next_bit(string bits [, int from])`
- 參數：`bits` 位元字串；`from` 起始位元（省略 -1，從頭找）。
- 回傳：`from` 之後第一個為 1 的位元索引；沒有回 `-1`。
- 範例：`int b = -1; while ((b = next_bit(flags, b)) != -1) write("旗標 " + b + "\n");`
- 注意：位元打包格式同 `set_bit`（每字元 6 位元）。

### oldcrypt
- 簽名：`string oldcrypt(string text [, string seed])`
- 參數：同 `crypt`。
- 回傳：舊式（MudOS 相容）crypt 雜湊字串。
- 範例：`string h = oldcrypt(password, stored);`
- 注意：僅供驗證舊 lib 存下的密碼雜湊；新密碼勿用，見 `crypt` 注意。

### printf
- 簽名：`void printf(string fmt, mixed args...)`
- 參數：同 `sprintf`。
- 回傳：`0`；格式化結果直接送給目前玩家（this_player）。
- 範例：`printf("%s Lv.%d HP %d/%d\n", name, lv, hp, maxhp);`
- 注意：等同 `write(sprintf(...))`；無 this_player 時不送出。

### repeat_string
- 簽名：`string repeat_string(string s, int n)`
- 參數：`s` 要重複的字串；`n` 次數。
- 回傳：`s` 重複 `n` 次的字串；`n <= 0` 或 `s` 為空回空字串。
- 範例：`string line = repeat_string("-", 40);`
- 注意：總長超過設定上限（MaxStringLength）時截斷，可能切在重複圖樣中間。

### replace_string
- 簽名：`string replace_string(string s, string from, string to [, int count | int first, int last])`
- 參數：`s` 原字串；`from` 要找的子字串；`to` 取代內容；四參數形狀 `count` 為最多取代次數（0 或省略＝全部）；五參數形狀只取代第 `first` 到第 `last` 次出現（1 起算，`last` 為 0 表示到結尾）。
- 回傳：取代後的新字串。
- 範例：`string s = replace_string("a-a-a", "a", "b", 2); // "b-b-a"`；`string t = replace_string("a-a-a", "a", "b", 2, 3); // "a-b-b"`
- 注意：`from` 為空字串回原字串；五參數形狀 `first > last`（且 `last` 非 0）回原字串。

### rtrim
- 簽名：`string rtrim(string s [, string chars])`
- 參數：同 `ltrim`。
- 回傳：去掉結尾指定字元的新字串。
- 範例：`string s = rtrim("  hello  "); // "  hello"`
- 注意：`chars` 是字元集合不是後綴字串。

### set_bit
- 簽名：`string set_bit(string bits, int bit)`
- 參數：`bits` 位元字串；`bit` 位元索引（0 起）。
- 回傳：設定該位元後的新字串；長度不足時自動延長（補空白字元）。
- 範例：`string flags = ""; flags = set_bit(flags, 3); if (test_bit(flags, 3)) ...`
- 注意：`bit` 小於 0 或大於 12000 丟錯誤；每字元打包 6 位元，字串內容非一般文字，勿直接顯示或存成文字欄位而不自知。

### sizeof
- 簽名：`int sizeof(mixed x)`
- 參數：`x` 任意值。
- 回傳：陣列元素數、mapping 鍵數、字串 grapheme 數、buffer 位元組數、class 欄位數；其他型別回 `0`。
- 範例：`int n = sizeof(items); int w = sizeof("劍"); // 1`
- 注意：字串回 grapheme 數不是位元組數、也不是顯示寬度（寬度用 `strwidth`）。

### sprintf
- 簽名：`string sprintf(string fmt, mixed args...)`
- 參數：`fmt` 格式字串；`args` 依序對應格式碼。轉換字元：`%d`／`%i` 整數、`%x`／`%X` 十六進位、`%o` 八進位、`%b` 二進位、`%f`／`%g`／`%e`／`%E` 浮點、`%s` 字串、`%c` 字元、`%O` 值傾印、`%%` 百分號本身。旗標支援 `-` 靠左、`+` 顯示正號、`0` 補零、`#`、`|` 置中、`=`、`@` 陣列展開、`:`，寬度與精度（`%10s`、`%.2f`、`%*d` 以參數給寬度），及 `'填充字串'` 自訂填充。
- 回傳：格式化字串。
- 範例：`string s = sprintf("%-10s Lv.%3d HP %d/%d", name, lv, hp, maxhp);`；`string t = sprintf("%.1f%%", ratio * 100.0);`
- 注意：`fmt` 非字串丟錯誤；參數不足時缺值以 `0` 代入；寬度超過字串上限丟錯誤；寬度計算以顯示寬度為準（中文算 2 欄），排版表格可直接對齊。

### sprintf_old
- 簽名：`string sprintf_old(string fmt, mixed args...)`
- 參數：同 `sprintf`。
- 回傳：同 `sprintf`。
- 範例：`string s = sprintf_old("%d", 42);`
- 注意：LithosNet 與 `sprintf` 共用同一實作，僅供舊 lib 相容，新程式用 `sprintf`。

### store_class_member
- 簽名：`class store_class_member(class c, int index, mixed value)`
- 參數：`c` class 實例（就地修改）；`index` 欄位索引；`value` 新值。
- 回傳：`c` 本身。
- 範例：`store_class_member(point, 0, 99);`
- 注意：`c` 非 class 或索引越界丟錯誤；一般程式用 `point->x = 99;`。

### strcmp
- 簽名：`int strcmp(string a, string b)`
- 參數：`a`、`b` 兩字串。
- 回傳：位元組序比較結果：`a < b` 回 `-1`、相等 `0`、`a > b` 回 `1`。
- 範例：`string *sorted = sort_array(names, (: strcmp($1, $2) :));`
- 注意：只回正負號不回差值；位元組序非語言學排序，中文依 UTF-8 位元組序。

### string_decode
- 簽名：`string string_decode(buffer|string|int *data [, string charset])`
- 參數：`data` 位元組資料（buffer、字串或 byte 陣列）；`charset` 字元集，省略為 `"utf-8"`，支援別名正規化（`utf8`、`latin1`、`ascii` 等）及對照表字元集（如 Big5／GBK 類）。
- 回傳：解碼後的字串。
- 範例：`string s = string_decode(read_buffer("/data/big5.txt"), "big5");`
- 注意：未知字元集丟錯誤；結尾多餘的 0 位元組會被修剪（保留至多一個）；解碼失敗字元的替換行為依字元集實作。

### string_difference
- 簽名：`int string_difference(string a, string b)`
- 參數：`a`、`b` 兩字串。
- 回傳：Levenshtein 編輯距離（插入／刪除／取代各算 1）。
- 範例：`if (string_difference(input, "sword") <= 1) write("你是指 sword 嗎？\n");`
- 注意：以 UTF-16 code unit 計算，組合字元／代理對可能與 grapheme 直覺不同；長字串為 O(n×m)，勿對大文本呼叫。

### string_encode
- 簽名：`buffer string_encode(string s [, string charset])`
- 參數：`s` 字串（亦可 buffer，視為 UTF-8 內容）；`charset` 字元集，省略 `"utf-8"`。
- 回傳：編碼後的 buffer。
- 範例：`write_buffer("/data/out.txt", 0, string_encode(text, "big5"));`
- 注意：未知字元集丟錯誤；無法表示的字元替換行為依字元集實作；反向見 `string_decode`。

### stringp
- 簽名：`int stringp(mixed x)`
- 參數：`x` 任意值。
- 回傳：`x` 是字串回 `1`，否則 `0`。
- 範例：`if (stringp(arg) && strlen(arg)) ...`
- 注意：Mapping 類亦列此支，行為相同。

### strlen
- 簽名：`int strlen(string s)`
- 參數：`s` 字串。
- 回傳：grapheme cluster 數（中文字、組合字元各算 1）。
- 範例：`int n = strlen("劍客"); // 2`
- 注意：不是位元組數、不是顯示寬度；與 `sizeof(s)` 相同。

### strsrch
- 簽名：`int strsrch(string s, string|int needle [, int reverse])`
- 參數：`s` 原字串；`needle` 子字串，或 int 碼點（找該字元）；`reverse` 非 0 時找最後一次出現。
- 回傳：找到位置的 grapheme 索引（0 起），找不到回 `-1`。
- 範例：`int i = strsrch("a/b/c", "/", 1); // 3`
- 注意：回傳 grapheme 索引非位元組偏移，可直接配字串索引 `s[i]`；`needle` 為 int `0` 時回字串 grapheme 長度；無效碼點丟錯誤；比對須落在 grapheme 邊界（如單獨 `\n` 不會配到 CRLF 內部）。

### strwidth
- 簽名：`int strwidth(string s)`
- 參數：`s` 字串。
- 回傳：終端顯示欄寬（全形字算 2、半形算 1）。
- 範例：`int pad = 20 - strwidth(name);`
- 注意：排版對齊用此支，不要用 `strlen`。

### terminal_colour
- 簽名：`string terminal_colour(string s, mapping colours [, int wrap [, int indent]])`
- 參數：`s` 含 `%^TOKEN%^` 標記的文字；`colours` token 到 ANSI 色碼的 mapping；`wrap` 換行寬度（顯示欄，正數自動換行、負數換行並補滿空格）；`indent` 續行縮排欄數。
- 回傳：token 換成色碼後的字串；mapping 查不到的 token 原樣輸出其名稱。
- 範例：`string s = terminal_colour("%^RED%^警告%^RESET%^\n", ([ "RED": "\x1b[31m", "RESET": "\x1b[0m" ]));`
- 注意：參數型別嚴格檢查（`s` 須字串、`colours` 須 mapping），型別錯丟錯誤；`RESET` 未定義時 driver 自動補預設值（會寫入傳入的 mapping）；this_object 有定義 `terminal_colour_replace()` 時每段先經它轉換。

### test_bit
- 簽名：`int test_bit(string bits, int bit)`
- 參數：`bits` 位元字串；`bit` 位元索引。
- 回傳：該位元為 1 回 `1`，否則 `0`。
- 範例：`if (test_bit(flags, 3)) ...`
- 注意：`bit` 為負或超出字串範圍回 `0`，不丟錯誤。

### to_float
- 簽名：`float to_float(mixed x)`
- 參數：`x` 任意值。
- 回傳：float 值；字串解析開頭數字，失敗或其餘型別回 `0.0`。
- 範例：`float r = to_float("3.5"); // 3.5`
- 注意：Mapping 類亦列此支，行為相同。

### to_int
- 簽名：`int to_int(mixed x)`
- 參數：`x` 任意值。
- 回傳：int 值；float 截斷、字串解析開頭整數、buffer 回長度，失敗或其餘型別回 `0`。
- 範例：`int n = to_int("42"); // 42`
- 注意：Mapping 類亦列此支，行為相同。

### trim
- 簽名：`string trim(string s [, string chars])`
- 參數：`s` 字串；`chars` 要去掉的字元集合，省略為空白字元（空格、tab、換行、CR）。
- 回傳：兩端都去掉指定字元的新字串。
- 範例：`string cmd = trim(input);`
- 注意：`chars` 是字元集合不是前後綴字串。

### upper_case
- 簽名：`string upper_case(string s)`
- 參數：`s` 字串。
- 回傳：轉大寫的新字串。
- 範例：`string s = upper_case("sword"); // "SWORD"`
- 注意：逐位元組轉換，僅 ASCII 安全；含 UTF-8 多位元組內容勿用。

### utf8_to_char
- 簽名：`int *utf8_to_char(string s)`
- 參數：`s` 字串。
- 回傳：逐字 Unicode 碼點陣列。
- 範例：`int *cps = utf8_to_char("劍A"); // ({ 0x528D, 65 })`
- 注意：非字串回空陣列；反向見 `char_to_utf8`。

## 檔案（23）

> 路徑皆在 mudlib 根目錄內解析：`"/data/x.txt"` 與 `"data/x.txt"` 相同，
> 不是相對呼叫物件所在目錄；跳出 mudlib 的路徑被拒（回失敗值）。
> `read_file`／`read_bytes`／`write_file`／`write_bytes`（及檔案形狀 `read_buffer`）
> 會先問 master 物件的 `valid_read`／`valid_write`（若有定義），不通過回 `0`；
> 其餘檔案 efun 目前不經此檢查，權限控管需 lib 自行在呼叫端把關。

### compress_file
- 簽名：`int compress_file(string path [, string dest])`
- 參數：`path` 來源檔；`dest` 目的檔，省略為 `path + ".gz"`。
- 回傳：成功 `1`，失敗 `0`。
- 範例：`compress_file("/log/2026.log"); // 產生 /log/2026.log.gz 並刪原檔`
- 注意：gzip 格式；目的與來源不同時成功後刪除來源檔；目的目錄自動建立、目的檔直接覆寫。

### cp
- 簽名：`int cp(string from, string to)`
- 參數：`from` 來源檔；`to` 目的檔。
- 回傳：成功 `1`，失敗（來源不存在等）`0`。
- 範例：`cp("/data/template.txt", "/data/player/" + id + ".txt");`
- 注意：目的目錄自動建立、目的檔直接覆寫；不能複製目錄。

### crc32
- 簽名：`int crc32(string|buffer data)`
- 參數：`data` 字串或 buffer。
- 回傳：CRC-32 校驗值（無號 32 位元，以 int 回傳）。
- 範例：`int sum = crc32(read_bytes("/data/blob.bin"));`
- 注意：參數型別不合丟執行期錯誤；CRC 僅防意外損壞，不防竄改。

### file_exists
- 簽名：`int file_exists(string path)`
- 參數：`path` 路徑。
- 回傳：檔案或目錄存在回 `1`，否則 `0`。
- 範例：`if (!file_exists("/data/player/" + id + ".o")) write("新玩家\n");`
- 注意：目錄也回 `1`，需區分請配 `file_size`（目錄回 -2）。

### file_length
- 簽名：`int file_length(string path)`
- 參數：`path` 檔案路徑。
- 回傳：檔案行數；不存在回 `-1`，是目錄回 `-2`，空檔回 `0`。
- 範例：`int lines = file_length("/log/chat.log");`
- 注意：最後一行無換行也算一行；與 `read_file` 的行號配合使用。

### file_size
- 簽名：`int file_size(string path)`
- 參數：`path` 路徑。
- 回傳：檔案位元組數；不存在回 `-1`，是目錄回 `-2`。
- 範例：`if (file_size(path) < 0) write("檔案不存在\n");`
- 注意：回傳負值即錯誤碼，勿當大小直接運算。

### get_dir
- 簽名：`mixed *get_dir(string path [, int flag])`
- 參數：`path` 以 `/`（或 `/.`）結尾表示列該目錄，否則最後一段視為檔名樣式（支援 `*`、`?` 萬用字元）在其父目錄比對；`flag` 為 `-1` 時回詳細列。
- 回傳：名稱字串陣列（依名稱排序）；`flag == -1` 時每列為 `({ 名稱, 大小（目錄為 -2）, 修改時間 Unix 秒 })`；目錄不存在或無符合回空陣列。
- 範例：`string *saves = get_dir("/data/player/*.o");`；`mixed *rows = get_dir("/data/", -1);`
- 注意：只列一層、不遞迴；列目錄務必加結尾斜線，否則會被當檔名樣式。

### link
- 簽名：`int link(string from, string to)`
- 參數：相容形狀參數（硬連結）。
- 回傳：一律 `0`。
- 範例：`link("/data/a.txt", "/data/b.txt"); // 目前不做任何事，回 0`
- 注意：LithosNet 未實作硬連結，此支僅相容形狀；需要副本請用 `cp`。

### mkdir
- 簽名：`int mkdir(string path)`
- 參數：`path` 目錄路徑。
- 回傳：成功或目錄已存在回 `1`，失敗回 `0`。
- 範例：`mkdir("/data/player");`
- 注意：上層目錄一併建立（遞迴建立）。

### read_buffer
- 簽名：`buffer read_buffer(string path [, int start [, int length]])` 或 `string read_buffer(buffer b [, int start [, int length]])`
- 參數：檔案形狀：`path` 檔案、`start` 起始位元組（負數自檔尾算）、`length` 位元組數（省略或不合範圍讀到結尾）；buffer 形狀：`b` 來源 buffer、其餘同。
- 回傳：檔案形狀回 buffer；buffer 形狀回字串片段；檔案不存在／無權限／`start` 越界回 `0`。
- 範例：`buffer b = read_buffer("/data/blob.bin", 0, 16);`
- 注意：兩形狀回傳型別不同（buffer vs string），勿混用；檔案形狀經 `valid_read` 檢查。

### read_bytes
- 簽名：`string read_bytes(string path [, int start [, int length]])`
- 參數：`path` 檔案；`start` 起始位元組（負數自檔尾算）；`length` 位元組數，省略或不合範圍讀到結尾。
- 回傳：位元組內容字串；檔案不存在／無權限／`start` 越界回 `0`。
- 範例：`string head = read_bytes("/data/blob.bin", 0, 4);`
- 注意：`length` 大於 1000000 丟執行期錯誤；二進位內容以字串承載，顯示前自行處理；經 `valid_read` 檢查。

### read_file
- 簽名：`string read_file(string path [, int start_line [, int count]])`
- 參數：`path` 檔案；`start_line` 起始行（1 起算，負數自檔尾倒數，-1 為最後一行）；`count` 行數，省略或 `0` 讀到結尾。
- 回傳：檔案內容字串（CRLF 正規化為 LF）；檔案不存在／無權限／起始行超過檔尾／`count` 為負回 `0`。
- 範例：`string txt = read_file("/data/notice.txt"); if (txt) write(txt);`；`string last = read_file("/log/chat.log", -20, 20); // 最後 20 行`
- 注意：以行計不是位元組；整檔讀取大檔請先看 `file_size`；經 `valid_read` 檢查。

### rename
- 簽名：`int rename(string from, string to)`
- 參數：`from` 來源檔；`to` 目的路徑，若為已存在目錄則移入該目錄並保留檔名。
- 回傳：成功回 `0`，失敗回 `1`（與多數 efun 相反，FluffOS 慣例）。
- 範例：`if (rename("/data/a.txt", "/data/b.txt")) write("改名失敗\n");`
- 注意：目的目錄自動建立、目的檔直接覆寫；回傳值語意勿寫反。

### restore_from_string
- 簽名：`int restore_from_string(string s [, int keep_missing])`
- 參數：`s` 由 `save_object(0/1)` 產生的存檔字串；`keep_missing` 非 0 時，字串中沒有的變數保留現值，否則清為 `0`。
- 回傳：成功 `1`；無 this_object 或參數缺失回 `0`。
- 範例：`restore_from_string(saved_text);`
- 注意：只還原 this_object 的全域變數，`nosave` 變數不動；格式同 `save_object` 的 `.o` 檔內容。

### restore_object
- 簽名：`int restore_object(string path [, int keep_missing])`
- 參數：`path` 存檔路徑（自動去 `.c`／`.lpc` 副檔名再加 `.o`）；`keep_missing` 同 `restore_from_string`。
- 回傳：成功 `1`；檔案不存在回 `0`。
- 範例：`if (!restore_object("/data/player/" + id)) write("新角色\n");`
- 注意：只還原 this_object 的全域變數；檔案中多出的舊變數忽略，缺少的變數預設清為 `0`（新版程式加欄位時注意用 `keep_missing` 或自行補預設）。

### rm
- 簽名：`int rm(string path)`
- 參數：`path` 檔案路徑。
- 回傳：刪除成功 `1`，檔案不存在或失敗 `0`。
- 範例：`rm("/tmp/" + id + ".tmp");`
- 注意：只能刪檔案，不能刪目錄（用 `rmdir`）；刪除不可回復。

### rmdir
- 簽名：`int rmdir(string path)`
- 參數：`path` 目錄路徑。
- 回傳：刪除成功 `1`，失敗 `0`。
- 範例：`rmdir("/data/old");`
- 注意：只刪空目錄，非空回 `0`，需先逐一清掉內容。

### save_object
- 簽名：`int save_object(string path [, int include_zero])` 或 `string save_object(int include_zero)`
- 參數：路徑形狀：`path` 存檔路徑（自動去 `.c`／`.lpc` 再加 `.o`）、`include_zero` 非 0 時連值為 `0`／undefined 的變數一起存；整數形狀：不寫檔、直接回存檔內容字串，參數即 `include_zero`。
- 回傳：路徑形狀回寫入內容長度（扣除程式名表頭的近似值），失敗回 `0`；整數形狀回字串。
- 範例：`save_object("/data/player/" + id);`；`string s = save_object(1); // 之後 restore_from_string(s)`
- 注意：只存 this_object 的全域變數，`nosave` 不存；目的目錄自動建立；回傳長度勿當精確檔案大小。

### stat
- 簽名：`mixed *stat(string path [, int flag])`
- 參數：`path` 路徑；`flag` 透傳給目錄／樣式形狀（同 `get_dir`）。
- 回傳：一般檔案回 `({ 大小, 修改時間 Unix 秒, 0, 建立時間 Unix 秒 })`；目錄或含萬用字元的樣式行為同 `get_dir(path, flag)`。
- 範例：`mixed *st = stat("/data/player/abc.o"); write("大小 " + st[0] + "\n");`
- 注意：第三欄（載入時間）LithosNet 固定回 `0`；檔案不存在時走 `get_dir` 路徑回空陣列，不是 `0`。

### uncompress_file
- 簽名：`int uncompress_file(string path [, string dest])`
- 參數：`path` gzip 檔；`dest` 目的檔，省略時去掉 `.gz` 副檔名。
- 回傳：成功 `1`，失敗 `0`。
- 範例：`uncompress_file("/log/2026.log.gz"); // 還原 /log/2026.log 並刪 .gz`
- 注意：未給 `dest` 且 `path` 不以 `.gz` 結尾直接回 `0`；成功後刪除來源檔（目的與來源不同時）。

### write_buffer
- 簽名：`int write_buffer(string path, int start, string|buffer data)` 或 `int write_buffer(buffer b, int start, string|buffer data)`
- 參數：檔案形狀：`path` 檔案（自動建立）、`start` 寫入位元組偏移（負數自檔尾算）、`data` 資料；buffer 形狀：`b` 目標 buffer（就地修改）、`start` 偏移（負數自尾算）、`data` 資料。
- 回傳：成功 `1`，失敗 `0`。
- 範例：`write_buffer("/data/blob.bin", 0, string_encode(text, "utf-8"));`
- 注意：覆寫該偏移處內容、不截斷檔尾；buffer 形狀不延長 buffer，超出範圍回 `0` 且不寫入；檔案形狀目前不經 `valid_write` 檢查。

### write_bytes
- 簽名：`int write_bytes(string path, int start, string|buffer|int data)`
- 參數：`path` 檔案（自動建立）；`start` 寫入位元組偏移（不可為負、不可超過現有檔長）；`data` 字串／buffer，或 int（寫入單一位元組，取低 8 位元）。
- 回傳：成功 `1`，失敗回 `0`。
- 範例：`write_bytes("/data/blob.bin", file_size("/data/blob.bin"), chunk); // 附加`
- 注意：覆寫不截斷；`start` 超過檔長回 `0`（不能跳空寫）；經 `valid_write` 檢查。

### write_file
- 簽名：`int write_file(string path, string text [, int overwrite])`
- 參數：`path` 檔案；`text` 內容；`overwrite` 非 0 時覆寫整檔，省略或 `0` 時附加到檔尾。
- 回傳：成功 `1`；無權限或路徑不合回 `0`。
- 範例：`write_file("/log/chat.log", msg + "\n"); // 附加`；`write_file("/data/notice.txt", text, 1); // 覆寫`
- 注意：預設附加不是覆寫，寫設定檔記得帶第三參數 `1`；目的目錄自動建立；經 `valid_write` 檢查；I/O 例外丟執行期錯誤。

## 資料庫（8）

> LithosNet 資料庫套件底層為 SQLite（隨附 e_sqlite3，跨平台含 Android）。
> 連線以 int handle 識別；handle 無效時多數 db efun 丟執行期錯誤。
> SQL 錯誤以「回傳錯誤訊息字串」表示（`db_exec`／`async_db_exec`），與成功回傳型別不同，務必檢查。

### async_db_exec
- 簽名：`mixed async_db_exec(int handle, string sql [, function callback, mixed bound...])`
- 參數：`handle` 連線；`sql` 一句 SQL；`callback` 完成回呼（函式指標），完成時以 `callback(結果, bound...)` 呼叫，結果為列數 int 或錯誤訊息字串；省略 callback 時回 promise。
- 回傳：有 callback 回 `0`；無 callback 回 promise（成功 resolve 列數、SQL 錯誤 reject 錯誤字串）。
- 範例：`async_db_exec(db, "INSERT INTO log(msg) VALUES('hi')", (: write("寫入 " + $1 + " 列\n") :));`
- 注意：callback 必須是函式指標，傳字串名稱同步丟錯誤（不排入佇列）；同一連線的執行序列化，不會交錯；連線已關閉時結果為錯誤字串 `"database connection closed"`；結果列仍存於連線供 `db_fetch` 讀取（與後續查詢共用，勿並行混讀）。

### db_close
- 簽名：`void db_close(int handle)`
- 參數：`handle` 連線。
- 回傳：`0`。
- 範例：`db_close(db); db = 0;`
- 注意：handle 無效丟錯誤；尚有未完成的 `async_db_exec` 時延後真正關閉，待其完成才釋放；關閉後 handle 不可再用。

### db_commit
- 簽名：`void db_commit(int handle)`
- 參數：`handle` 連線。
- 回傳：`0`。
- 範例：`db_exec(db, "BEGIN"); db_exec(db, "UPDATE ..."); db_commit(db);`
- 注意：等同執行 SQL `COMMIT`；不在交易中時 SQLite 錯誤被默默忽略（不回報），交易邊界自己管好；handle 無效丟錯誤。

### db_connect
- 簽名：`int db_connect(string host, string database)`
- 參數：`host` 相容形狀（忽略，FluffOS 為主機名）；`database` SQLite 檔路徑（mudlib 內相對路徑，目錄自動建立），或 `":memory:"` 記憶體資料庫。
- 回傳：連線 handle（正整數）。
- 範例：`int db = db_connect("", "/data/game.db");`；`int tmp = db_connect("", ":memory:");`
- 注意：開啟失敗丟執行期錯誤；忙碌等待上限 5 秒（busy timeout）；同一檔案可開多條連線，寫入鎖定靠 SQLite 與 timeout 處理。

### db_exec
- 簽名：`mixed db_exec(int handle, string sql)`
- 參數：`handle` 連線；`sql` 一句 SQL（只執行第一句，其後忽略）。
- 回傳：成功回結果列數 int，結果列暫存於連線供 `db_fetch` 讀取；失敗回錯誤訊息字串。
- 範例：`mixed r = db_exec(db, "SELECT name, hp FROM player WHERE hp > 0"); if (stringp(r)) write("SQL 錯誤：" + r + "\n"); else write("共 " + r + " 列\n");`
- 注意：無參數綁定，字串拼 SQL 必須自行跳脫單引號（`replace_string(s, "'", "''")`），防 SQL injection；欄位型別轉換：INTEGER→int、REAL→float、NULL→0、其餘（TEXT／BLOB）→string；handle 無效丟錯誤。

### db_fetch
- 簽名：`mixed *db_fetch(int handle, int row)`
- 參數：`handle` 連線；`row` 列號：`0` 取欄位名稱列，`1` 起取資料列。
- 回傳：該列值陣列；`row` 超出範圍回 `0`。
- 範例：`int n = db_exec(db, "SELECT name, hp FROM player"); for (int i = 1; i <= n; i++) { mixed *r = db_fetch(db, i); write(r[0] + " HP " + r[1] + "\n"); }`
- 注意：讀的是該連線最近一次 `db_exec`／`async_db_exec` 的結果，執行新查詢即覆蓋；handle 無效丟錯誤。

### db_rollback
- 簽名：`void db_rollback(int handle)`
- 參數：`handle` 連線。
- 回傳：`0`。
- 範例：`db_exec(db, "BEGIN"); if (stringp(db_exec(db, sql))) db_rollback(db); else db_commit(db);`
- 注意：等同執行 SQL `ROLLBACK`；不在交易中時錯誤被默默忽略；handle 無效丟錯誤。

### db_status
- 簽名：`string db_status()`
- 參數：無（傳入參數忽略）。
- 回傳：狀態字串，形如 `"sqlite3 connections: 2"`。
- 範例：`write(db_status() + "\n");`
- 注意：僅供除錯顯示，格式不保證穩定，勿解析它做邏輯判斷。
