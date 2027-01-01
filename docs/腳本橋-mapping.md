# 腳本橋：mapping（第一步）

NPC 腳本語言（rAthena 風格、類 Perl 形狀）現在支援 **mapping**——
鍵值表，形狀直接採用 LPC 的寫法。這是腳本橋的第一步：先用熟悉的
腳本形狀進門，mapping 的寫法跟 LPC 一模一樣，之後想把同一支 NPC
改寫成 LPC 時，這部分不用重學。

實作是自行實現的形狀移植：driver 原生 script VM
（`src/NeolithSharp/Efuns/ScriptEfuns.cs`）新增字面量與索引語意，
底層值就是 LPC 的真 mapping。沒有搬用任何上游 script 引擎的程式碼。

## 用法

```c
// 字面量：鍵: 值，逗號分隔（尾逗號可省略）
.@price = ([ "red_potion": 50, "blue_potion": 200, 501: 3 ]);
.@empty = ([]);

// 讀取：缺鍵回 0
.@p = .@price["red_potion"];        // 50
.@q = .@price["nope"];              // 0

// 寫入 / 覆寫 / 複合賦值 / ++ --
.@price["red_potion"] = 45;
.@price["red_potion"] += 5;
.@price["sold"]++;

// 未設定變數以字串鍵寫入，自動變成 mapping；巢狀自動生
.@npc["shop"]["open"] = 1;
.@npc["shop"]["visits"]++;

// 巢狀字面量；mapping 裡放陣列、陣列裡放 mapping 都可以
.@m = ([ "bag": { 501, 502 },
         "pos": ([ "x": 3, "y": 4 ]) ]);
.@m["bag"][0] = 999;

// 大小、鍵列表、刪鍵
.@n = getmapsize(.@price);          // getarraysize 也通用
.@keys = mapkeys(.@price);          // 回陣列，可 for 迭代
mapdelete(.@price, "blue_potion");  // 有刪到回 1，沒這鍵回 0

// 聯集：右邊勝出，兩邊運算元都不被改
.@merged = .@price + ([ "red_potion": 40 ]);
```

## 語意要點

- **鍵可以是字串、整數或運算式**：`.@m[.@k$]`、`.@m[501]` 都行。
  字串鍵與整數鍵是不同的鍵（`501` 與 `"501"` 不互通）。
- **值不做型別強制**：同一個 mapping 裡可以混放整數、字串、陣列、
  mapping，不受變數名 `$` 後綴影響。
- **缺鍵讀取回 0**，跟舊陣列越界讀取同一個寬容形狀。
- **空 mapping 是假、非空是真**（LPC 形狀）；`==` 依 LPC 規則
  （同一個 mapping 或兩邊都空才相等，不是逐鍵比對）。
- **自動生成**：未設定（或純量）變數以字串鍵寫入會變成 mapping；
  巢狀寫入 `.@m["a"]["b"] = 1` 中間層自動生 mapping（中間層若已是
  陣列則保留陣列）。數字鍵寫未設定變數維持舊行為，生成陣列。
- **與陣列互通**：陣列元素可以是 mapping、mapping 的值可以是陣列，
  索引鏈混寫（`.@rows[1]["id"]`、`.@m["bag"][0]`）都通；
  `陣列 + 陣列` 是串接，`getarraysize` 對 mapping 回鍵數。
- **與 LPC 互通**：mapping 存進變數 store（`.`／`$`／角色變數等）
  之後，LPC 那邊讀到的就是真 mapping，反之亦然；函式回傳、
  指令引數傳 mapping 也通。持久化走既有 store 的存檔形狀。

## 跟 LPC 對照（過渡用）

| 腳本寫法 | LPC 寫法 |
|---|---|
| `([ "hp": 100 ])` | `([ "hp": 100 ])`（相同） |
| `.@m["hp"]` | `m["hp"]` |
| `getmapsize(.@m)` | `sizeof(m)` |
| `mapkeys(.@m)` | `keys(m)` |
| `mapdelete(.@m, "hp")` | `map_delete(m, "hp")` |
| `.@a + .@b`（聯集） | `a + b`（相同） |

## 誠實保留（本批未做）

- **繼承、try/catch、call_out 不做**——2026-12-29 定調：繼承因
  一檔多 NPC 與函數化腳本難落地，try/catch 與 call_out 用不到，
  只補 mapping。
- **完整 rAthena 腳本相容不是目標**：mapping 是我們自己的擴充，
  rAthena 原生腳本沒有這個形狀；把用了 mapping 的腳本拿回 rAthena
  跑不過來，這是單向的過渡橋。
- **npc 腳本執行接線不在本批範圍**：rodata 的 `npc/` 資料夾執行
  仍等後續批次；本批只動 script VM 語言層與測試。
- **指令的變數參照寫回（refs）只支援純變數與數字索引**：
  `fillxy .@map$, .@x, .@y;` 這種可以，但把 mapping 條目
  `.@m["x"]` 當引數傳給指令是傳值，指令寫不回條目裡。
- **`getd`/`setd` 只認數字索引形**（`getd("x[1]")`），字串鍵的
  動態存取請直接用變數索引。
- 鍵運算式在賦值時會重複求值一次（跟舊陣列索引賦值相同），
  鍵裡放有副作用的呼叫請先存進暫時變數。
