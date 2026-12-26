#!/usr/bin/env python3
"""roBrowser 形狀 e2e：經內建 wsProxy（ws://host:5999/<目標 host:port>）
以 WebSocket binary frame 走 ro 封包 Login -> Char -> Map，
packetver 20211103、packet_obfuscation 關閉（不設 NEOLITH_PACKET_KEYS，
與 roBrowserLegacy 文件要求一致：Disable packet_obfuscation）。

這驗證的是 wsProxy 轉發 + ro 封包串流在 WS 上的形狀，
不是真 roBrowser + GRF 的瀏覽器實跑（GRF 資產自備，見
examples/robrowser/README.md）。

Usage: python3 tools/robrowser_ws_e2e.py [path-to-neolith-sharp.dll]
"""
import base64
import os
import shutil
import socket
import struct
import subprocess
import sys
import time

LOGIN_PORT, CHAR_PORT, MAP_PORT, WS_PORT = 26901, 26122, 25122, 25999
PACKETVER = 20211103

SERVER_LEN = {
    0x006a: 23, 0x0ac4: -1, 0x006b: -1, 0x0ac5: 156,
    0x0073: 11, 0x007f: 6, 0x0080: 7, 0x0086: 16, 0x008a: 29,
    0x008d: -1, 0x008e: -1, 0x0091: 22, 0x009d: 17, 0x00a1: 6,
    0x09ff: 79, 0x09fd: 79, 0x09fe: 86, 0x0095: 30, 0x00b0: 8,
    0x010e: 11, 0x010f: -1, 0x0110: 12, 0x0114: 15,
    0x011a: 31, 0x013e: 24, 0x00b4: -1, 0x00b5: 6, 0x00b6: 6,
    0x00b7: -1, 0x0142: 6, 0x0144: 6, 0x00a0: 25, 0x01c8: 7,
    0x00aa: 7, 0x00ac: 7, 0x0b09: -1, 0x0b0a: -1, 0x00a3: -1,
    0x099b: 8, 0x009a: -1, 0x0b27: -1, 0x0b2d: 11, 0x0b2e: 4,
    0x00a4: -1, 0x016c: 43, 0x01b6: 110, 0x0154: -1, 0x00fe: 30,
    0x006c: 3, 0x006e: 3, 0x006f: 2, 0x0070: 3, 0x0078: 54, 0x0097: -1,
    0x0098: 3, 0x00a5: -1, 0x00a6: -1, 0x00af: 6, 0x00b3: 3, 0x00c0: 7,
    0x00c4: 6, 0x00c6: -1, 0x00c7: -1, 0x00ca: 3, 0x00cb: 3, 0x00e5: 26,
    0x00e7: 3, 0x00e9: 21, 0x00ea: 5, 0x00ec: 3, 0x00ef: 2, 0x00f0: 3,
    0x00f2: 6, 0x00f4: 23, 0x00f6: 8, 0x00f8: 2, 0x00fa: 3, 0x00fb: -1,
    0x0101: 8, 0x0105: 31, 0x0106: 10, 0x0109: -1, 0x012d: 4, 0x0131: 86,
    0x0132: 6, 0x0133: -1, 0x0135: 7, 0x0136: -1, 0x0137: 18, 0x0167: 3,
    0x0169: 3, 0x016a: 30, 0x016d: 14, 0x016f: 182, 0x0173: 3, 0x017f: -1,
    0x018b: 4, 0x019e: 2, 0x01a0: 3, 0x01a2: 37, 0x01a3: 7, 0x01a4: 11,
    0x01a6: -1, 0x01aa: 10, 0x0250: 3, 0x0252: -1, 0x0256: 5, 0x025e: 4,
    0x025f: 6, 0x02d9: 10, 0x07f6: 13, 0x09e7: 3, 0x09ed: 3, 0x09f2: 12,
    0x09f4: 12, 0x09f6: 11, 0x09fc: 6, 0x0a07: 9, 0x0a12: 27, 0x0a28: 3,
    0x0a51: 34, 0x0ac2: -1, 0x0b3f: 64, 0x0b63: -1,
}


def s_fixed(s, n):
    b = s.encode()
    return b[:n].ljust(n, b"\x00")


def read_fixed(raw, off, n):
    return raw[off:off + n].split(b"\x00")[0].decode(errors="replace")


class WsClient:
    """最小 RFC6455 client：binary frame、client 遮罩、收 frame 組串流。"""

    def __init__(self, target_port, prefix=b""):
        self.sock = socket.create_connection(("127.0.0.1", WS_PORT),
                                             timeout=5)
        key = base64.b64encode(os.urandom(16)).decode()
        req = (f"GET /127.0.0.1:{target_port} HTTP/1.1\r\n"
               f"Host: 127.0.0.1:{WS_PORT}\r\n"
               "Upgrade: websocket\r\nConnection: Upgrade\r\n"
               f"Sec-WebSocket-Key: {key}\r\n"
               "Sec-WebSocket-Version: 13\r\n\r\n")
        self.sock.sendall(req.encode())
        resp = b""
        while b"\r\n\r\n" not in resp:
            chunk = self.sock.recv(4096)
            assert chunk, "wsproxy closed during handshake"
            resp += chunk
        head, self.raw = resp.split(b"\r\n\r\n", 1)
        assert b" 101 " in head.split(b"\r\n")[0], head[:200]
        self.buf = b""
        if prefix:
            self.send_raw(prefix)

    def send_raw(self, data):
        mask = os.urandom(4)
        masked = bytes(b ^ mask[i % 4] for i, b in enumerate(data))
        n = len(data)
        if n < 126:
            hdr = struct.pack("BB", 0x82, 0x80 | n)
        elif n < 65536:
            hdr = struct.pack(">BBH", 0x82, 0x80 | 126, n)
        else:
            hdr = struct.pack(">BBQ", 0x82, 0x80 | 127, n)
        self.sock.sendall(hdr + mask + masked)

    def send(self, cmd, payload=b""):
        self.send_raw(struct.pack("<H", cmd) + payload)

    def _fill(self, need):
        while len(self.buf) < need:
            while len(self.raw) < 2:
                chunk = self.sock.recv(65536)
                assert chunk, "wsproxy closed connection"
                self.raw += chunk
            b0, b1 = self.raw[0], self.raw[1]
            opcode, n, off = b0 & 0x0F, b1 & 0x7F, 2
            if n == 126:
                while len(self.raw) < off + 2:
                    self.raw += self.sock.recv(65536)
                n = struct.unpack_from(">H", self.raw, off)[0]
                off += 2
            elif n == 127:
                while len(self.raw) < off + 8:
                    self.raw += self.sock.recv(65536)
                n = struct.unpack_from(">Q", self.raw, off)[0]
                off += 8
            while len(self.raw) < off + n:
                chunk = self.sock.recv(65536)
                assert chunk, "wsproxy closed connection"
                self.raw += chunk
            payload, self.raw = self.raw[off:off + n], self.raw[off + n:]
            if opcode == 2:  # binary
                self.buf += payload
            elif opcode == 8:
                raise ConnectionError("ws close frame")

    def recv_exact(self, n):
        self._fill(n)
        out, self.buf = self.buf[:n], self.buf[n:]
        return out

    def recv(self):
        self._fill(2)
        cmd = struct.unpack_from("<H", self.buf, 0)[0]
        total = SERVER_LEN.get(cmd)
        assert total is not None, f"unexpected server cmd 0x{cmd:04x}"
        if total < 0:
            self._fill(4)
            total = struct.unpack_from("<H", self.buf, 2)[0]
        raw = self.recv_exact(total)
        print(f"    <- 0x{cmd:04x} len {total}")
        return cmd, raw

    def recv_until(self, want, limit=80):
        seen = []
        for _ in range(limit):
            cmd, raw = self.recv()
            seen.append((cmd, raw))
            if cmd == want:
                return cmd, raw, seen
        raise AssertionError(f"cmd 0x{want:04x} not seen")

    def close(self):
        try:
            self.sock.close()
        except OSError:
            pass


DATA_FILES = ["mudlib/data/accounts.o", "mudlib/data/script_d.o",
              "mudlib/data/social.o", "mudlib/data/woe.o",
              "mudlib/data/trade.o", "mudlib/data/pet.o",
              "mudlib/data/service.o", "mudlib/data/accounts.journal",
              "mudlib/data/accounts.snapshot"]


def main():
    dll = sys.argv[1] if len(sys.argv) > 1 else \
        "/home/hatch/workspace/.tools/neolith-sharp.dll"
    backups = {}
    for path in DATA_FILES:
        if os.path.exists(path):
            backups[path] = path + ".robrowser-e2e-backup"
            shutil.move(path, backups[path])
    env = dict(os.environ)
    env.pop("NEOLITH_PACKET_KEYS", None)  # obfuscation 關閉
    env.update({
        "NEOLITH_PROTOCOL": "ro",
        "NEOLITH_PACKETVER": str(PACKETVER),
        "NEOLITH_LOGIN_PORT": str(LOGIN_PORT),
        "NEOLITH_CHAR_PORT": str(CHAR_PORT),
        "NEOLITH_MAP_PORT": str(MAP_PORT),
        "NEOLITH_WS_PORT": str(WS_PORT),
        "NEOLITH_WWW_PORT": "0",
    })
    native = os.environ.get("NEOLITH_BIN")
    cmd = [native] if native else ["/home/hatch/workspace/.dotnet/dotnet", dll]
    proc = subprocess.Popen(cmd + ["-f", "mudlib/config.mmorpg"],
                            stdout=subprocess.PIPE,
                            stderr=subprocess.STDOUT, text=True, env=env)
    try:
        deadline = time.time() + 15
        while True:
            if proc.poll() is not None:
                raise RuntimeError("driver exited early:\n" +
                                   proc.stdout.read())
            try:
                socket.create_connection(("127.0.0.1", WS_PORT),
                                         timeout=1).close()
                break
            except OSError:
                if time.time() > deadline:
                    raise RuntimeError("driver did not start")
                time.sleep(0.2)

        print("== ws login: hero/secret -> 0x0ac4")
        c = WsClient(LOGIN_PORT)
        c.send(0x0064, struct.pack("<I", PACKETVER) +
               s_fixed("hero", 24) + s_fixed("secret", 24) + b"\x00")
        cmd_, raw = c.recv()
        assert cmd_ == 0x0ac4, hex(cmd_)
        auth, account_id, login2 = struct.unpack_from("<III", raw, 4)
        sex = raw[4 + 12 + 4 + 26]
        off = 4 + 12 + 4 + 26 + 1 + 17
        ip, port = struct.unpack_from("<IH", raw, off)
        assert port == CHAR_PORT, port
        print(f"    account={account_id} char port={port}")
        c.close()

        print("== ws char: AID prefix + 0x0065 -> 0x006b, select -> 0x0ac5")
        c = WsClient(CHAR_PORT, prefix=struct.pack("<I", account_id))
        c.send(0x0065, struct.pack("<IIIHB", account_id, auth,
                                   login2, 0, sex))
        echo = c.recv_exact(4)
        assert struct.unpack("<I", echo)[0] == account_id
        cmd_, raw = c.recv()
        assert cmd_ == 0x006b, hex(cmd_)
        rec = 4 + 3 + 20
        char_id = struct.unpack_from("<I", raw, rec)[0]
        assert read_fixed(raw, rec + 106, 24) == "Hero"
        slot = raw[rec + 136]
        c.send(0x0066, bytes([slot]))
        cmd_, raw = c.recv()
        assert cmd_ == 0x0ac5 and len(raw) == 156, (hex(cmd_), len(raw))
        zport = struct.unpack_from("<H", raw, 26)[0]
        assert zport == MAP_PORT, zport
        print(f"    char={char_id} slot={slot} map port={zport}")
        c.close()

        print("== ws map: AID prefix + 0x0072 -> 0x0073, load-end")
        m = WsClient(MAP_PORT, prefix=struct.pack("<I", account_id))
        m.send(0x0072, struct.pack("<IIIIB", account_id, char_id,
                                   auth, 123456, sex))
        cmd_, raw, seen = m.recv_until(0x0073)
        assert struct.unpack_from("<I", raw, 2)[0] == 123456
        m.send(0x007d)
        m.send(0x007e, struct.pack("<I", 777))
        cmd_, raw, seen2 = m.recv_until(0x007f)
        assert struct.unpack_from("<I", raw, 2)[0] == 777
        spawns = [r for c_, r in seen + seen2 if c_ == 0x09ff]
        assert spawns, "modern spawn 0x09ff not seen over ws"
        print(f"    enter ok, spawns={len(spawns)}")
        m.close()

        print("== wsproxy whitelist: foreign target refused")
        s = socket.create_connection(("127.0.0.1", WS_PORT), timeout=5)
        key = base64.b64encode(os.urandom(16)).decode()
        s.sendall((f"GET /10.0.0.9:6900 HTTP/1.1\r\nHost: x\r\n"
                   "Upgrade: websocket\r\nConnection: Upgrade\r\n"
                   f"Sec-WebSocket-Key: {key}\r\n"
                   "Sec-WebSocket-Version: 13\r\n\r\n").encode())
        resp = s.recv(4096)
        assert b"403" in resp.split(b"\r\n")[0], resp[:120]
        s.close()
        print("    403 as expected")

        print("ROBROWSER WS E2E PASSED")
    finally:
        proc.terminate()
        try:
            proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            proc.kill()
        for path, backup in backups.items():
            if os.path.exists(path):
                os.remove(path)
            shutil.move(backup, path)


if __name__ == "__main__":
    main()
