# LPC 教學（繁體中文課本形狀）

> 給第一次寫 LPC 的人：先進世界玩、改一個房間、立刻看到變化，再回頭補理論。
> 本教學以 LithosNet（Neolith 地基、對齊 FluffOS 語意）為運行環境舉例；
> 概念在多數 LPMud driver（FluffOS／MudOS／Neolith／LDMud）之間大同小異，
> efun 細節差異以各 driver 文件與本倉庫 `../efun索引.md`、`../efun-高頻詳細.md` 為準。

## 怎麼讀

- **初階**：不用懂引擎，先寫出能載入的房間與 NPC。
- **中階**：開始組織自己的 mudlib（繼承、存檔、指令、戰鬥形狀）。
- **高階**：寫系統的人看的（daemon、master／simul_efun、socket、MMORPG 擴充、效能與安全）。
- 每章結尾有練習；練習做不出來就回上一章，不要跳章硬啃。
- 範例都是自寫的最小形狀，貼進你自己的 mudlib 前先對照該 lib 的
  `std/`、`include/` 命名（不同 lib 的 `set_name()`、`setup()` 等慣例不同）。

## 目錄

### 初階

1. [環境與第一個物件](初階/01-環境與第一個物件.md)
2. [變數與型別](初階/02-變數與型別.md)
3. [控制流程](初階/03-控制流程.md)
4. [函式](初階/04-函式.md)
5. [陣列與 mapping](初階/05-陣列與mapping.md)
6. [物件、房間與 NPC](初階/06-物件房間NPC.md)

### 中階

7. [繼承與 feature 模組](中階/07-繼承與feature模組.md)
8. [常用 efun](中階/08-常用efun.md)
9. [存檔：save_object／restore_object](中階/09-存檔.md)
10. [指令：add_action 與 init](中階/10-指令add_action.md)
11. [戰鬥與技能形狀](中階/11-戰鬥與技能形狀.md)

### 高階

12. [daemon：單例系統物件](高階/12-daemon.md)
13. [master 與 simul_efun](高階/13-master與simul_efun.md)
14. [socket 與協定](高階/14-socket與協定.md)
15. [MMORPG 擴充 efun](高階/15-MMORPG擴充efun.md)
16. [效能與安全](高階/16-效能與安全.md)

## 來源與致謝（只借形狀，不搬文）

本教學的章節順序與教學形狀，參考了下列公開來源的**組織方式**；
內文與範例皆為自寫，沒有整段複製任何來源文字。感謝前輩們把 LPC 寫成課本：

- Descartes of Borg《LPC Basics》（1993，Nightmare mudlib 教學）——
  「先回顧、再新觀念、章末總結」的課本形狀，以及環境→型別→函式→繼承→
  流程→物件的推進順序。中譯本由 Spock of Final Frontier 翻譯，
  收錄於 PTT mud／mud_sanc 精華區（如
  https://www.ptt.cc/man/mud_sanc/DE81/DDB2/M.1173013041.A.C34.html ）；
  英文版亦見 https://www.cs.hmc.edu/~jhsu/wilderness/basics.html 與
  https://wl.mud.de/mud/doc/lpc/chapter3.html 。
- FluffOS 官方文件（https://www.fluffos.info/ ）——efun／apply／simul_efun／
  socket 的權威簽名與語意，如
  https://www.fluffos.info/concepts/general/lpc/ 、
  https://www.fluffos.info/concepts/general/simul_efun/ 、
  https://www.fluffos.info/efun/interactive/add_action/ 、
  https://www.fluffos.info/concepts/general/socket_efuns/ 、
  https://www.fluffos.info/efun/objects/save_object/ 。
  FluffOS 是 MudOS 的現行維護後繼者，LithosNet 的 LPC 語意對齊它。
- ES2（東方故事 II，Annihilator@Eastern.Stories，1994–1995）mudlib 的
  寫作慣例——房間／NPC 先學、`inherit`＋行為模組（feature）、
  `set_*()` 設定後 `setup()` 收尾的形狀；公開整理見
  https://mud.ren/doc/wizard/build/npc.htm 與
  https://mudlibs.fluffos.info/es2/play.html 。
  LithosNet 以 taedlar 的 Neolith 為地基，mudlib 佈局維持 ES2 式扁平形狀。
- Neolith／taedlar——LithosNet 的地基與 ES2 血統來源，致謝見倉庫根目錄 README。

> 授權提醒：借機制與形狀自實作；要引用他人的 mudlib 程式碼前，
> 先查該專案的 LICENSE，無 LICENSE 預設保留所有權利。
