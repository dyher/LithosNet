#!/usr/bin/env python3
# AO www/WS e2e：手刻 RFC6455 client（無 websocket 套件），
# 經 wsproxy 走完整流程：HTTP GET /（www index）→ WS 登入
# (Login) → 伺服器列表 → WS Game 握手/再驗 → 創角/選角 →
# 載入(210/211/分頁) → cmd44 進圖 AOI → cmd50 移動/聊天
# （自己收到廣播）。資產缺失（404）時跳過該項並註明。
# 伺服器需 AO_AUTOREGISTER=1 啟動（e2e 用新帳號）。
# 用法：python3 tools/ao_ws_e2e.py [www_port] [ws_port] [login_port] [game_port]
import base64
import hashlib
import os
import socket
import struct
import sys
import time

WWW_PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 18081
WS_PORT = int(sys.argv[2]) if len(sys.argv) > 2 else 5998
LOGIN_PORT = int(sys.argv[3]) if len(sys.argv) > 3 else 11031
GAME_PORT = int(sys.argv[4]) if len(sys.argv) > 4 else 2000
HOST = "127.0.0.1"


# ---- AO 框架加密（同 ao_client_e2e.py encode/decode）----
def encode(key: bytes, cmd: int, body: bytes = b"", seed: int = 0x5A) -> bytes:
    plain = struct.pack("<I", cmd) + body
    enc = bytes(((~b) + key[i % len(key)] + seed) & 0xFF
                for i, b in enumerate(plain))
    return struct.pack("<HBB", (~len(plain)) & 0xFFFF, (~seed) & 0xFF, 0) + enc


def fixed(s: str, n: int) -> bytes:
    b = s.encode()
    return b[:n].ljust(n, b"\0")


INNER_LEN = {210: 196, 211: 136, 212: 60, 213: 32, 214: 52,
             215: None, 221: None, 222: None, 223: 12, 224: 8, 232: 16,
             236: 20, 244: 8, 245: 16, 246: None, 249: 8,
             251: 8, 254: None, 265: None, 266: None,
             280: 32, 281: None}


def parse_inner(body: bytes):
    recs, off = [], 0
    while off + 4 <= len(body):
        op = struct.unpack("<I", body[off:off + 4])[0]
        if op == 220:
            tlen = struct.unpack("<H", body[off + 26:off + 28])[0]
            total = 4 + 24 + tlen
        elif op in (215, 221, 222, 246, 254, 281):
            count = struct.unpack("<I", body[off + 4:off + 8])[0]
            total = 8 + count * {215: 2, 221: 8, 222: 12,
                                 246: 8, 254: 8, 281: 2}[op]
        elif op in (265, 266):
            count = struct.unpack("<H", body[off + 4:off + 6])[0]
            total = 8 + count * 12
        else:
            total = INNER_LEN[op]
        recs.append((op, body[off + 4:off + total]))
        off += total
    assert off == len(body), (off, len(body))
    return recs


def inner(op: int, body: bytes = b"") -> bytes:
    return struct.pack("<I", op) + body


# ---- 手刻 RFC6455 client ----
class WsConn:
    """ws://HOST:WS_PORT/<目標host:port>，binary frame 原樣承載 AO 串流。"""

    def __init__(self, target_host: str, target_port: int, key: bytes):
        self.key = key
        self.buf = b""       # socket 未解析 byte
        self.stream = b""    # WS binary payload 串接（AO 框架串流）
        self.frag = None     # 分片訊息組裝中
        self.sock = socket.create_connection((HOST, WS_PORT), timeout=5)
        ws_key = base64.b64encode(os.urandom(16)).decode()
        req = (f"GET /{target_host}:{target_port} HTTP/1.1\r\n"
               f"Host: {HOST}:{WS_PORT}\r\n"
               "Upgrade: websocket\r\nConnection: Upgrade\r\n"
               f"Sec-WebSocket-Key: {ws_key}\r\n"
               "Sec-WebSocket-Version: 13\r\n\r\n")
        self.sock.sendall(req.encode())
        resp = b""
        while b"\r\n\r\n" not in resp:
            chunk = self.sock.recv(4096)
            if not chunk:
                raise ConnectionError("WS handshake closed")
            resp += chunk
        head, self.buf = resp.split(b"\r\n\r\n", 1)
        status = head.split(b"\r\n")[0].decode(errors="replace")
        assert " 101 " in status, f"WS handshake: {status}"
        accept = base64.b64encode(hashlib.sha1(
            (ws_key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()
        ).digest()).decode()
        assert accept.encode() in head, "Sec-WebSocket-Accept 不符"
        print(f"  ok WS handshake /{target_host}:{target_port}: {status}")

    def _send_frame(self, opcode: int, payload: bytes):
        mask = os.urandom(4)
        n = len(payload)
        if n < 126:
            head = struct.pack("BB", 0x80 | opcode, 0x80 | n)
        elif n < 65536:
            head = struct.pack(">BBH", 0x80 | opcode, 0x80 | 126, n)
        else:
            head = struct.pack(">BBQ", 0x80 | opcode, 0x80 | 127, n)
        masked = bytes(b ^ mask[i % 4] for i, b in enumerate(payload))
        self.sock.sendall(head + mask + masked)

    def _fill(self, n: int):
        while len(self.buf) < n:
            chunk = self.sock.recv(65536)
            if not chunk:
                raise ConnectionError("WS closed by server")
            self.buf += chunk

    def _recv_frame(self):
        self._fill(2)
        b0, b1 = self.buf[0], self.buf[1]
        fin, opcode = bool(b0 & 0x80), b0 & 0x0F
        masked, n = bool(b1 & 0x80), b1 & 0x7F
        off = 2
        if n == 126:
            self._fill(off + 2)
            n = struct.unpack(">H", self.buf[off:off + 2])[0]
            off += 2
        elif n == 127:
            self._fill(off + 8)
            n = struct.unpack(">Q", self.buf[off:off + 8])[0]
            off += 8
        mask = b""
        if masked:
            self._fill(off + 4)
            mask = self.buf[off:off + 4]
            off += 4
        self._fill(off + n)
        payload = self.buf[off:off + n]
        self.buf = self.buf[off + n:]
        if masked:
            payload = bytes(b ^ mask[i % 4] for i, b in enumerate(payload))
        return fin, opcode, payload

    def _pump(self):
        """收一個完整 WS 訊息，binary payload 併入 AO 串流。"""
        while True:
            fin, opcode, payload = self._recv_frame()
            if opcode == 0x9:            # ping -> pong
                self._send_frame(0xA, payload)
                continue
            if opcode == 0x8:
                raise ConnectionError("WS close frame")
            if opcode in (0x1, 0x2):     # text/binary 起始
                if fin:
                    self.stream += payload
                    return
                self.frag = payload
            elif opcode == 0x0 and self.frag is not None:  # continuation
                self.frag += payload
                if fin:
                    self.stream += self.frag
                    self.frag = None
                    return

    def send(self, cmd: int, body: bytes = b""):
        self._send_frame(0x2, encode(self.key, cmd, body))

    def recv(self):
        while len(self.stream) < 4:
            self._pump()
        raw_len, raw_seed, _pad = struct.unpack("<HBB", self.stream[:4])
        plen = (~raw_len) & 0xFFFF
        seed = (~raw_seed) & 0xFF
        while len(self.stream) < 4 + plen:
            self._pump()
        enc = self.stream[4:4 + plen]
        self.stream = self.stream[4 + plen:]
        plain = bytes((~((b - self.key[i % len(self.key)] - seed) & 0xFF)) & 0xFF
                      for i, b in enumerate(enc))
        return struct.unpack("<I", plain[:4])[0], plain[4:]

    def expect(self, want_cmd: int, what: str):
        cmd, body = self.recv()
        assert cmd == want_cmd, \
            f"{what}: want cmd{want_cmd} got cmd{cmd} {body.hex()}"
        print(f"  ok {what}: cmd{cmd} body={len(body)}B")
        return body

    def collect_inner(self, want_ops, timeout=6.0):
        """收 cmd51 直到出現 want_ops 任一（AI tick 插播先收下）。"""
        deadline = time.time() + timeout
        got = []
        try:
            while True:
                remain = deadline - time.time()
                if remain <= 0:
                    return got
                self.sock.settimeout(remain)
                cmd, body = self.recv()
                assert cmd == 51, (cmd, body.hex())
                got += parse_inner(body)
                if any(op in want_ops for op, _ in got):
                    return got
        except (TimeoutError, socket.timeout):
            return got
        finally:
            self.sock.settimeout(5)

    def close(self):
        try:
            self._send_frame(0x8, b"")
        except OSError:
            pass
        self.sock.close()


def http_get(path: str):
    with socket.create_connection((HOST, WWW_PORT), timeout=5) as s:
        s.sendall(f"GET {path} HTTP/1.1\r\nHost: {HOST}\r\n"
                  "Connection: close\r\n\r\n".encode())
        resp = b""
        while True:
            chunk = s.recv(65536)
            if not chunk:
                break
            resp += chunk
    head, _, body = resp.partition(b"\r\n\r\n")
    status = int(head.split(b" ")[1])
    return status, head.decode(errors="replace"), body


def main():
    print(f"[http] GET / on :{WWW_PORT}")
    status, _head, body = http_get("/")
    assert status == 200, status
    assert b"AO" in body and b"www client" in body, body[:200]
    print(f"  ok index.html {len(body)}B")
    for asset in ("loginbg.png", "map10.png", "map10.json",
                  "map13.png", "map13.json", "map4.png", "map17.json",
                  "body_female1.png", "manifest.json"):
        status, _head, body = http_get("/assets/" + asset)
        if status == 404:
            print(f"  skip assets/{asset}: 404（資產未產出）")
        else:
            assert status == 200, (asset, status)
            print(f"  ok assets/{asset} {len(body)}B")

    acct = ("ws%d" % int(time.time()))[:20]   # 每跑新帳號
    char_name = ("W%d" % int(time.time()))[:20]
    print(f"[login] WS -> {HOST}:{LOGIN_PORT} acct={acct}")
    login = WsConn(HOST, LOGIN_PORT, b"LOGIN")
    login.send(5, fixed("AglaiaClient", 12) + bytes([2, 2, 3]))
    body = login.expect(6, "HELLO 成功")
    assert body == fixed("KIWIOnline", 10), body
    login.send(7, fixed(acct, 20) + fixed("secret", 10))
    body = login.expect(16, "登入成功+伺服器列表")
    assert body[0] == 1 and len(body) == 73, (body[0], len(body))
    name = body[1:33].split(b"\0")[0]
    ip = body[33:49].split(b"\0")[0].decode()
    port = struct.unpack("<I", body[49:53])[0]
    print(f"  server list: {name} {ip}:{port}")
    assert port == GAME_PORT, port
    login.close()

    print(f"[game] WS -> {ip}:{port}")
    game = WsConn(ip, port, b"AGLAIA")
    body = game.expect(5, "Game 主動 hello")
    assert body == b"AglaiaGameServer", body
    game.send(5, fixed("AglaiaClient", 12) + bytes([2, 2, 3]))
    game.expect(6, "HELLO 成功")
    game.send(7, fixed(acct, 20) + fixed("secret", 10))
    game.send(33)
    body = game.expect(30, "角色列表 3x92B")
    assert len(body) == 3 * 92, len(body)
    game.send(32, fixed(char_name, 20))
    body = game.expect(30, "創角後列表")
    assert body[:20].split(b"\0")[0] == char_name.encode(), body[:20]
    print(f"  ok 創角 {char_name}")

    game.send(31, bytes([0]))
    body = game.expect(21, "選角結果")
    assert body[0] == 1, body
    recs = parse_inner(game.expect(51, "狀態20 224+addmain"))
    assert [op for op, _ in recs] == [224, 210], recs
    map_id = struct.unpack("<I", recs[0][1][:4])[0]
    assert map_id == 13, map_id  # 出生風之聖地
    p = recs[1][1]
    char_num = struct.unpack("<H", p[0:2])[0]
    x, y = struct.unpack("<HH", p[68:72])
    print(f"  addmain id={char_num} name={p[4:20].split(bytes(1))[0]} "
          f"pos=({x},{y})")
    game.send(43)
    recs = parse_inner(game.expect(51, "addmainsimple"))
    assert [op for op, _ in recs] == [211], recs
    for page, want in ((2, 246), (3, 265), (4, 266)):
        game.send(42, bytes([page]))
        recs = parse_inner(game.expect(51, f"分頁{page}"))
        assert [op for op, _ in recs] == [want], recs
        print(f"  summary op{want}: {len(recs[0][1])}B")
    game.send(44)
    recs = parse_inner(game.expect(51, "進圖 AOI"))
    ops = [op for op, _ in recs]
    print(f"  AOI records: {ops}")
    assert ops.count(213) == 36 and ops.count(214) == 0, ops  # map13 城鎮圖

    print("[game] 移動 + 聊天（自己收到廣播）")
    game.send(50, inner(101, struct.pack("<HHHH", char_num, 122, 181, 0)))
    recs = game.collect_inner({221})
    moves = [pl for op, pl in recs if op == 221]
    assert moves, recs
    count, eid, _t, mx, my = struct.unpack("<IHHHH", moves[0])
    assert (count, eid, mx, my) == (1, char_num, 122, 181), moves[0]
    print(f"  ok 移動廣播 221 -> ({mx},{my})")

    text = ("ws hello %d" % int(time.time())).encode()
    game.send(50, inner(100, struct.pack("<HH", char_num, len(text)) + text))
    recs = game.collect_inner({220})
    chats = [pl for op, pl in recs if op == 220]
    assert chats, recs
    p = chats[0]
    assert p[4:20].split(b"\0")[0] == char_name.encode(), p
    assert struct.unpack("<H", p[20:22])[0] == char_num
    assert p[24:] == text, p
    print(f"  ok 聊天廣播 220: {text.decode()}")
    game.close()

    print("AO WS E2E PASSED")


if __name__ == "__main__":
    main()
