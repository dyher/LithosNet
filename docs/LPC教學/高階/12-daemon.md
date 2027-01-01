# 第十二章 daemon：單例系統物件

## 12.1 什麼是 daemon

daemon 是「全世界只有一份、管一個系統」的物件：
戰鬥結算（combat_d）、商店（shop_d）、任務（quest_d）、
頻道（channel_d）、排程（scheduler_d）……慣例放 `adm/daemons/`，
檔名以 `_d` 結尾，路徑常在 `include/globals.h` 定義成巨集：

```lpc
#define COMBAT_D  "/adm/daemons/combat_d"
#define QUEST_D   "/adm/daemons/quest_d"
```

使用時 `load_object(COMBAT_D)->resolve_attack(...)`，
或 lib 提供的 `COMBAT_D->...` 巨集形狀。daemon 用藍圖本身，
不 clone。

## 12.2 一個 daemon 的骨架

```lpc
// adm/daemons/quest_d.lpc 示意
mapping quests;          // 任務定義表（會存檔）
nosave mapping progress; // 玩家進度快取（不存，另有存法）

void create()
{
    seteuid(getuid());                       // 權限身分（第十六章）
    restore_object("/data/quest_d");         // 讀回系統狀態
}

int register_quest(string id, mapping def)
{
    if (previous_object() && !wizardp(previous_object()))
        return 0;                            // 只有巫師能註冊（示意檢查）
    quests[id] = def;
    save_object("/data/quest_d");
    return 1;
}

mapping query_quest(string id)
{
    return quests[id];
}
```

## 12.3 設計要點

- **單一真相**：系統狀態只放 daemon 一處，NPC／房間用查詢函式讀，
  不要每個房間各存一份商店庫存。
- **介面先行**：對外函式命名 `query_*`／`do_*`／`register_*`，
  內部資料形狀改了不影響呼叫端。
- **權限檢查**：daemon 的寫入函式要查 `previous_object()` 身分，
  因為任何物件都能呼叫它——「檔案放 adm/」不是權限。
- **重載安全**：daemon 被 update 時狀態要能從存檔或重建恢復；
  正在進行的 call_out 排程要考慮遺失或重複。
- **不要變成上帝物件**：一個 daemon 管一個系統；
  戰鬥、任務、經濟互相呼叫介面，不要全塞進同一個檔案。

## 12.4 排程形狀

需要定期做事的 daemon，用 call_out 自我排程或心跳二選一：

```lpc
void create()
{
    call_out("tick", 60);
}

void tick()
{
    do_periodic_work();
    call_out("tick", 60);    // 重新排下一次
}
```

注意 update 後舊 call_out 可能還在、新的又排一個，造成雙倍執行；
用 `find_call_out("tick")` 先查或在 create 時 `remove_call_out` 清理。

## 本章總結

daemon＝單例＋系統狀態＋公開介面；權限查 previous_object、
狀態能存能恢復、一個系統一個 daemon。

## 練習

1. 寫一個 `notice_d`：巫師可發布公告、玩家可查詢最新一則，公告存檔。
2. 給你的 daemon 加權限檢查，並寫一個普通物件試圖繞過它，確認被擋。
3. 故意 update 一個有 call_out 排程的 daemon，觀察是否雙倍執行並修好。
