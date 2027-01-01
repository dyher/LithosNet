# 第十章 指令：add_action 與 init

## 10.1 機制

玩家打的每個指令，driver 會在「玩家自己、身上物品、所在房間、
房間裡的物件」身上找有沒有綁這個動詞的函式。綁定用 `add_action`，
通常寫在 `init()` 裡——有活物進入同環境時 driver 呼叫 `init()`。

```lpc
// 房間裡的告示牌物件
void init()
{
    add_action("do_read", "read");
    add_action("do_read", "讀");
}

int do_read(string arg)
{
    if (arg != "告示" && arg != "notice")
        return notify_fail("你要讀什麼？\n");
    write("告示：城外野狼出沒，旅人小心。\n");
    return 1;    // 1 = 處理了；0 = 不是我的指令，讓別人接
}
```

要點：

- 指令函式收到動詞後面的字串（`read 告示` 的 `"告示"`），
  回傳 1 表示處理完、0 表示放行給下一個物件。
- `notify_fail("訊息")` 設定「沒人處理時顯示的失敗訊息」，回傳 0。
- `query_verb()` 查這次是哪個動詞觸發的（多動詞共用函式時用）。
- 物件不在場（不在同房間、不在身上）指令就不存在——
  這是 LPC 指令的空間性，設計玩法時善用它。

## 10.2 指令物件形狀（cmds/）

大型 lib 把玩家指令拆成獨立檔案（`/cmds/std/look.lpc` 之類），
由玩家物件的 `init` 統一綁定或由 master 的指令搜尋路徑分派。
形狀通常是：

```lpc
// cmds/std/hp.lpc 示意
int main(object me, string arg)
{
    write(sprintf("血量 %d/%d\n", me->query_hp(), me->query_max_hp()));
    return 1;
}
```

你的 lib 用哪種形狀看它的玩家物件與 master 設定；概念相同：
動詞 → 函式 → 回傳 1/0。

## 10.3 輸入解析與互動

```lpc
int do_buy(string arg)
{
    string item;
    int count;
    if (!arg || sscanf(arg, "%s %d", item, count) < 1)
        return notify_fail("用法：buy <物品> [數量]\n");
    // …
    return 1;
}

// 需要玩家再回答一句時：
void ask_confirm()
{
    write("確定要賣掉嗎？(y/n) ");
    input_to("confirm_sell");
}
void confirm_sell(string answer)
{
    if (answer == "y") write("賣掉了。\n");
    else write("取消。\n");
}
```

`input_to` 把玩家下一行輸入交給指定函式（登入流程、對話選單都靠它）；
密碼輸入用 `input_to(..., 1)` 關閉回顯（依 driver 參數形狀）。

## 10.4 權限

巫師／GM 指令要查身分，不要只靠「檔案放 adm/」：

```lpc
int main(object me, string arg)
{
    if (!wizardp(me)) return 0;   // 或 lib 的權限查詢
    // …
}
```

## 本章總結

`init` 綁、`add_action` 註冊、回傳 1/0 分派、`notify_fail` 給友善失敗訊息；
指令的存在感綁在物件位置上。

## 練習

1. 在房間加 `search` 指令：第一次找到鑰匙、之後只剩灰塵（用全域變數記狀態）。
2. 給 NPC 加 `ask <npc> about <話題>`，用 sscanf 解析，話題不同回答不同。
3. 用 `input_to` 做一個兩步驟的「許願」指令：先問願望、再確認。
