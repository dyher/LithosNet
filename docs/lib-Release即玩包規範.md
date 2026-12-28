# 各 lib Release 即玩包規範

倉庫切割原則：**LithosNet 只介紹 driver 本身，Release 只放純 driver 跨平台二進制；各遊戲內容放各自 lib 倉庫，Release 放該 lib 的即玩包。**想自己寫 MMORPG 的人不被任何遊戲內容捆綁；想玩某遊戲的下載該 lib 即玩包解壓即玩。

## 即玩包形狀（每個 lib 倉庫 Release）

每個平台一個包，命名：`<lib名>-<版本>-<平台>.zip`（Android 為 `.apk`）。

包內結構：

```
<lib名>-<版本>-<平台>/
├─ neolith-sharp(.exe)     # driver 二進制（該平台，帶平台圖標）
├─ mudlib/                 # 該遊戲 lib 全文（ES2 扁平佈局）
│  ├─ config.*             # 啟動 config（port 角色以註解約定）
│  ├─ adm/ cmds/ clone/ d/ data/ feature/ include/ std/ www/
│  └─ ...
├─ assets/                 # 該遊戲素材（若有；權利聲明隨包）
├─ 啟動說明.md              # 繁中：啟動指令、port、示範帳號、改密碼提醒
├─ LICENSE / NOTICE.md     # MIT＋第三方/素材權利聲明
└─ SHA256SUMS              # 包內檔案校驗
```

平台清單：Windows x64/arm64、Linux x64/arm64、macOS、Android arm64/x64（APK 內嵌 lib，首次啟動解壓到可改目錄）。iOS 不出即玩包（client-only，瀏覽器連 www）。

## 啟動說明必含

1. 啟動指令一行（`./neolith-sharp -f mudlib/config.*`）與 GUI 指定 lib/config 方式。
2. 各 port 用途（login/char/map/www/ws 等，依該 lib config 註解）。
3. 示範帳號與「正式營運前改密碼/移除」提醒。
4. 素材權利聲明與下架聯繫方式（有素材包時）。
5. 已驗證/未驗證誠實保留（真 client、瀏覽器實機等）。

## 版本與相容

- 即玩包標明內含 driver 版本（tag/commit），lib 與 driver 版本對應寫在 Release 說明。
- driver 升級不破舊 lib 為原則；lib 倉庫 README 連回 LithosNet，LithosNet README 只留一行連結不展開遊戲介紹。
- 素材與程式分開：文字程式進 git，素材走 Release 資源包（權利屬原作者聲明隨包）。

## 現況

本規範先定義形狀，不一次打包全部 lib。各 lib 依完成度逐個出即玩包；未出包前，lib 倉庫 README 寫明用 LithosNet driver 指定該 lib 啟動的方式。
