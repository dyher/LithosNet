#!/usr/bin/env python3
# 神劍 www/WS e2e：手刻 RFC6455 client（無 websocket 套件），
# 經 wsproxy 走完整流程：HTTP GET /（www index）+ assets →
# WS 登入 (Login 11042, key LOGIN, marker 0xff) → 伺服器列表 →
# WS Game 握手/再驗 (2011, key GODSWORD, marker 0x00) →
# 角色列表 2x32B → 創角 cmd31/刪角 cmd34（空槽才測，測完刪掉）→
# 選角 cmd32 → 210/211/分頁 → cmd44 進圖 AOI (NPCx3/怪x2) →
# cmd50 聊天/移動/攻擊/NPC（自己收到廣播，移動後移回原位）。
# 資產缺失（404）時跳過該項並註明（資產可能由另一路並行產出）。
# 帳號預設 hero/secret（種子帳號，不需 SJ_AUTOREGISTER）。
# 用法：python3 tools/sj_ws_e2e.py [www_port] [ws_port] [login_port] [game_port]
import base64
import hashlib
import os
import socket
import struct
import sys
import time

WWW_PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 18082
WS_PORT = int(sys.argv[2]) if len(sys.argv) > 2 else 5997
LOGIN_PORT = int(sys.argv[3]) if len(sys.argv) > 3 else 11042
GAME_PORT = int(sys.argv[4]) if len(sys.argv) > 4 else 2011
HOST = "127.0.0.1"


# ---- 神劍框架加密（同 sj_client_e2e.py / 神劍封包表）----
def encode(key: bytes, cmd: int, body: bytes = b"", marker: int = 0,
           seed: int = 0x5A) -> bytes:
    plain = struct.pack("<I", cmd) + body
    enc = bytes(((~b) + key[i % len(key)] + seed) & 0xFF
                for i, b in enumerate(plain))
    return struct.pack("<HBB", (~len(plain)) & 0xFFFF,
                       (~seed) & 0xFF, marker) + enc


def fixed(s: str, n: int) -> bytes:
    b = s.encode()
    return b[:n].ljust(n, b"\0")


# cmd51 record 總長（含 opcode 4B），payload 長度【實測推進量】
INNER_LEN = {210: 360, 211: 256, 212: 88, 213: 28, 214: 56,
             223: 16, 224: 8, 232: 16, 280: 14}


def parse_inner(body: bytes):
    recs, off = [], 0
    while off + 4 <= len(body):
        op = struct.unpack("<I", body[off:off + 4])[0]
        if op == 220:      # 聊天 payload 20+len，len@payload+18
            tlen = struct.unpack("<H", body[off + 22:off + 24])[0]
            total = 4 + 20 + tlen
        elif op in (215, 221, 222, 246, 265, 266):
            count = struct.unpack("<I", body[off + 4:off + 8])[0]
            total = 8 + count * {215: 2, 221: 8, 222: 12,
                                 246: 12, 265: 12, 266: 12}[op]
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
    """ws://HOST:WS_PORT/<目標host:port>，binary frame 原樣承載 神劍串流。"""

    def __init__(self, target_host: str, target_port: int, key: bytes, marker: int = 0):
        self.marker = marker
        self.key = key
        self.buf = b""       # socket 未解析 byte
        self.stream = b""    # WS binary payload 串接（神劍框架串流）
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
        """收一個完整 WS 訊息，binary payload 併入 神劍串流。"""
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
        self._send_frame(0x2, encode(self.key, cmd, body, self.marker))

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
    assert "神劍".encode() in body and b"www client" in body, body[:200]
    print(f"  ok index.html {len(body)}B")
    missing = []
    for asset in ("loginbg.png", "map1.png", "map1.json",
                  "body_male1.png", "manifest.json"):
        status, _head, body = http_get("/assets/" + asset)
        if status == 404:
            missing.append(asset)
            print(f"  skip assets/{asset}: 404（資產未產出）")
        else:
            assert status == 200, (asset, status)
            print(f"  ok assets/{asset} {len(body)}B")

    print(f"[login] WS -> {HOST}:{LOGIN_PORT} acct=hero")
    login = WsConn(HOST, LOGIN_PORT, b"LOGIN", marker=0xFF)
    body = login.expect(5, "Login 主動 hello")
    assert b"GodSword Login Server" in body, body
    login.send(5, fixed("GodSword Player", 15) + bytes([3, 0, 8]))
    body = login.expect(6, "HELLO 成功")
    assert body == b"KIWI", body
    login.send(7, fixed("hero", 20) + fixed("secret", 20))
    body = login.expect(16, "登入成功+伺服器列表")
    assert body[0] == 1 and len(body) == 73, (body[0], len(body))
    name = body[1:33].split(b"\0")[0]
    ip = body[33:49].split(b"\0")[0].decode()
    port = struct.unpack("<I", body[49:53])[0]
    print(f"  server list: {name} {ip}:{port}")
    assert port == GAME_PORT, port
    login.close()

    print(f"[game] WS -> {ip}:{port}")
    game = WsConn(ip, port, b"GODSWORD", marker=0x00)
    body = game.expect(5, "Game 主動 hello")
    assert b"GodSword Game Server" in body, body
    game.send(5, fixed("GodSword Player", 15) + bytes([3, 0, 8]))
    body = game.expect(6, "HELLO 成功")
    assert body == b"KIWI", body
    game.send(7, fixed("hero", 20) + fixed("secret", 20))
    game.send(33)
    body = game.expect(30, "角色列表 2x32B")
    assert len(body) == 64, len(body)
    slot0, slot1 = body[:32], body[32:64]
    print(f"  slot0={slot0[:12]} slot1={slot1[:12]}")
    assert slot0[:4] == b"Hero", slot0[:12]

    if slot1[0] == 0:  # 空槽才測創角/刪角，測完刪掉不留殘留
        game.send(31, fixed("WsTest", 12))   # 創角 cmd31（與 AO 相反）
        body = game.expect(30, "創角後列表")
        assert body[32:38] == b"WsTest", body[32:44]
        print("  ok 創角 cmd31 WsTest @slot1")
        game.send(34, bytes([1]))            # 刪角 cmd34
        body = game.expect(38, "刪角結果")
        assert body[0] == 1, body
        body = game.expect(30, "刪角後列表")
        assert body[32] == 0, body[32:44]
        slot0 = body[:32]
        print("  ok 刪角 cmd34 slot1 已清空")
    else:
        print("  skip 創角/刪角：slot1 已有角色")

    game.send(32, slot0 + bytes([0]))        # 選角 cmd32: 32B+slot
    body = game.expect(21, "選角結果")
    assert body[0] == 1, body
    recs = parse_inner(game.expect(51, "addmain 210"))
    assert [op for op, _ in recs] == [210], recs
    p = recs[0][1]
    assert len(p) == 356, len(p)
    char_num = struct.unpack("<H", p[0:2])[0]
    cname = p[8:20].split(b"\0")[0]
    x, y = struct.unpack("<HH", p[100:104])
    print(f"  210 id={char_num} name={cname} pos=({x},{y})")
    assert cname == b"Hero"
    orig_x, orig_y = x, y

    game.send(43)
    recs = parse_inner(game.expect(51, "addmainsimple 211"))
    assert [op for op, _ in recs] == [211] and len(recs[0][1]) == 252
    for page, want in ((2, 246), (3, 265), (4, 266)):
        game.send(42, bytes([page]))
        recs = parse_inner(game.expect(51, f"分頁{page}"))
        assert [op for op, _ in recs] == [want], recs
        count = struct.unpack("<I", recs[0][1][:4])[0]
        print(f"  summary op{want}: count={count}（骨架空表）")
    game.send(44)
    recs = parse_inner(game.expect(51, "進圖 AOI"))
    ops = [op for op, _ in recs]
    print(f"  AOI records: {ops}")
    assert ops.count(213) == 4 and ops.count(214) == 2, ops
    for op, p in recs:
        if op in (213, 214):
            eid = struct.unpack("<I", p[0:4])[0]
            nm = p[4:16].split(b"\0")[0].decode("big5", "replace")
            ex, ey = struct.unpack("<HH", p[16:20])
            print(f"  {'NPC' if op == 213 else '怪'} id={eid} {nm} ({ex},{ey})")

    print("[game] 聊天 + 移動 + 攻擊 + NPC（自己收到廣播）")
    text = ("ws hello %d" % int(time.time())).encode()
    game.send(50, inner(100, struct.pack("<HH", char_num, len(text)) + text))
    recs = game.collect_inner({220})
    chats = [pl for op, pl in recs if op == 220]
    assert chats, recs
    p = chats[0]
    assert p[4:16].split(b"\0")[0] == b"Hero", p
    assert struct.unpack("<H", p[16:18])[0] == char_num
    assert p[20:] == text, p
    print(f"  ok 聊天廣播 220: {text.decode()}")

    game.send(50, inner(101, struct.pack("<HHHH", char_num, 101, 102, 0)))
    recs = game.collect_inner({221})
    moves = [pl for op, pl in recs if op == 221]
    assert moves, recs
    count, eid, _t, mx, my = struct.unpack("<IHHHH", moves[0])
    assert (count, eid, mx, my) == (1, char_num, 101, 102), moves[0]
    print(f"  ok 移動廣播 221 -> ({mx},{my})")

    game.send(50, inner(102, struct.pack("<HH", char_num, 3001)))
    recs = game.collect_inner({232})
    dmgs = [pl for op, pl in recs if op == 232]
    assert dmgs, recs
    dmg, _z, target, attacker = struct.unpack("<HHHH", dmgs[0][:8])
    assert (target, attacker) == (3001, char_num), dmgs[0]
    print(f"  ok 攻擊傷害 232: -{dmg} -> 怪3001")

    game.send(50, inner(104, struct.pack("<HH", char_num, 2001)))
    recs = game.collect_inner({220})
    chats = [pl for op, pl in recs if op == 220]
    assert chats, recs
    print(f"  ok NPC 對話 220: {chats[0][20:]}")

    # 移回原位，不留測試座標殘留
    game.send(50, inner(101, struct.pack(
        "<HHHH", char_num, orig_x, orig_y, 0)))
    recs = game.collect_inner({221})
    assert any(op == 221 for op, _ in recs), recs
    print(f"  ok 移回原位 ({orig_x},{orig_y})")
    game.close()

    if missing:
        print(f"  注意：assets 缺失 {missing}（整合時再跑）")
    print("SJ WS E2E PASSED")


if __name__ == "__main__":
    main()
