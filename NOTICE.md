# 第三方權利聲明（NOTICE）

本 repo 自寫的 driver 與 mudlib 程式碼採 MIT 授權（見 `LICENSE`）。
下列內容**不在** MIT 授權範圍內，權利屬原權利人：

## examples 資產（ao-lib / shenjian-lib）

`examples/ao-lib/` 與 `examples/shenjian-lib/` 內的遊戲資料（物品、怪物、
技能、NPC 對話等萃取 JSON）與美術資產（www/assets 內的 PNG 地圖、登入背景、
角色圖）萃取自已停服遊戲的客戶端，權利屬原開發工作室（琪薇遊戲工坊，
已解散）與相關權利人。

- 保留目的：遊戲保存與技術研究，讓停服作品的形狀不至於消失。
- 本專案不主張對這些資產的任何權利，也不授權他人使用。
- 權利人若認為有侵權疑慮，請透過 GitHub issue 聯繫，確認後即配合移除
  （DMCA 配合）。免責聲明不是法律護盾，下架風險由維護者承擔。

## rAthena / Hercules / auriga 資源

本專案提供 rAthena / Hercules / auriga 資源的匯入相容（讀取使用者自備的
db/npc 樹）。rAthena 與 Hercules 本身為 GPL-3.0；repo 內若含其原文欄位、
範例資料或數值，來源已在對應文件標註，該部分依其原授權。RO 本體 IP
（名稱、美術、GRF 等）屬 Gravity，本 repo 不附、使用者自備。

## FluffOS / MudOS / LPmud

本 driver 以 Neolith 為地基、對齊 FluffOS 的 LPC 語意與 efun 面，用 C#
重新實作，借機制與思想、未複製 FluffOS 源碼。FluffOS 現行條款與歷史
LPmud/MudOS 聲明的適用範圍，以其官方授權頁為準。

## 其他借鑒專案

Fusion、auriga、ModernUO、ragnarok-offline、Skynet、ManaServ、DGD 等，
docs 內的對照評估只學架構形狀，未複製其源碼；各專案權利屬其作者。

## 相依套件

隨 Release 包散布的第三方二進位（.NET runtime、SQLite 等）依其各自授權
（多為 MIT / Apache-2.0 / 公有領域），授權文字隨包附上。
