# 健康探針、watchdog 安全停機、開機自檢

借 xd（仙道 Xiand）runboot 監督者形狀，自行實作（只借形狀不搬碼）。

## 開機自檢

Boot 完成 preload 後逐項報告並記錄：master、simul_efun、efun 數、
preload 數、物件數、external ports、charset、compat、watchdog 設定。

```
[自檢] NeolithSharp-MMORPG master=ok /adm/obj/master simul=ok /adm/simul_efun efuns=555 preload=0 objects=101 ports=none charset=utf-8 compat=none watchdog=probe 5s stall 600s strikes 3
```

自檢只報告不擋開機（master 缺失仍在 Boot 前段擲錯）。
`boot self check : 0` 關閉輸出，結果仍記錄供 `mmorpg_health()` 讀取。
注意 ports 只列 config external_port；LPC 內 `mmorpg_listen` 開的
port（如 RO 三 port）不在此列。

## 健康探針與 watchdog

主迴圈每圈更新心跳時間戳，探針執行緒（僅 server 模式）定期檢查
迴圈年齡，探針只讀時間戳與旗標、不碰 LPC 狀態。

- 軟故障：年齡超過探針間隔 2 倍，記一次 stall 並 log（同段只記一次）。
- 硬故障：年齡超過 `watchdog stall seconds` 連續 `watchdog strikes`
  次探針，觸發安全停機屏障：要求主迴圈乾淨停機，退出路徑先呼叫
  master `shutdown(code)` apply 給 lib 存檔（未定義直接跳過），再關連線。
- 主迴圈在 `watchdog grace seconds` 內仍未回應（LPC 真卡死，存檔
  屏障無法執行）：log 後以 exit code 70 結束，交外部監督者
  （systemd/Docker/啟動器）重啟。exit 70 與正常停機碼區分，
  監督者可據此決定是否重啟/告警。

長 preload（dhzg、RO 整樹載入）在進 server 迴圈前完成，不計入卡死。

## config

```
health probe interval : 5      # 秒，0 停用探針與 watchdog
watchdog stall seconds : 600   # 硬故障門檻，0 只記軟故障
watchdog strikes : 3           # 連續擊數觸發屏障
watchdog grace seconds : 30    # 屏障寬限，逾時 exit 70
boot self check : 1
```

## LPC 讀取面

`mmorpg_health()` 回 mapping：state、uptime_sec、loop_age_ms、
probe_count、soft_stalls、strikes、barrier、self_check。
供 @指令/GM 面板/外部監控讀取；告警與重啟策略是 lib/監督者的事。

誠實保留：探針執行緒與屏障 exit 路徑未做卡死注入實測
（驗證為自檢輸出、server 冒煙無誤報、efun 形狀測試）；
多 Worker 協調器探針（xd 形狀）未做，node_d 分圖各自獨立。
