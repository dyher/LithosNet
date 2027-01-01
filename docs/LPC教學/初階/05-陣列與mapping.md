# 第五章 陣列與 mapping

## 5.1 陣列

```lpc
string *exits = ({ "north", "south", "east" });
write(exits[0] + "\n");          // north（0 起算）
write(exits[<1] + "\n");         // east（<1 是最後一個）
write(sizeof(exits) + "\n");     // 3

exits += ({ "west" });           // 加元素（產生新陣列再賦回）
exits -= ({ "south" });          // 移除所有等於 "south" 的元素
string *part = exits[0..1];      // 切片（含頭尾）
if (member_array("east", exits) != -1)
    write("有東邊出口\n");
```

注意：陣列是參照型別，`b = a;` 後改 `b[0]` 會連 `a` 一起改；
要獨立副本用 `copy(a)`（深拷貝 `deep_copy`）。

常用集合 efun：

```lpc
int *nums = ({ 3, 1, 4, 1, 5 });
nums = sort_array(nums, 1);                    // 排序（1 遞增）
int *doubled = map(nums, (: $1 * 2 :));        // 逐一轉換
string line = implode(({ "a", "b" }), ",");    // "a,b"
string *words = explode("a,b,c", ",");         // ({ "a", "b", "c" })
```

## 5.2 mapping

mapping 是鍵值表，鍵可以是任何型別（常用字串）：

```lpc
mapping stats = ([ "hp" : 100, "mp" : 50, "name" : "阿青" ]);
write(stats["hp"] + "\n");       // 100
stats["hp"] -= 30;               // 改值
stats["level"] = 5;              // 新鍵直接加
map_delete(stats, "mp");         // 刪鍵

write(sizeof(stats) + "\n");             // 鍵值對數量
string *ks = keys(stats);                // 所有鍵
mixed *vs = values(stats);               // 所有值
```

查不存在的鍵得到 `undefined`（舊 driver 是 `0`）；
判斷「有沒有這個鍵」用 `undefinedp(stats["x"])`，不要用真假值猜
（值本身可能是 0）。

mapping 必須先初始化才能賦值元素：

```lpc
mapping m;          // 此時 m == 0
m = ([ ]);          // 先給空表
m["a"] = 1;         // 這樣才行
```

## 5.3 巢狀結構：遊戲的資料形狀

```lpc
mapping shop = ([
    "name"  : "雜貨鋪",
    "goods" : ([
        "藥水" : ([ "price" : 50,  "stock" : 20 ]),
        "繩索" : ([ "price" : 30,  "stock" : 5 ]),
    ]),
]);

int price = shop["goods"]["藥水"]["price"];   // 50
```

房間出口、NPC 屬性、技能表、任務狀態——mudlib 裡大半資料都是
陣列與 mapping 的巢狀。先想清楚資料形狀，程式自然好寫。

## 5.4 class（結構）一瞥

固定欄位的資料可用 class（FluffOS 系）：

```lpc
class Point { int x; int y; }
class Point p = new(class Point, x : 3, y : 4);
write(p->x + "," + p->y + "\n");
```

欄位固定、要型別檢查時用 class；欄位會增減（玩家屬性）用 mapping。

## 本章總結

陣列管順序、mapping 管命名；兩者都能巢狀，是 LPC 表達遊戲資料的主力。
記得參照語意與「先初始化再賦值」。

## 練習

1. 建一個技能等級 mapping，印出所有技能與等級（foreach 兩變數形狀）。
2. 用 `member_array` 檢查背包陣列裡有沒有「鑰匙」。
3. 把商店範例改成函式 `int query_price(string item)`，查不到回傳 -1。
