# 第十五章 MMORPG 擴充 efun

傳統 MUD 是房間制的；圖形 MMORPG 是座標制的：
地圖是格子、實體有座標、視野是範圍查詢、移動是路徑規劃。
這些吃效能的通用邏輯若用純 LPC 寫，實體一多就拖垮；
LithosNet 的做法是**原生下沉 driver、LPC 以 efun 調用並做設定**，
遊戲專屬差異（公式、技能、任務）仍在 LPC。

完整清單見 `../../efun索引.md` 的「MMORPG 引擎」分類（38 個），
本章講形狀與分工，不逐一列簽名。

## 15.1 地圖與空間

```lpc
// 形狀示意：簽名以 efun 詳細頁為準
mmorpg_map_create("prontera", 200, 200);
mmorpg_map_set_blocked("prontera", 10, 10, 1);     // 障礙格
int blocked = mmorpg_map_blocked("prontera", 10, 10);
mixed *path = mmorpg_path("prontera", 0, 0, 50, 50);  // A* 尋路
int los = mmorpg_line_of_sight("prontera", 0, 0, 10, 10);
```

## 15.2 實體與 AOI（視野範圍）

```lpc
mmorpg_entity_add("prontera", mob_id, x, y);
mmorpg_entity_move("prontera", mob_id, new_x, new_y);
mixed *near = mmorpg_entities_in_range("prontera", x, y, 15);
mixed *visible = mmorpg_aoi("prontera", player_id, 15);
mixed *diff = mmorpg_aoi_diff("prontera", player_id, 15);  // 進出視野差分
```

AOI 差分是圖形 client 同步的關鍵：只送「新進視野」與「離開視野」，
不要每 tick 全量廣播。空間索引（uniform grid）在 driver 內，
LPC 只問結果。

## 15.3 批次 tick 與行為

```lpc
mmorpg_tick_register("mob_ai", 1000);       // 註冊週期（形狀示意）
mixed *events = mmorpg_tick_poll("mob_ai");
mixed *results = mmorpg_combat_batch(requests);  // 批次戰鬥結算
```

大量怪物 AI、戰鬥結算用批次形狀一次進 driver，
避免 LPC 逐隻呼叫的往返成本；行為參數（巡邏範圍、仇恨規則）
以設定傳入，規則本身不寫死進 driver。

## 15.4 封包管線

```lpc
buffer pkt = mmorpg_pack(schema, values);       // 依 schema 組包
mixed vals = mmorpg_unpack(schema, pkt);        // 拆包
buffer framed = mmorpg_frame(pkt);              // 加 framing
buffer enc = mmorpg_xor(framed, key);           // 通用加解密管線一環
```

schema（opcode、欄位順序與型別）是遊戲專屬、放 LPC；
組拆與 crypto 是通用引擎、放 driver。換一款遊戲換 schema，
不換引擎——這是復刻多款老遊戲能共用 driver 的原因。

## 15.5 分工檢查表

寫新功能前先問：

1. 這是通用機制還是遊戲專屬？通用且吃效能 → driver efun；
   遊戲專屬 → LPC。
2. LPC 這邊是不是只剩設定與回呼？若 LPC 在逐格逐隻跑迴圈，
   多半該下沉。
3. efun 介面是否不綁單一遊戲名詞？綁了就抽參數。

## 本章總結

座標世界靠空間索引、AOI 差分、批次 tick、封包管線四組原生引擎；
LPC 管規則與內容，driver 管效能與通用機制。

## 練習

1. 建一張小地圖、放障礙、用 `mmorpg_path` 找路並印出路徑。
2. 放 100 個實體，比較「逐隻查距離」與 AOI 查詢的結果一致性。
3. 為一款假想遊戲寫封包 schema 表（登入、移動、攻擊三包），說明哪些放 LPC、哪些下沉。
