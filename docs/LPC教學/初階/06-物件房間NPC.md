# 第六章 物件、房間與 NPC

## 6.1 一切皆物件，物件有環境

每個物件可以「在」另一個物件裡面（環境 environment）：
玩家在房間裡、劍在玩家身上、藥水在箱子裡。

```lpc
object me = this_player();            // 目前下指令的玩家
object room = environment(me);        // 我所在的房間
object *inv = all_inventory(room);    // 房間裡所有東西
object sword = present("劍", me);     // 在我身上找 id 為「劍」的物件
move_object(sword, room);             // 把劍移到房間（丟下）
```

`this_object()` 是「我自己」，`this_player()` 是「觸發這次執行的人」，
兩者常不同（NPC 的程式被玩家指令觸發時，this_object 是 NPC）。

## 6.2 寫一個房間

ES2 形狀的房間：繼承標準房間物件、在 `create()` 裡設定、最後 `setup()`。

```lpc
// d/town/inn.lpc
inherit "/std/room";   // 路徑依你的 lib；有些 lib 用 #define ROOM

void create()
{
    set("short", "飲風客棧");
    set("long", "一間木造客棧，櫃檯後掛著酒旗，空氣裡有飯菜香。\n");
    set("exits", ([
        "north" : "/d/town/street",
        "up"    : "/d/town/inn2",
    ]));
    set("objects", ([
        "/clone/npc/innkeeper" : 1,   // reset 時補一隻掌櫃
    ]));
    setup();
}
```

`set()`／`query()` 是多數 lib 的屬性存取慣例（底層通常是一個 mapping）。
你 lib 的欄位名以 `std/room` 的文件為準——形狀相同，名字可能不同。

## 6.3 寫一個 NPC

```lpc
// clone/npc/innkeeper.lpc
inherit "/std/char";   // 或 lib 的 NPC 標準物件／#include <npc.h>

void create()
{
    set_name("掌櫃", ({ "innkeeper", "掌櫃" }));
    set("long", "笑瞇瞇的掌櫃，手指在算盤上沒停過。\n");
    set("age", 45);
    set("chat_chance", 5);                 // 隨機閒聊機率（lib 慣例）
    set("chat_msg", ({
        "掌櫃說：客官，住店還是打尖？\n",
        "掌櫃撥了撥算盤。\n",
    }));
    setup();
}
```

要點：

- `set_name(顯示名, ({ id 列表 }))`：玩家用 id 指稱物件（`look innkeeper`）。
- NPC 是 clone 物件：房間 reset 時 `clone_object` 一份放進房間。
- 行為（閒聊、戰鬥、交易）多半由繼承的標準物件或 feature 模組提供，
  你只填資料——這是第七章的主題。

## 6.4 物品

```lpc
// clone/item/potion.lpc
inherit "/std/item";

void create()
{
    set_name("藥水", ({ "potion", "藥水" }));
    set("long", "一瓶紅色的藥水。\n");
    set("value", 50);
    set("weight", 1);
    setup();
}
```

## 6.5 物件生死

```lpc
object ob = clone_object("/clone/item/potion");  // 複製一份
move_object(ob, this_player());                  // 給玩家
destruct(ob);                                    // 銷毀（參照變 0）
object bp = load_object("/d/town/inn");          // 載入藍圖（房間常用）
```

## 本章總結

房間／NPC／物品都是「繼承標準物件＋在 create() 填資料＋setup()」的形狀；
環境與 inventory 構成世界的容器關係。

## 練習

1. 寫兩個相連的房間，出口互指，進去走一圈。
2. 寫一個 NPC 放進其中一間房，`look` 他看描述是否正確。
3. 寫一瓶藥水，用 clone＋move_object 給自己，再 `destruct` 掉它。
