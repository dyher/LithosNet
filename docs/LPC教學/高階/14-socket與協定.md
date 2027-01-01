# 第十四章 socket 與協定

## 14.1 兩種網路形狀，先分清

1. **玩家連線**：driver 的 listener（telnet／WebSocket／二進位封包 port）
   接進來，交給 master 的 `connect()` 分派登入物件。這是開服的正門。
2. **LPC socket efun**：mudlib 自己開網路連線（跨 MUD 通訊、
   連外部服務、自訂橋接）。本章講這個。

## 14.2 socket efun 形狀

非同步：建立與讀寫都立刻回傳，事件發生時 driver 回呼你的函式。

```lpc
#include <socket.h>
#include <socket_err.h>

nosave int fd;

void connect_remote()
{
    fd = socket_create(STREAM, "read_callback", "close_callback");
    if (fd < 0) return;
    socket_connect(fd, "127.0.0.1 9999", "read_callback", "write_callback");
}

void write_callback(int fd)
{
    socket_write(fd, "hello\n");
}

void read_callback(int fd, mixed data)
{
    // STREAM 模式 data 是字串；MUD 模式是還原好的 LPC 值
    write("收到：" + data + "\n");
}

void close_callback(int fd)
{
    write("連線關閉\n");
}
```

模式（FluffOS 形狀）：`STREAM` 原始字串、`MUD` 自動序列化 LPC 值
（同 save/restore 格式，適合 LP MUD 之間互通）、另有 datagram 等。
server 端形狀是 `socket_bind` → `socket_listen` → `socket_accept`。
每個 socket efun 回傳狀態碼，`EESUCCESS` 為成功、負值為錯誤，要檢查。

## 14.3 協定設計原則（MMORPG 方向）

- **framing 先行**：串流沒有訊息邊界，先定長度前綴或分隔符，
  半包／黏包是常態不是例外。
- **schema 在 LPC、引擎在 driver**：封包表（opcode、欄位型別）是遊戲專屬，
  用 LPC mapping 定義；組拆、加解密、壓縮這類吃效能的通用管線
  下沉 driver efun（第十五章 `mmorpg_pack`／`mmorpg_frame` 等形狀）。
- **不信任輸入**：長度上限、型別檢查、頻率限制在解包第一層就做，
  玩家送來的任何數字都可能是攻擊（第十六章）。
- **版本欄位**：協定第一包就帶版本，之後改版才有路退。

## 14.4 安全邊界

socket 能連外、能開 port，等於 mudlib 有了對外網路能力：
master 應管制哪些物件能用 socket（`valid_socket` 形狀依 driver），
不要讓玩家可控的程式（巫師個人目錄）任意開連線。

## 本章總結

socket 是非同步回呼形狀；協定先定 framing 與版本、
schema 放 LPC、管線下沉 driver、輸入永遠不信任。

## 練習

1. 寫一個 echo client：連本機一個 TCP 服務、送一句話、印回應。
2. 設計一個最小封包格式（長度前綴＋opcode＋payload），寫組包／拆包函式並測半包情況。
3. 列出你的協定裡哪些欄位來自玩家輸入，各自的上限檢查是什麼。
