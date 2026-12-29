# 三 port manager 架構（純 LPC）

使用者設計（2026-12-26 澄清）：三 port manager 全寫在 LPC，
利用 FluffOS 本來可開多 port 的設計，不改 driver。config
定義三 port，master/boot 依 port 分發 manager 驗證 token
轉移，純 LPC 實現。像 rAthena 三服務端口，但只在 driver
內跑，省跨程式傳輸損耗。

## 機制（mudlib/adm/daemons/manager_d.lpc）

- config：`service port <role> : <port> [manager-path]`
  例 `service port login : 16900 /adm/daemons/login_d`。
  未知 key driver 本就忽略，manager_d 以 read_file 自行解析。
- `load_config(path)` 解析、`query_port(role, dflt)` 查 port、
  `dispatch(role)` 載入並回傳 manager 物件、
  `role_of_port(port)` 依連線 port 反查角色。
- token 權轉移（一次性、效期、scope）：
  `token_issue(scope, subject, ttl_sec)` 發 token，
  `token_redeem(token, scope)` 兌換 subject 後即失效，
  scope 不符不消耗，`token_revoke(token)` 撤銷。
  subject 語意由 lib 定。

## RO mudlib 示範

`mudlib/config.mmorpg` 定義 login 16900 / char 16121 /
map 15121 三角色與 manager（login_d/char_d/map_d）；
`adm/boot.lpc` 經 manager_d 讀取，優先序 want > env >
config > 預設，依角色啟動 listener 分發到各 manager。
char 選角（本地地圖）後發 manager_d 一次性 token
（scope=map、subject=account:char、300 秒）：demo/www
封包有 token 欄位帶過去兌換；ro 真封包無欄位，map 以
`token_redeem_subject` 內部兌換。無待兌換 token 時退回
auth 驗證（直接重連相容）。config 註解約定
port1=login/port2=char/port3=map，改 port 只改數字。

## 琪薇 lib 形狀

琪薇系兩 port 同理：

```
service port login : 11042 /adm/daemons/login_d
service port game : 2011 /adm/daemons/game_d
```

login manager 驗帳密後 `token_issue("game", account_id, 300)`，
client 帶 token 連 game port，game manager redeem 後進選角。
四作已照此形狀改造（2026-12-26）。

## 誠實保留

token 存 LPC 記憶體，process 重啟失效（短效移交本就如此）；
跨 process（node 分圖）token 仍走 node_d 既有 handoff；
真 client 封包欄位未改。driver 零改動。
