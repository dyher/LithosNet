# 第十三章 master 與 simul_efun

這兩個是 mudlib 的「作業系統層」：driver 開機先載 master，
所有物件編譯時都看得到 simul_efun。改它們等於改全世界的規則，慎重。

## 13.1 master 物件

config 的 `master file` 指向它。driver 在關鍵時刻呼叫 master 的 apply：

| apply（形狀示意） | 用途 |
|---|---|
| `connect(port)` | 新連線進來，回傳登入物件；可依 port 分派表現模式 |
| `valid_read(path, user, func)` | 檔案讀取權限 |
| `valid_write(path, user, func)` | 檔案寫入權限 |
| `valid_override(file, func)` | 誰能用 `efun::` 繞過 simul_efun |
| `valid_shadow(ob)` | 誰能 shadow 別人 |
| `compile_object(path)` | 虛擬物件：路徑不存在時即時生成 |
| `error_handler(mapping err)` | 統一錯誤處理與 log |
| `preload()`／`epilog()` | 開機預載 daemon 等 |

簽名依 driver 而異，以 FluffOS 文件與你的 lib 現有 master 為準，
改之前先讀懂現有實作，不要憑記憶重寫。

## 13.2 simul_efun

config 的 `simulated efun file` 指向它。裡面定義的公開函式，
全世界每個物件都能像 efun 一樣直接呼叫：

```lpc
// adm/simul_efun.lpc 示意
string capitalize_words(string s)
{
    return implode(map(explode(s, " "), (: capitalize($1) :)), " ");
}

// 包一層 efun 加檢查：同名 simul_efun 會蓋掉 efun
object move_object(mixed ob, mixed dest)
{
    // …自己的檢查或 log
    return efun::move_object(ob, dest);   // efun:: 指 driver 原版
}
```

用途：補 driver 沒有的通用函式、統一包裝 efun 行為、
提供舊 lib 相容層。原則：

- 只放**通用**函式；遊戲專屬邏輯放 daemon，不要塞 simul_efun。
- 蓋 efun 是強力工具：全世界行為一起變，改前想清楚、改後跑測試。
- private／protected 函式不會被匯出成 simul_efun。

## 13.3 名稱解析優先序（複習第四章）

呼叫 `foo()` 時：自己（含繼承）→ simul_efun → efun。
所以 simul_efun 能蓋 efun、物件自己的函式能蓋 simul_efun。
變數與函式同名時，`foo` 與 `foo()` 可能指不同東西——
不要拿 efun／simul_efun 的名字當變數名，自找麻煩。

## 13.4 global include

config 的 `global include file`（如 `<globals.h>`）自動 include 進每個檔案，
放全域巨集：daemon 路徑、標準物件路徑、遊戲名版本。
巨集改名等於全世界改名，新增可以、改義慎重。

## 本章總結

master 管權限與連線分派，simul_efun 管全域函式面；
兩者都是全域影響，改動要小步、要測試、要留 log。

## 練習

1. 在 simul_efun 加一個 `string trim_name(string s)` 通用函式，在房間裡呼叫驗證。
2. 讀你 lib 的 master，列出它實作了哪些 apply，各一句話說明。
3. 試著在一般物件寫一個同名函式蓋掉 simul_efun，確認優先序如本章所述。
