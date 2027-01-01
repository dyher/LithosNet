# 第七章 繼承與 feature 模組

## 7.1 inherit 是什麼

```lpc
inherit "/std/room";
```

意思是：把那個檔案的函式與變數「併進」我的物件。
繼承後我可以直接呼叫它的函式、覆寫（override）它的函式；
覆寫時想呼叫父版用 `::函式名()`：

```lpc
inherit "/std/char";

void create()
{
    ::create();          // 先跑標準物件的初始化
    set_name("守衛", ({ "guard", "守衛" }));
    setup();
}

void die()
{
    say("守衛倒下前喊道：城門……守住……\n");
    ::die();             // 再跑標準死亡流程（掉屍體、經驗結算）
}
```

注意：繼承的是**程式**不是實例。十隻守衛 clone 共用同一份繼承程式，
但全域變數各有一份。

## 7.2 多重繼承與命名衝突

LPC 可以繼承多個檔案。ES2 形狀的 lib 把行為拆成小模組（feature／F_ 開頭），
NPC 按需拼裝：

```lpc
#include <npc.h>          // 含基本 NPC 繼承（lib 慣例）
inherit F_VILLAGER;       // 會閒聊、被問話的行為
inherit F_VENDOR;         // 會做生意的行為（示意名，依 lib 而定）
```

同名函式衝突時可用標籤區分：`inherit F_VENDOR : vendor;` 之後
以 `vendor::query_goods()` 指定呼叫哪一份（語法依 driver）。

## 7.3 設計原則：資料在葉子、行為在模組

- 標準物件（`std/char`）管所有角色共通的：屬性、戰鬥迴圈、移動。
- feature 模組管一種行為：交易、對話、巡邏、施法。
- 具體 NPC 檔只填資料＋少數客製函式。

這樣改戰鬥公式只改一處，新增一種 NPC 行為不用動既有 NPC。
反過來說，把遊戲專屬邏輯寫死進 driver 或標準物件，會讓之後換遊戲時處處卡住——
通用機制下沉、遊戲差異用設定與回呼表達，是 LithosNet 的基本分工。

## 7.4 replace_program：省記憶體的房間寫法

只填資料、不加新函式的房間，create 完可以把程式換成父程式，
省下每個房間一份程式的記憶體：

```lpc
void create()
{
    set("short", "小巷");
    set("exits", ([ "west" : "/d/town/street" ]));
    setup();
    replace_program("/std/room");
}
```

代價：之後不能再呼叫這個檔案自己定義的函式（程式已被換掉）。
有客製函式的房間不要用。

## 本章總結

繼承＝併程式；`::` 呼叫父版；行為拆 feature、資料放葉子檔，
是大型 mudlib 不崩壞的組織方式。

## 練習

1. 寫一個繼承標準 NPC 的守衛，覆寫 `die()` 加一句遺言，記得呼叫 `::die()`。
2. 把兩個 NPC 共用的「被問路就回答」抽成一個 feature 檔，兩邊都 inherit 它。
3. 找一個只填資料的房間加上 `replace_program`，確認進出與描述仍正常。
