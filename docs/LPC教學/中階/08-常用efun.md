# 第八章 常用 efun

efun 是 driver 提供的內建函式，完整清單與簽名見 `../../efun索引.md`
與 `../../efun-高頻詳細.md`；本章只挑寫 mudlib 天天用到的。

## 8.1 輸出與訊息

```lpc
write("只給 this_player 看\n");
say("同房間其他人看得到（不含自己）\n");
tell_object(npc, "只給 npc 看\n");
tell_room(environment(me), "房間裡所有人看\n", ({ me }));  // 第三參數排除名單
shout("全世界廣播（慎用）\n");
```

現代 lib 多半再包一層 `message()`／頻道系統，依 lib 慣例走。

## 8.2 字串

```lpc
string s = sprintf("等級 %d，經驗 %d/%d", lv, exp, need);
string *parts = explode("north south", " ");
string joined = implode(parts, ",");
int n = strlen("客棧");            // 注意：位元組或字元依 driver 編碼設定
string up = capitalize("inn");     // "Inn"
string sub = "abcdef"[1..3];       // "bcd"
int ok = sscanf("buy potion 3", "buy %s %d", item, count);  // 解析輸入
```

`sscanf` 的 `%s` 吃到下一個空白為止、剩下的給下一個參數，
和 C 的習慣不同，寫指令解析時要記得。

## 8.3 物件與環境

```lpc
object me = this_player();
object ob = this_object();
object prev = previous_object();        // 誰呼叫了我（權限檢查常用）
object room = environment(me);
object *users = users();                // 所有線上玩家
object target = find_player("阿青");
string path = file_name(ob);            // "/clone/npc/innkeeper#12"（#後是 clone 編號）
int is_clone = clonep(ob);
```

## 8.4 時間與排程

```lpc
int now = time();                        // Unix 秒
string t = ctime(now);
call_out("do_respawn", 60);              // 60 秒後呼叫自己的 do_respawn()
call_out((: tell_object, me, "時間到\n" :), 10);
remove_call_out("do_respawn");
set_heart_beat(1);                       // 開啟心跳（heart_beat apply）
```

`call_out` 是 LPC 的計時器：非同步、到時才跑，不會卡住其他人。
不要用迴圈＋等待模擬延遲。

## 8.5 隨機與數學

```lpc
int roll = random(100);        // 0..99
int dmg = 5 + random(10);      // 5..14
float r = sqrt(2.0);
int big = max(({ 3, 9, 4 }));  // 依 driver 提供形狀
```

## 8.6 檔案（小心權限）

```lpc
string txt = read_file("/data/notice.txt");
write_file("/log/quest.log", "有人完成了任務\n");
string *files = get_dir("/d/town/");
```

檔案存取受 master 的 `valid_read`／`valid_write` 管制（第十三章），
玩家可控的路徑絕對不能直接拿去讀寫。

## 本章總結

efun 是工具箱：輸出、字串、物件、排程四組先熟，其他查索引。
記住 `this_player`／`this_object`／`previous_object` 三者的區別。

## 練習

1. 用 `sprintf` 印一張對齊的狀態表（名字、等級、血量）。
2. 用 `call_out` 做一個 5 秒後爆炸的爆竹（先印警告、到時印爆炸）。
3. 用 `sscanf` 解析 `"give potion to innkeeper"` 的三個部分。
