# 神劍 — NeolithSharp + LPC 重寫骨架

ao-lib 平移（協定框架同 AO，見 ../神劍封包表.md）。
Login :11042、Game :2011【推斷】、Game 金鑰 GODSWORD、
角色列表 2×32B、SQLite 帳號 hero/secret。

## 啟動

```sh
cd examples/shenjian-lib
dotnet <NeolithSharp>/neolith-sharp.dll -f config.shenjian
# [sj] login :11042 game :2011 (SQLite /data/shenjian.db)
# [sj] www http://127.0.0.1:18082/ (wsproxy :5997)
python3 tools/sj_client_e2e.py   # 模擬 client 全流程（TCP）
python3 tools/sj_ws_e2e.py       # www/WS 全流程（HTTP+wsproxy）
```

env：SJ_LOGIN_PORT / SJ_GAME_PORT / SJ_PUBLIC_IP /
SJ_WWW_PORT（預設 18082，0 停用）/ SJ_WS_PORT（預設 5997，
0 停用）/ SJ_AUTOREGISTER=1（測試自動註冊，預設關）。

## www client（瀏覽器免端）

1. 啟動 server（同上，www/wsproxy 預設開啟）。
2. 瀏覽器開 <http://127.0.0.1:18082/>，預填 hero/secret，
   登入→選伺服器→角色列表（可創角 cmd31/刪角 cmd34）→
   選角 cmd32 進圖（map1 楊柳野店，出生 100,100）。
3. 操作：點格子或方向鍵/WASD 移動、點怪物攻擊、點 NPC
   對話、聊天框 Enter 送出；NPC/怪物名稱色點與 HP 條、
   玩家圖 assets/body_male1.png、地圖 assets/map1.png+json、
   登入背景 assets/loginbg.png。背包/裝備/技能為骨架面板
   （server 分頁摘要目前 count=0 空表，誠實顯示）。
4. 區網開啟：server 設 `SJ_PUBLIC_IP=<區網IP>`，並以該 IP
   開頁（wsproxy 白名單 127.0.0.1/localhost/SJ_PUBLIC_IP
   × login/game 實際 port）。port 覆寫時頁面可用
   `?ws=<ws_port>&loginPort=<login_port>` 指定。

## 真 client 實測（未驗證，使用者之後測）

1. 先備份 client 原件，工作副本改 `IPData.ini`：
   LoginServer `ServerIP` 改 server IP、`ServerPort` 11042；
   Patch 段忽略（無 Patch server，若 client 先連 Patch
   11041 更新會卡，需另行處理或跳過更新啟動）。
2. 啟動 server 後開 client，hero/secret 登入→選伺服器
   （列表下發 Game port 2011）→角色列表→選角進圖。
3. 卡住回報 client 畫面 + server log（[sj-login]/[sj-game]），
   逐包校準：Game port、角色 32B 欄位、210 欄位偏移、
   創角 cmd31 欄位、Big5 名稱顯示。

## 誠實保留

真 client 未實測；www client 瀏覽器未實測（WS e2e 以手刻
RFC6455 驗證協定全流程，JS 語法檢查通過）；NPC/怪物種子
座標推斷、HP/MP 與怪物 HP server 未下發（www 顯示骨架
預設/只畫框）；地圖格值語意與 body sheet 格切分未解析；
戰鬥/背包/商店/天命/技能內容未接。

## 內容接線批（2026-12-26）
天命六資質×四級（算命師揭露、/reroll 天命石改命100兩【推斷】）、
25技能格（技能146萃取、slots=header byte3【推斷】、被動上限依職業）、
三陣營俠客/強盜/中立+官階小兵→將軍、戰鬥經驗掉落拾取(op280)、
背包/技能摘要246/266真資料(12B筆【推斷】)、NPC商店買賣(價格種子推斷)。
聊天指令 /help；www 天命/陣營面板+按鈕。公式皆【推斷】，真client未實測。
