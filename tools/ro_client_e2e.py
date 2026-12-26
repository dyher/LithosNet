#!/usr/bin/env python3
"""模擬真 RO client e2e：以真封包形狀（packetver 20211103 代表版）
走 Login -> Char -> Map，含 map 連線 packet_keys cmd 混淆；
map 段含現代 spawn 族（0x09ff）、問名（0x0094/0x0095）、
技能清單/施放（0x010f/0x0113/0x0114/0x0110）、商店流程
（0x0090/0x00c4/0x00c5/0x00c6/0x00c8/0x00ca/0x00c7/0x00cb，
合成 NAID 900001 = npc_sample 第一間商店 Tool Dealer）、
NPC 對話（合成 NAID 910001 = Guide，0x00b4/00b5/00b9/
00b7/00b8/00b6/0146）、密語（0x0096/0097/0098）、表情
（0x00bf/00c0）、組隊（0x00f9/00fa/00fb/0101/0108/0109/
0102/0100）、物品使用/穿脫（0x00a7/01c8/00a9/00aa/00ab/
00ac，背包 index 2 起）、背包/裝備清單（進圖/load-end
0x0b09/0x0b0a 現代族）、倉庫（@storage 開倉、0x00a5/
00a6/00f2 清單、0x00f3/00f4 存入、0x00f5/00f6 取出、
0x00f7/00f8 關閉）、雙 client 交易（mage 帳號，
0x00e4-0x00f0 邀請/接受/加物品/zeny/鎖定/確認/取消）、
露天（@vending/0x012d 開攤視窗、0x012f 開攤、
0x0131 看板、0x0130/0133 清單、0x0134/0135 購買、
0x0137 售出通知、0x012e/0132 收攤）、郵件 Rodex
（0x0b97/0a51 收件者確認、0a08/0a12 開寫信、
0a04/0b3f 加附件、0a06/0a07 移除附件、0a6e/09ed
寄送、09e7 未讀、0ac0/0ac2 清單、09ea/0b63 讀信、
09f1/09f2 領 zeny、09f3/09f4 領物品、09f5/09f6
刪信、0b98 退信）、寵物（馴服道具 019e/019f/01a0 捕捉、
孵化器 01a6/01a7 孵化、01a1 選單、01a2 資訊、01a3 餵食、
01a4 狀態、01a5 改名、01a9/01aa 表情、02d8/02d9 自動
餵食設定、09fb/09fc 進化）、公會（0x0165 建會/0168 邀請/016b 加入/014d 資訊成員/
016e 公告/017e 聊天/0172 離開）、城戰（009a WoE 公告/
0b27 城堡清單/0b2c/0b2d 投資資訊/0b28/0b2e 城堡傳送/
099b 地圖屬性）、重生 ack（0x00b2/00b3）、
離開（0x018a/018b）。

這不是真 client 實機驗證：封包形狀依 rAthena packets.hpp /
auriga packet_db.lua 的公開佈局撰寫，真 client 待使用者實測
（docs/協定對齊.md 缺口清單）。

Usage: python3 tools/ro_client_e2e.py [path-to-neolith-sharp.dll]
"""
import os
import shutil
import socket
import struct
import subprocess
import sys
import time

LOGIN_PORT, CHAR_PORT, MAP_PORT = 26900, 26121, 25121
KEYS = (0x12345678, 0x1103515245 & 0xFFFFFFFF, 12345)

# server -> client 核心封包長度（-1 變長，length 在 offset 2）
SERVER_LEN = {
    0x006a: 23, 0x0ac4: -1, 0x006b: -1, 0x006c: 3, 0x006e: 3,
    0x006f: 2, 0x0070: 3, 0x0ac5: 156, 0x0073: 11, 0x0078: 54,
    0x007f: 6, 0x0080: 7, 0x0086: 16, 0x008a: 29, 0x008d: -1,
    0x008e: -1, 0x0091: 22, 0x009d: 17, 0x00a1: 6,
    # 現代 spawn 族 + 問名 + 狀態參數
    0x09ff: 79, 0x09fd: 79, 0x09fe: 86, 0x0095: 30, 0x00b0: 8,
    # 技能族
    0x010e: 11, 0x010f: -1, 0x0110: 12, 0x0114: 15,
    0x011a: 31, 0x013e: 24,
    # 商店族
    0x00c4: 6, 0x00c6: -1, 0x00c7: -1, 0x00ca: 3, 0x00cb: 3,
    # 對話族 / 物品族 / 組隊族 / 密語表情重生離開經驗
    0x00b4: -1, 0x00b5: 6, 0x00b6: 6, 0x00b7: -1,
    0x0142: 6, 0x0144: 6,
    0x00a0: 25, 0x01c8: 7, 0x00aa: 7, 0x00ac: 7,
    0x00fa: 3, 0x00fe: 30, 0x00fb: -1, 0x0101: 8,
    0x0105: 31, 0x0109: -1, 0x0106: 10,
    0x0097: -1, 0x0098: 3, 0x00b3: 3, 0x00c0: 7,
    0x018b: 4, 0x07f6: 13,
    # 背包/裝備清單（經典+現代族）/ 倉庫族
    0x00a3: -1, 0x00a4: -1, 0x0b09: -1, 0x0b0a: -1,
    0x00a5: -1, 0x00a6: -1, 0x00af: 6, 0x00f2: 6,
    0x00f4: 23, 0x00f6: 8, 0x00f8: 2,
    # 交易族 / 公會族
    0x00e5: 26, 0x00e7: 3, 0x00e9: 21, 0x00ea: 5,
    0x00ec: 3, 0x00ef: 2, 0x00f0: 3,
    0x012d: 4, 0x0131: 86, 0x0132: 6, 0x0133: -1,
    0x0135: 7, 0x0136: -1, 0x0a28: 3, 0x0137: 18,
    0x0167: 3, 0x0169: 3, 0x016a: 30, 0x016c: 43,
    0x016d: 14, 0x016f: 182, 0x0173: 3, 0x017f: -1,
    0x01b6: 110, 0x0154: -1,
    # 郵件 Rodex 族
    0x09e7: 3, 0x0ac2: -1, 0x0b63: -1, 0x09ed: 3,
    0x09f2: 12, 0x09f4: 12, 0x09f6: 11, 0x0a07: 9,
    0x0a12: 27, 0x0a51: 34, 0x0b3f: 64,
    # 拍賣經典族（結標 ack 0x025e 長 4）
    0x025f: 6, 0x0256: 5, 0x0250: 3, 0x0252: -1, 0x025e: 4,
    # 寵物族（資訊 37/餵食寬 id 7/狀態 11/蛋清單變長）
    0x019e: 2, 0x01a0: 3, 0x01a2: 37, 0x01a3: 7,
    0x01a4: 11, 0x01a6: -1, 0x01aa: 10, 0x02d9: 10,
    0x09fc: 6,
    # 城戰族（公告變長/城堡清單變長/傳送 ack/投資資訊/
    # 地圖屬性）
    0x009a: -1, 0x0b27: -1, 0x0b2e: 4, 0x0b2d: 11,
    0x099b: 8,
}


class Lcg:
    """packet_keys 輪替：state0=k0，初始推進兩步，之後每封包一步；
    wire cmd ^= (state >> 16) & 0x7fff（收送各一條狀態）。"""

    def __init__(self):
        self.state = KEYS[0]
        for _ in range(2):
            self.advance()

    def advance(self):
        self.state = (self.state * KEYS[1] + KEYS[2]) & 0xFFFFFFFF

    def apply(self, cmd):
        wire = cmd ^ ((self.state >> 16) & 0x7FFF)
        self.advance()
        return wire


def s_fixed(text, n):
    return text.encode()[:n].ljust(n, b"\0")


def read_fixed(buf, off, n):
    return buf[off:off + n].split(b"\0")[0].decode(errors="replace")


def pack_pos(x, y, dir_=0):
    return bytes([x >> 2, ((x & 3) << 6) | ((y >> 4) & 0x3F),
                  ((y & 0xF) << 4) | (dir_ & 0xF)])


def unpack_pos(b):
    return ((b[0] << 2) | (b[1] >> 6),
            ((b[1] & 0x3F) << 4) | (b[2] >> 4), b[2] & 0xF)


class Client:
    def __init__(self, port, obfuscate=False, prefix=b""):
        self.sock = socket.create_connection(("127.0.0.1", port), timeout=5)
        self.buf = b""
        self.out_lcg = Lcg() if obfuscate else None
        self.in_lcg = Lcg() if obfuscate else None
        if prefix:
            self.sock.sendall(prefix)

    def send(self, cmd, payload=b"", variable=False):
        wire = self.out_lcg.apply(cmd) if self.out_lcg else cmd
        if variable:
            packet = struct.pack("<HH", wire, 4 + len(payload)) + payload
        else:
            packet = struct.pack("<H", wire) + payload
        self.sock.sendall(packet)

    def recv(self):
        while len(self.buf) < 2:
            chunk = self.sock.recv(65536)
            if not chunk:
                raise ConnectionError("server closed connection")
            self.buf += chunk
        wire = struct.unpack_from("<H", self.buf, 0)[0]
        # Peek logical cmd without advancing: clone state math.
        if self.in_lcg:
            cmd = wire ^ ((self.in_lcg.state >> 16) & 0x7FFF)
        else:
            cmd = wire
        total = SERVER_LEN.get(cmd)
        assert total is not None, f"unexpected server cmd 0x{cmd:04x}"
        if total < 0:
            while len(self.buf) < 4:
                self.buf += self.sock.recv(65536)
            total = struct.unpack_from("<H", self.buf, 2)[0]
        while len(self.buf) < total:
            chunk = self.sock.recv(65536)
            if not chunk:
                raise ConnectionError("server closed connection")
            self.buf += chunk
        raw, self.buf = self.buf[:total], self.buf[total:]
        if self.in_lcg:
            assert self.in_lcg.apply(wire) == cmd
        print(f"    <- 0x{cmd:04x} len {total}")
        return cmd, raw

    def recv_until(self, want, limit=80):
        seen = []
        for _ in range(limit):
            cmd, raw = self.recv()
            seen.append((cmd, raw))
            if cmd == want:
                return cmd, raw, seen
        raise AssertionError(f"cmd 0x{want:04x} not seen; got "
                             f"{[hex(c) for c, _ in seen]}")

    def close(self):
        self.sock.close()


def parse_bag(seen):
    """seen 中最後一份一般/裝備清單 -> {item_id: (index, count)}。
    寬 item_id 紀錄：一般 12 bytes、裝備 28 bytes（count 視為 1 格）。"""
    bag = {}
    for cmd, raw in seen:
        if cmd in (0x0b09, 0x00a3):
            for off in range(4, len(raw), 12):
                idx, item_id = struct.unpack_from("<HI", raw, off)
                count, = struct.unpack_from("<H", raw, off + 8)
                bag[item_id] = (idx, count)
        elif cmd in (0x0b0a, 0x00a4):
            for off in range(4, len(raw), 28):
                idx, item_id = struct.unpack_from("<HI", raw, off)
                bag[item_id] = (idx, 1)
    return bag


def parse_storage(seen):
    """seen 中最後一份倉庫清單 -> {item_id: (index, count)}。"""
    store = {}
    for cmd, raw in seen:
        if cmd == 0x00a5:
            for off in range(4, len(raw), 12):
                idx, item_id = struct.unpack_from("<HI", raw, off)
                count, = struct.unpack_from("<H", raw, off + 8)
                store[item_id] = (idx, count)
        elif cmd == 0x00a6:
            for off in range(4, len(raw), 28):
                idx, item_id = struct.unpack_from("<HI", raw, off)
                store[item_id] = (idx, 1)
    return store


def login_map(account, password, char_name):
    """第二 client：login -> char -> map enter + load-end，
    回 (client, account_id, char_id, enter_seen)。"""
    c = Client(LOGIN_PORT)
    c.send(0x0064, struct.pack("<I", 20211103) +
           s_fixed(account, 24) + s_fixed(password, 24) + b"\x00")
    cmd, raw = c.recv()
    assert cmd == 0x0ac4, hex(cmd)
    auth, account_id, login2 = struct.unpack_from("<III", raw, 4)
    sex = raw[4 + 12 + 4 + 26]
    c.close()
    c = Client(CHAR_PORT, prefix=struct.pack("<I", account_id))
    c.send(0x0065, struct.pack("<IIIHB", account_id, auth,
                               login2, 0, sex))
    assert struct.unpack("<I", c.sock.recv(4))[0] == account_id
    cmd, raw = c.recv()
    assert cmd == 0x006b, hex(cmd)
    rec = 4 + 3 + 20
    char_id, = struct.unpack_from("<I", raw, rec)
    assert read_fixed(raw, rec + 106, 24) == char_name
    slot = raw[rec + 136]
    c.send(0x0066, bytes([slot]))
    cmd, raw = c.recv()
    assert cmd == 0x0ac5, hex(cmd)
    c.close()
    m = Client(MAP_PORT, obfuscate=True,
               prefix=struct.pack("<I", account_id))
    m.send(0x0072, struct.pack("<IIIIB", account_id, char_id,
                               auth, 654321, sex))
    cmd, raw, seen = m.recv_until(0x0073)
    m.send(0x007d)  # load-end：背包清單重送
    m.sock.settimeout(1)
    try:
        while True:
            seen.append(m.recv())
    except (socket.timeout, TimeoutError):
        pass
    m.sock.settimeout(5)
    return m, account_id, char_id, seen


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
            backups[path] = path + ".ro-e2e-backup"
            shutil.move(path, backups[path])
    env = dict(os.environ)
    env.update({
        "NEOLITH_PROTOCOL": "ro",
        "NEOLITH_PACKETVER": "20211103",
        "NEOLITH_PACKET_KEYS": ",".join(str(k) for k in KEYS),
        "NEOLITH_LOGIN_PORT": str(LOGIN_PORT),
        "NEOLITH_CHAR_PORT": str(CHAR_PORT),
        "NEOLITH_MAP_PORT": str(MAP_PORT),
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
                socket.create_connection(("127.0.0.1", LOGIN_PORT),
                                         timeout=1).close()
                break
            except OSError:
                if time.time() > deadline:
                    raise RuntimeError("driver did not start")
                time.sleep(0.2)

        print("== login: bad password refused (0x006a len23)")
        c = Client(LOGIN_PORT)
        c.send(0x0064, struct.pack("<I", 20211103) +
               s_fixed("hero", 24) + s_fixed("wrong", 24) + b"\x00")
        cmd, raw = c.recv()
        assert cmd == 0x006a and len(raw) == 23, (hex(cmd), len(raw))
        c.close()

        print("== login: hero/secret -> 0x0ac4 accept + char server list")
        c = Client(LOGIN_PORT)
        c.send(0x0064, struct.pack("<I", 20211103) +
               s_fixed("hero", 24) + s_fixed("secret", 24) + b"\x00")
        cmd, raw = c.recv()
        assert cmd == 0x0ac4, hex(cmd)
        auth, account_id, login2 = struct.unpack_from("<III", raw, 4)
        sex = raw[4 + 12 + 4 + 26]
        # server record after token(17): ip,port,name20,users,type,new,unk128
        off = 4 + 12 + 4 + 26 + 1 + 17
        ip, port = struct.unpack_from("<IH", raw, off)
        name = read_fixed(raw, off + 6, 20)
        print(f"    auth={auth} account={account_id} sex={sex} "
              f"char={name} port={port}")
        assert port == CHAR_PORT and name == "NeolithSharp"
        c.close()

        print("== char: AID prefix + 0x0065 -> 0x006b CHARACTER_INFO list")
        c = Client(CHAR_PORT, prefix=struct.pack("<I", account_id))
        c.send(0x0065, struct.pack("<IIIHB", account_id, auth, login2, 0, sex))
        echo = c.sock.recv(4)
        assert struct.unpack("<I", echo)[0] == account_id, echo.hex()
        cmd, raw = c.recv()
        assert cmd == 0x006b, hex(cmd)
        total = raw[4]
        rec = 4 + 3 + 20  # len + total/premium + extension
        char_id = struct.unpack_from("<I", raw, rec)[0]
        # name offset inside 20211103 CHARACTER_INFO (172 bytes)
        char_name = read_fixed(raw, rec + 106, 24)
        slot = raw[rec + 136]
        map_name = read_fixed(raw, rec + 139, 16)
        print(f"    chars={total} first={char_name} id={char_id} "
              f"slot={slot} map={map_name}")
        assert total >= 1 and char_name == "Hero" and map_name.endswith(".gat")

        print("== char: select slot -> 0x0ac5 notify zonesvr")
        c.send(0x0066, bytes([slot]))
        cmd, raw = c.recv()
        assert cmd == 0x0ac5 and len(raw) == 156, (hex(cmd), len(raw))
        zchar = struct.unpack_from("<I", raw, 2)[0]
        zmap = read_fixed(raw, 6, 16)
        zip_, zport = struct.unpack_from("<IH", raw, 22)
        print(f"    char={zchar} map={zmap} port={zport}")
        assert zchar == char_id and zport == MAP_PORT
        c.close()

        print("== map: AID prefix + 0x0072 enter (obfuscated) -> 0x0073")
        m = Client(MAP_PORT, obfuscate=True,
                   prefix=struct.pack("<I", account_id))
        m.send(0x0072, struct.pack("<IIIIB", account_id, char_id,
                                   auth, 123456, sex))
        cmd, raw, seen = m.recv_until(0x0073)
        tick = struct.unpack_from("<I", raw, 2)[0]
        x, y, dir_ = unpack_pos(raw[6:9])
        print(f"    tick={tick} pos={x},{y} dir={dir_}")
        assert tick == 123456 and x == 50 and y == 50

        print("== map: load-end + tick echo")
        m.send(0x007d)
        m.send(0x007e, struct.pack("<I", 777))
        cmd, raw, seen = m.recv_until(0x007f)
        assert struct.unpack_from("<I", raw, 2)[0] == 777
        # 現代 spawn 族 0x09ff（packetver 20211103 門檻）+
        # 進圖技能清單 0x010f 一併收集
        spawns = [r for c_, r in seen if c_ == 0x09ff]
        skill_list = [r for c_, r in seen if c_ == 0x010f]
        enter_seen = list(seen)
        m.sock.settimeout(1)
        try:
            while True:
                cmd, raw = m.recv()
                enter_seen.append((cmd, raw))
                if cmd == 0x09ff:
                    spawns.append(raw)
                elif cmd == 0x010f:
                    skill_list.append(raw)
        except (socket.timeout, TimeoutError):
            pass
        m.sock.settimeout(5)
        # 進圖背包/裝備清單（現代族 0x0b09/0x0b0a，空背包）
        # + 所屬公會 0x016c（guild_id 0）
        bag_cmds = [c_ for c_, _ in enter_seen
                    if c_ in (0x0b09, 0x0b0a)]
        assert 0x0b09 in bag_cmds and 0x0b0a in bag_cmds, bag_cmds
        assert parse_bag(enter_seen) == {}, parse_bag(enter_seen)
        belongs = [r for c_, r in enter_seen if c_ == 0x016c]
        assert belongs and \
            struct.unpack_from("<I", belongs[-1], 2)[0] == 0
        print("    enter bag lists 0x0b09/0x0b0a empty, "
              "guild belong 0")
        poring = None
        for raw in spawns:
            assert len(raw) == 79, len(raw)
            otype = raw[2]
            eid, = struct.unpack_from("<I", raw, 3)
            cls, = struct.unpack_from("<H", raw, 21)
            px, py, _ = unpack_pos(raw[59:62])
            hp, = struct.unpack_from("<I", raw, 72)
            print(f"    spawn id={eid} type={otype} class={cls} "
                  f"pos={px},{py} hp={hp}")
            if cls == 1002 and eid != char_id:
                poring = (eid, px, py)
                assert otype == 1 and hp > 0
        assert poring, "Poring spawn (0x09ff class 1002) not seen"
        assert skill_list, "skill list 0x010f not seen on enter"
        skills = {}
        raw = skill_list[0]
        for off in range(4, len(raw), 37):
            sid, stype, lv, sp, rng = struct.unpack_from(
                "<HIHHH", raw, off)
            skills[sid] = (lv, sp, read_fixed(raw, off + 12, 24))
        print(f"    skills {skills}")
        assert skills[5][2] == "SM_BASH" and skills[5][1] == 8
        assert skills[28][2] == "AL_HEAL" and skills[28][1] == 13

        print("== map: move next to Poring (0x0085 -> 0x0086)")
        eid, px, py = poring
        dest = (px + 1, py)
        m.send(0x0085, pack_pos(*dest))
        cmd, raw, _ = m.recv_until(0x0086)
        moved_id, = struct.unpack_from("<I", raw, 2)
        sx, sy, dx, dy = (unpack_pos(raw[6:9])[:2] +
                          unpack_pos(raw[9:12])[:2])
        print(f"    moved id={moved_id} {sx},{sy}->{dx},{dy}")
        assert moved_id == char_id and (dx, dy) == dest

        print("== map: chat (0x008c -> 0x008d)")
        m.send(0x008c, b"Hero : hello ro\0", variable=True)
        cmd, raw, _ = m.recv_until(0x008d)
        text = raw[8:].split(b"\0")[0].decode()
        print(f"    chat: {text}")
        assert "hello ro" in text

        print("== map: attack Poring (0x0089 -> 0x008a)")
        for attempt in range(10):
            m.send(0x0089, struct.pack("<IB", eid, 0))
            try:
                cmd, raw, _ = m.recv_until(0x008a, limit=10)
                break
            except AssertionError:
                continue
        atk, tgt = struct.unpack_from("<II", raw, 2)
        dmg, = struct.unpack_from("<h", raw, 22)
        print(f"    act {atk}->{tgt} damage={dmg}")
        assert atk == char_id and tgt == eid and dmg > 0

        print("== map: reqname Poring (0x0094 -> 0x0095)")
        m.send(0x0094, struct.pack("<I", eid))
        cmd, raw, _ = m.recv_until(0x0095)
        assert struct.unpack_from("<I", raw, 2)[0] == eid
        npc_name = read_fixed(raw, 6, 24)
        print(f"    name={npc_name}")
        assert npc_name

        print("== map: cast AL_HEAL self (0x0113 -> 0x0114)")
        m.send(0x0113, struct.pack("<HHI", 1, 28, char_id))
        cmd, raw, _ = m.recv_until(0x0114)
        sid, heal = struct.unpack_from("<Hh", raw, 2)
        src, dst = struct.unpack_from("<II", raw, 6)
        print(f"    heal skill={sid} amount={heal} {src}->{dst}")
        assert sid == 28 and src == char_id and dst == char_id

        print("== map: cast invalid level (0x0113 -> 0x0110 cause 1)")
        m.send(0x0113, struct.pack("<HHI", 99, 5, eid))
        cmd, raw, _ = m.recv_until(0x0110)
        assert struct.unpack_from("<H", raw, 2)[0] == 5
        assert raw[10] == 0 and raw[11] == 1, raw.hex()

        print("== map: shop contact/dealtype/list (0x0090/00c4/00c5/00c6)")
        m.send(0x0090, struct.pack("<IB", 900001, 1))
        cmd, raw, _ = m.recv_until(0x00c4)
        assert struct.unpack_from("<I", raw, 2)[0] == 900001
        m.send(0x00c5, struct.pack("<IB", 900001, 0))
        cmd, raw, _ = m.recv_until(0x00c6)
        shop_items = {}
        for off in range(4, len(raw), 13):  # price/discount/type/id(I)
            price, dprice = struct.unpack_from("<II", raw, off)
            itype = raw[off + 8]
            item_id, = struct.unpack_from("<I", raw, off + 9)
            shop_items[item_id] = (price, dprice, itype)
        print(f"    shop items {shop_items}")
        assert shop_items[501] == (10, 10, 0), shop_items

        print("== map: purchase 501 (0x00c8 -> 0x00ca result 0)")
        m.send(0x00c8, struct.pack("<HI", 1, 501), variable=True)
        cmd, raw, _ = m.recv_until(0x00ca)
        assert raw[2] == 0, raw.hex()

        print("== map: sell list + sell back (0x00c5/00c7/00c9/00cb)")
        m.send(0x00c5, struct.pack("<IB", 900001, 1))
        cmd, raw, _ = m.recv_until(0x00c7)
        sell_items = []
        for off in range(4, len(raw), 10):  # index/price/discount
            idx, price, dprice = struct.unpack_from("<HII", raw, off)
            sell_items.append((idx, price, dprice))
        print(f"    sell items {sell_items}")
        assert sell_items and sell_items[0][0] == 2
        m.send(0x00c9, struct.pack("<HH", sell_items[0][0], 1),
               variable=True)
        cmd, raw, _ = m.recv_until(0x00cb)
        assert raw[2] == 0, raw.hex()

        print("== map: npc dialogue Guide (0x0090/00b4/00b5/00b9/"
              "00b7/00b8/00b6/0146)")
        m.send(0x0090, struct.pack("<IB", 910001, 1))
        mes, menu, closes = [], None, 0
        deadline = time.time() + 15
        while closes < 2:
            assert time.time() < deadline, "dialogue timeout"
            cmd, raw = m.recv()
            if cmd == 0x00b4:  # SAY: npc_id + text z
                assert struct.unpack_from("<I", raw, 4)[0] == 910001
                mes.append(raw[8:].split(b"\0")[0].decode())
            elif cmd == 0x00b5:  # WAIT -> next
                m.send(0x00b9, struct.pack("<I", 910001))
            elif cmd == 0x00b7:  # MENU: options ':'-joined
                menu = raw[8:].split(b"\0")[0].decode()
                options = [o for o in menu.split(":") if o]
                print(f"    menu {options}")
                m.send(0x00b8, struct.pack("<IB", 910001,
                                           len(options)))  # 再見
            elif cmd == 0x00b6:  # CLOSE prompt, then end notice
                closes += 1
                if closes == 1:
                    m.send(0x0146, struct.pack("<I", 910001))
            elif cmd in (0x09ff, 0x09fd, 0x09fe, 0x0086, 0x0080,
                         0x00b0, 0x008d, 0x008a, 0x00a1, 0x07f6):
                continue
            else:
                raise AssertionError(f"dialogue got 0x{cmd:04x}")
        print(f"    mes {mes}")
        assert mes and "嚮導" in mes[0] and menu and "再見" in menu

        print("== map: whisper self (0x0096 -> 0x0097/0x0098)")
        m.send(0x0096, s_fixed("Hero", 24) + "密語測試".encode()
               + b"\0", variable=True)
        cmd, raw, seen = m.recv_until(0x0098)
        assert raw[2] == 0, raw.hex()
        whispers = [r for c_, r in seen if c_ == 0x0097]
        assert whispers and read_fixed(whispers[0], 4, 24) == "Hero"
        assert "密語測試" in whispers[0][28:].decode(errors="replace")

        print("== map: emotion (0x00bf -> 0x00c0)")
        m.send(0x00bf, bytes([1]))
        cmd, raw, _ = m.recv_until(0x00c0)
        assert struct.unpack_from("<I", raw, 2)[0] == char_id
        assert raw[6] == 1

        print("== map: use item + wear/takeoff (0x00c8/00a7/01c8/"
              "00a9/00aa/00ab/00ac)")
        # 買紅色藥水 -> 背包 index 2 使用
        m.send(0x00c8, struct.pack("<HI", 1, 501), variable=True)
        cmd, raw, _ = m.recv_until(0x00ca)
        assert raw[2] == 0, raw.hex()
        m.send(0x00a7, struct.pack("<HI", 2, account_id))
        cmd, raw, _ = m.recv_until(0x01c8)
        idx, count, result = struct.unpack_from("<HHB", raw, 2)
        print(f"    use ack index={idx} count={count} result={result}")
        assert (idx, result) == (2, 1)
        # 買短劍 1101 -> index 2 穿上（location 2 右手）-> 卸下
        m.send(0x00c8, struct.pack("<HI", 1, 1101), variable=True)
        cmd, raw, _ = m.recv_until(0x00ca)
        assert raw[2] == 0, raw.hex()
        m.send(0x00a9, struct.pack("<HH", 2, 2))
        cmd, raw, _ = m.recv_until(0x00aa)
        idx, location, result = struct.unpack_from("<HHB", raw, 2)
        print(f"    wear ack index={idx} location={location} "
              f"result={result}")
        assert (idx, location, result) == (2, 2, 1)
        m.send(0x00ab, struct.pack("<H", 2))
        cmd, raw, _ = m.recv_until(0x00ac)
        idx, location, result = struct.unpack_from("<HHB", raw, 2)
        assert (idx, location, result) == (2, 2, 1)

        print("== map: party make/list/chat/exp/leave "
              "(0x00f9/00fa/00fb/0108/0109/0102/0100)")
        m.send(0x00f9, s_fixed("ro隊", 24))
        cmd, raw, seen = m.recv_until(0x00fa)
        assert raw[2] == 0, raw.hex()
        cmd, raw, seen = m.recv_until(0x00fb)
        assert read_fixed(raw, 4, 24) == "ro隊"
        member_id, = struct.unpack_from("<I", raw, 28)
        member_name = read_fixed(raw, 32, 24)
        print(f"    party member {member_id} {member_name}")
        assert member_id == char_id and member_name == "Hero"
        m.send(0x0108, b"Hero : party hi\0", variable=True)
        cmd, raw, _ = m.recv_until(0x0109)
        assert struct.unpack_from("<I", raw, 4)[0] == char_id
        assert "party hi" in raw[8:].decode(errors="replace")
        m.send(0x0102, struct.pack("<I", 1))
        cmd, raw, _ = m.recv_until(0x0101)
        assert struct.unpack_from("<I", raw, 2)[0] == 1
        m.send(0x0100)
        cmd, raw, _ = m.recv_until(0x00fb)
        assert read_fixed(raw, 4, 24) == ""  # 空列表 = 已離隊

        print("== map: bag list after buy (load-end 0x007d -> "
              "0x0b09/0x0b0a index sync)")
        m.send(0x00c8, struct.pack("<HI", 3, 501), variable=True)
        cmd, raw, _ = m.recv_until(0x00ca)
        assert raw[2] == 0, raw.hex()
        m.send(0x007d)
        cmd, raw, seen = m.recv_until(0x0b0a)
        bag = parse_bag(seen)
        print(f"    bag {bag}")
        assert bag[501][1] == 3 and bag[501][0] >= 2, bag
        assert bag[1101][0] >= 2 and bag[1101][0] != bag[501][0]
        idx501 = bag[501][0]

        print("== map: storage open/deposit/withdraw/close "
              "(@storage, 0x00a5/00a6/00f2/00f3/00f4/00f5/"
              "00f6/00f7/00f8)")
        m.send(0x008c, b"@storage\0", variable=True)
        cmd, raw, seen = m.recv_until(0x00f2)
        cur, maxc = struct.unpack_from("<HH", raw, 2)
        print(f"    storage cur={cur} max={maxc} "
              f"items={parse_storage(seen)}")
        assert (cur, maxc) == (0, 600)
        assert parse_storage(seen) == {}
        m.send(0x00f3, struct.pack("<HI", idx501, 2))
        cmd, raw, seen = m.recv_until(0x00f4)
        sidx, amount, item_id = struct.unpack_from("<HII", raw, 2)
        print(f"    deposit ack index={sidx} amount={amount} "
              f"item={item_id}")
        assert (sidx, amount, item_id) == (1, 2, 501)
        assert parse_storage(seen)[501] == (1, 2)
        cmd, raw, seen = m.recv_until(0x0b0a)
        assert parse_bag(seen)[501] == (idx501, 1), parse_bag(seen)
        m.send(0x00f5, struct.pack("<HI", 1, 1))
        cmd, raw, seen = m.recv_until(0x00f6)
        assert struct.unpack_from("<HI", raw, 2) == (1, 1)
        cmd, raw, seen = m.recv_until(0x0b0a)
        acks = [r for c_, r in seen if c_ == 0x00a0]
        assert acks and struct.unpack_from(
            "<HHI", acks[-1], 2) == (idx501, 1, 501), acks
        assert parse_storage(seen)[501] == (1, 1)
        assert parse_bag(seen)[501] == (idx501, 2)
        m.send(0x00f7)
        cmd, raw, _ = m.recv_until(0x00f8)
        assert len(raw) == 2

        print("== map: second client Mage enter (bag lists)")
        g, mage_account, mage_char, mage_seen = login_map(
            "mage", "secret", "Mage")
        assert parse_bag(mage_seen) == {}, parse_bag(mage_seen)
        print(f"    mage account={mage_account} char={mage_char}")

        print("== map: trade invite/accept/add/zeny/lock/exec "
              "(0x00e4-0x00f0)")
        m.send(0x00e4, struct.pack("<I", mage_char))
        cmd, raw, _ = g.recv_until(0x00e5)
        assert read_fixed(raw, 2, 24) == "Hero"
        g.send(0x00e6, bytes([3]))
        cmd, raw, _ = g.recv_until(0x00e7)
        assert raw[2] == 3, raw.hex()
        cmd, raw, _ = m.recv_until(0x00e7)
        assert raw[2] == 3, raw.hex()
        m.send(0x00e8, struct.pack("<HI", idx501, 1))
        cmd, raw, _ = m.recv_until(0x00ea)
        assert struct.unpack_from("<HB", raw, 2) == (idx501, 0)
        cmd, raw, _ = g.recv_until(0x00e9)
        amount, item_id = struct.unpack_from("<II", raw, 2)
        print(f"    mage sees add amount={amount} item={item_id}")
        assert (amount, item_id) == (1, 501)
        g.send(0x00e8, struct.pack("<HI", 0, 100))  # zeny
        cmd, raw, _ = g.recv_until(0x00ea)
        assert struct.unpack_from("<HB", raw, 2) == (0, 0)
        cmd, raw, _ = m.recv_until(0x00e9)
        amount, item_id = struct.unpack_from("<II", raw, 2)
        assert (amount, item_id) == (100, 0)
        m.send(0x00eb)
        cmd, raw, _ = m.recv_until(0x00ec)
        assert raw[2] == 0
        cmd, raw, _ = g.recv_until(0x00ec)
        assert raw[2] == 1
        g.send(0x00eb)
        cmd, raw, seen = g.recv_until(0x0b0a)
        execs = [r for c_, r in seen if c_ == 0x00f0]
        assert execs and execs[-1][2] == 0
        assert parse_bag(seen)[501][1] == 1, parse_bag(seen)
        cmd, raw, seen = m.recv_until(0x0b0a)
        execs = [r for c_, r in seen if c_ == 0x00f0]
        assert execs and execs[-1][2] == 0
        assert parse_bag(seen)[501] == (idx501, 1), parse_bag(seen)
        zeny_pars = [struct.unpack_from("<HI", r, 2)
                     for c_, r in seen if c_ == 0x00b0]
        assert any(v == 20 for v, _ in zeny_pars), zeny_pars
        print(f"    trade done, hero bag {parse_bag(seen)} "
              f"zeny pars {zeny_pars}")
        m.send(0x00ed)  # 最終確認 ack（已交換）
        cmd, raw, _ = m.recv_until(0x00f0)
        assert raw[2] == 0

        print("== map: trade cancel (0x00e4/00e6/00ee/00ef)")
        m.send(0x00e4, struct.pack("<I", mage_char))
        cmd, raw, _ = g.recv_until(0x00e5)
        g.send(0x00e6, bytes([3]))
        cmd, raw, _ = g.recv_until(0x00e7)
        cmd, raw, _ = m.recv_until(0x00e7)
        m.send(0x00ee)
        cmd, raw, seen = m.recv_until(0x0b0a)
        assert any(c_ == 0x00ef for c_, _ in seen)
        cmd, raw, seen = g.recv_until(0x0b0a)
        assert any(c_ == 0x00ef for c_, _ in seen)

        print("== map: vending open/board/list/buy/report/close "
              "(@vending, 0x012d/012f/0136/0a28/0131/0130/"
              "0133/0134/0135/0137/012e/0132)")
        m.send(0x008c, b"@vending\0", variable=True)
        cmd, raw, _ = m.recv_until(0x012d)
        assert struct.unpack_from("<H", raw, 2)[0] == 12, raw.hex()
        m.send(0x012f, s_fixed("便宜賣", 80) +
               struct.pack("<HHI", idx501, 1, 50), variable=True)
        cmd, raw, seen = m.recv_until(0x0a28)
        assert raw[2] == 0, raw.hex()
        my_lists = [r for c_, r in seen if c_ == 0x0136]
        assert my_lists, seen
        price, midx, mamount = struct.unpack_from(
            "<IHH", my_lists[-1], 8)
        mitem, = struct.unpack_from("<I", my_lists[-1], 17)
        print(f"    my list price={price} index={midx} "
              f"amount={mamount} item={mitem}")
        assert (price, midx, mamount, mitem) == (50, 2, 1, 501)
        cmd, raw, _ = g.recv_until(0x0131)
        assert struct.unpack_from("<I", raw, 2)[0] == char_id
        assert read_fixed(raw, 6, 80) == "便宜賣"
        g.send(0x0130, struct.pack("<I", char_id))
        cmd, raw, _ = g.recv_until(0x0133)
        owner, vender = struct.unpack_from("<II", raw, 4)
        price, amount, vidx = struct.unpack_from("<IHH", raw, 12)
        vitem, = struct.unpack_from("<I", raw, 21)
        print(f"    vend list owner={owner} price={price} "
              f"amount={amount} index={vidx} item={vitem}")
        assert (owner, vender) == (char_id, char_id)
        assert (price, amount, vidx, vitem) == (50, 1, 2, 501)
        g.send(0x0134, struct.pack("<IHH", char_id, 1, vidx),
               variable=True)
        cmd, raw, _ = g.recv_until(0x0135)
        assert struct.unpack_from("<HHB", raw, 2) == (vidx, 1, 0), \
            raw.hex()
        cmd, raw, _ = m.recv_until(0x0137)
        ridx, ramount, buyer = struct.unpack_from("<HHI", raw, 2)
        rzeny, = struct.unpack_from("<I", raw, 14)
        print(f"    sale report index={ridx} amount={ramount} "
              f"buyer={buyer} zeny={rzeny}")
        assert (ridx, ramount, buyer, rzeny) == \
            (2, 1, mage_char, 50)
        cmd, raw, seen = g.recv_until(0x0b0a)
        assert parse_bag(seen)[501][1] == 2, parse_bag(seen)
        m.send(0x012e)
        cmd, raw, _ = g.recv_until(0x0132)
        assert struct.unpack_from("<I", raw, 2)[0] == char_id
        cmd, raw, seen = m.recv_until(0x0b0a)  # 收攤同步排空

        print("== map: rodex check/openwrite/attach/send/list/"
              "read/claim/delete/return (0x09e7-0x09f6/"
              "0a04-0a51/0ac0-0ac2/0a6e/0b3f/0b63/0b97/0b98)")
        g.send(0x007d)  # load-end 重送背包，取 501 index
        cmd, raw, seen = g.recv_until(0x0b0a)
        mage_idx501, mage_cnt501 = parse_bag(seen)[501]
        assert mage_cnt501 == 2, parse_bag(seen)
        g.send(0x0b97, s_fixed("Hero", 24) + b"\x00")
        cmd, raw, _ = g.recv_until(0x0a51)
        assert struct.unpack_from("<i", raw, 2)[0] == char_id
        assert read_fixed(raw, 10, 24) == "Hero"
        g.send(0x0a08, s_fixed("Hero", 24))
        cmd, raw, _ = g.recv_until(0x0a12)
        assert read_fixed(raw, 2, 24) == "Hero" and raw[26] == 1
        g.send(0x0a04, struct.pack("<hh", mage_idx501, 1))
        cmd, raw, _ = g.recv_until(0x0b3f)
        assert raw[2] == 0, raw.hex()
        assert struct.unpack_from("<I", raw, 7)[0] == 501
        g.send(0x0a06, struct.pack("<hH", mage_idx501, 1))
        cmd, raw, _ = g.recv_until(0x0a07)
        assert raw[2] == 1, raw.hex()
        g.send(0x0a04, struct.pack("<hh", mage_idx501, 1))
        cmd, raw, _ = g.recv_until(0x0b3f)
        assert raw[2] == 0, raw.hex()
        title = "rodex信".encode()
        body = "附件查收".encode()
        g.send(0x0a6e, s_fixed("Hero", 24) +
               s_fixed("Mage", 24) +
               struct.pack("<q h h i", 50, len(title) + 1,
                           len(body) + 1, char_id) +
               title + b"\0" + body + b"\0", variable=True)
        cmd, raw, _ = g.recv_until(0x09ed)
        assert raw[2] == 0, raw.hex()
        cmd, raw, seen = g.recv_until(0x0b0a)
        assert parse_bag(seen)[501][1] == 1, parse_bag(seen)
        # 未開寫信視窗寄信拒絕（result 1）
        g.send(0x0a6e, s_fixed("Hero", 24) +
               s_fixed("Mage", 24) +
               struct.pack("<q h h i", 0, 2, 2, char_id) +
               b"x\0y\0", variable=True)
        cmd, raw, _ = g.recv_until(0x09ed)
        assert raw[2] == 1, raw.hex()
        cmd, raw, _ = m.recv_until(0x09e7)
        assert raw[2] == 1, raw.hex()
        m.send(0x0ac0, struct.pack("<qqq", 0, 0, 0))
        cmd, raw, _ = m.recv_until(0x0ac2)
        assert raw[4] == 1 and raw[5] == 0, raw.hex()
        mail_id, = struct.unpack_from("<q", raw, 6)
        assert raw[14] == 0 and raw[15] == 6, raw.hex()
        assert read_fixed(raw, 16, 24) == "Mage"
        title_len, = struct.unpack_from("<h", raw, 44)
        assert raw[46:46 + title_len - 1] == title, (title_len, raw.hex())
        print(f"    rodex mail id={mail_id} title_len={title_len}")
        m.send(0x09ea, bytes([0]) + struct.pack("<q", mail_id))
        cmd, raw, _ = m.recv_until(0x0b63)
        assert raw[4] == 0
        assert struct.unpack_from("<q", raw, 5)[0] == mail_id
        text_len, = struct.unpack_from("<h", raw, 13)
        assert struct.unpack_from("<q", raw, 15)[0] == 50
        assert raw[23] == 1  # item_cnt
        assert raw[24:24 + text_len - 1] == body
        item_off = 24 + text_len
        icount, iitem = struct.unpack_from("<hI", raw, item_off)
        assert (icount, iitem) == (1, 501), raw.hex()
        m.send(0x09f1, struct.pack("<qB", mail_id, 0))
        cmd, raw, _ = m.recv_until(0x09f2)
        assert struct.unpack_from("<q", raw, 2)[0] == mail_id
        assert raw[11] == 0, raw.hex()
        cmd, raw, _ = m.recv_until(0x0ac2)  # 領後清單同步
        assert raw[15] == 4, raw.hex()  # 只剩物品附件
        m.send(0x09f3, struct.pack("<qB", mail_id, 0))
        cmd, raw, _ = m.recv_until(0x09f4)
        assert raw[11] == 0, raw.hex()
        cmd, raw, seen = m.recv_until(0x0b0a)
        assert parse_bag(seen)[501][1] == 1, parse_bag(seen)
        cmd, raw, _ = m.recv_until(0x0ac2)
        assert raw[15] == 0, raw.hex()  # 附件全領
        m.send(0x09f5, bytes([0]) + struct.pack("<q", mail_id))
        cmd, raw, _ = m.recv_until(0x09f6)
        assert struct.unpack_from("<q", raw, 3)[0] == mail_id
        cmd, raw, _ = m.recv_until(0x09e7)
        assert raw[2] == 0, raw.hex()
        # 退信：Hero 寄純文字給 Mage，Mage 退回（opentype 2）
        m.send(0x0a08, s_fixed("Mage", 24))
        cmd, raw, _ = m.recv_until(0x0a12)
        assert raw[26] == 1
        title2 = "退回測試".encode()
        m.send(0x0a6e, s_fixed("Mage", 24) +
               s_fixed("Hero", 24) +
               struct.pack("<q h h i", 0, len(title2) + 1,
                           2, mage_char) +
               title2 + b"\0x\0", variable=True)
        cmd, raw, _ = m.recv_until(0x09ed)
        assert raw[2] == 0, raw.hex()
        cmd, raw, seen = m.recv_until(0x0b0a)  # 寄後同步排空
        cmd, raw, _ = g.recv_until(0x09e7)
        assert raw[2] == 1
        g.send(0x0ac0, struct.pack("<qqq", 0, 0, 0))
        cmd, raw, _ = g.recv_until(0x0ac2)
        mail2_id, = struct.unpack_from("<q", raw, 6)
        g.send(0x0b98, struct.pack("<I", mail2_id))
        cmd, raw, _ = g.recv_until(0x0ac2)  # 退後清單（空）
        assert len(raw) == 5, raw.hex()
        cmd, raw, _ = m.recv_until(0x09e7)
        assert raw[2] == 1
        m.send(0x0ac0, struct.pack("<qqq", 0, 0, 0))
        cmd, raw, _ = m.recv_until(0x0ac2)
        assert raw[5] == 2, raw.hex()  # 退回信 opentype
        ret_id, = struct.unpack_from("<q", raw, 6)
        m.send(0x09f5, bytes([2]) + struct.pack("<q", ret_id))
        cmd, raw, _ = m.recv_until(0x09f6)
        assert struct.unpack_from("<q", raw, 3)[0] == ret_id
        cmd, raw, _ = m.recv_until(0x09e7)
        assert raw[2] == 0


        print("== map: auction classic open/setitem/register/"
              "search/bid/close/buyout/cancel (@auction, "
              "0x024b-0x025f)")
        m.send(0x008c, b"@item 909 1\0", variable=True)
        cmd, raw, _ = m.recv_until(0x008d)
        assert "獲得" in raw[8:].decode(errors="replace")
        m.send(0x007d)
        cmd, raw, seen = m.recv_until(0x0b0a)
        idx909, cnt909 = parse_bag(seen)[909]
        m.send(0x008c, b"@auction\0", variable=True)
        cmd, raw, _ = m.recv_until(0x025f)
        assert struct.unpack_from("<I", raw, 2)[0] == 0
        m.send(0x024c, struct.pack("<HI", idx909, 1))
        cmd, raw, _ = m.recv_until(0x0256)
        assert struct.unpack_from("<HB", raw, 2) == (idx909, 0)
        m.send(0x024d, struct.pack("<IIH", 100, 1000, 1))
        cmd, raw, _ = m.recv_until(0x0250)
        assert raw[2] == 1, raw.hex()  # 上架確認
        cmd, raw, seen = m.recv_until(0x0b0a)
        assert 909 not in parse_bag(seen) or \
            parse_bag(seen)[909][1] == cnt909 - 1
        g.send(0x0251, struct.pack("<HI", 4, 0) +
               s_fixed("Jellopy", 24) + struct.pack("<H", 1))
        cmd, raw, _ = g.recv_until(0x0252)
        pages, count = struct.unpack_from("<II", raw, 4)
        assert (pages, count) == (1, 1), raw.hex()
        assert len(raw) == 12 + 83, len(raw)
        auction_id, = struct.unpack_from("<I", raw, 12)
        assert read_fixed(raw, 16, 24) == "Hero"
        assert struct.unpack_from("<H", raw, 40)[0] == 909
        now_price, max_price = struct.unpack_from("<II", raw, 59)
        assert (now_price, max_price) == (100, 1000)
        assert read_fixed(raw, 67, 24) == ""
        print(f"    auction id={auction_id} now={now_price} "
              f"max={max_price}")
        g.send(0x025c, struct.pack("<H", 0))  # 我的刊登（空）
        cmd, raw, _ = g.recv_until(0x0252)
        assert struct.unpack_from("<II", raw, 4) == (1, 0)
        g.send(0x024f, struct.pack("<II", auction_id, 200))
        cmd, raw, _ = g.recv_until(0x0250)
        assert raw[2] == 1, raw.hex()  # 出價成功
        g.send(0x024f, struct.pack("<II", auction_id, 150))
        cmd, raw, _ = g.recv_until(0x0250)
        assert raw[2] == 0, raw.hex()  # 低於門檻拒絕
        m.send(0x025c, struct.pack("<H", 0))  # 我的刊登
        cmd, raw, _ = m.recv_until(0x0252)
        assert struct.unpack_from("<II", raw, 4) == (1, 1)
        assert struct.unpack_from("<I", raw, 59)[0] == 200
        assert read_fixed(raw, 67, 24) == "Mage"
        m.send(0x024e, struct.pack("<I", auction_id))
        cmd, raw, _ = m.recv_until(0x0250)
        assert raw[2] == 3, raw.hex()  # 已有出價不可取消
        m.send(0x025d, struct.pack("<I", auction_id))
        cmd, raw, _ = m.recv_until(0x025e)
        assert len(raw) == 4
        assert struct.unpack_from("<H", raw, 2)[0] == 0
        cmd, raw, _ = m.recv_until(0x0252)  # 結標後清單刷新
        assert struct.unpack_from("<II", raw, 4) == (1, 0)
        cmd, raw, _ = g.recv_until(0x0250)
        assert raw[2] == 6, raw.hex()  # 得標通知
        g.send(0x007d)
        cmd, raw, seen = g.recv_until(0x0b0a)
        assert parse_bag(seen)[909][1] >= 1, parse_bag(seen)
        # 一口價成交：出價達 max 立即得標（result 1 後 6）
        m.send(0x008c, b"@item 909 1\0", variable=True)
        cmd, raw, _ = m.recv_until(0x008d)
        m.send(0x007d)
        cmd, raw, seen = m.recv_until(0x0b0a)
        idx909 = parse_bag(seen)[909][0]
        m.send(0x024c, struct.pack("<HI", idx909, 1))
        cmd, raw, _ = m.recv_until(0x0256)
        assert raw[4] == 0, raw.hex()
        m.send(0x024d, struct.pack("<IIH", 100, 200, 1))
        cmd, raw, _ = m.recv_until(0x0250)
        assert raw[2] == 1, raw.hex()
        cmd, raw, seen = m.recv_until(0x0b0a)
        g.send(0x0251, struct.pack("<HI", 5, 200) +
               s_fixed("", 24) + struct.pack("<H", 1))
        cmd, raw, _ = g.recv_until(0x0252)
        assert struct.unpack_from("<II", raw, 4) == (1, 1)
        auction2_id, = struct.unpack_from("<I", raw, 12)
        g.send(0x024f, struct.pack("<II", auction2_id, 200))
        cmd, raw, _ = g.recv_until(0x0250)
        assert raw[2] == 1, raw.hex()
        cmd, raw, _ = g.recv_until(0x0250)
        assert raw[2] == 6, raw.hex()  # 一口價得標
        # 取消刊登成功（無出價，result 2，物品退回）
        m.send(0x008c, b"@item 909 1\0", variable=True)
        cmd, raw, _ = m.recv_until(0x008d)
        m.send(0x007d)
        cmd, raw, seen = m.recv_until(0x0b0a)
        idx909, cnt909 = parse_bag(seen)[909]
        m.send(0x024c, struct.pack("<HI", idx909, 1))
        cmd, raw, _ = m.recv_until(0x0256)
        assert raw[4] == 0, raw.hex()
        m.send(0x024d, struct.pack("<IIH", 100, 1000, 1))
        cmd, raw, _ = m.recv_until(0x0250)
        assert raw[2] == 1, raw.hex()
        cmd, raw, seen = m.recv_until(0x0b0a)
        m.send(0x025c, struct.pack("<H", 0))
        cmd, raw, _ = m.recv_until(0x0252)
        auction3_id, = struct.unpack_from("<I", raw, 12)
        m.send(0x024e, struct.pack("<I", auction3_id))
        cmd, raw, _ = m.recv_until(0x0250)
        assert raw[2] == 2, raw.hex()  # 已取消
        cmd, raw, seen = m.recv_until(0x0b0a)
        assert parse_bag(seen)[909][1] == cnt909, parse_bag(seen)

        print("== map: pet capture/hatch/menu/feed/rename/"
              "performance/act/config/evolution/return "
              "(0x019e-0x01aa/0x02d8/0x09fb)")
        # 先傳送到安全點（避免追打的怪把寵物打到逃跑，
        # 本骨架寵物可被攻擊形狀）並排空傳送封包
        m.send(0x008c, b"@warp prontera 10 10\0", variable=True)
        cmd, raw, _ = m.recv_until(0x0091)
        m.send(0x008c, b"@heal\0", variable=True)
        m.sock.settimeout(1)
        try:
            while True:
                m.recv()
        except (socket.timeout, TimeoutError):
            pass
        m.sock.settimeout(5)
        # 捕捉入口：馴服道具使用 -> 開始捕捉 -> 選目標輪盤
        # （成功率擲骰，結果 0/1 皆合法；蛋孵化走確定流程）
        m.send(0x008c, b"@item 619 1\0", variable=True)
        cmd, raw, _ = m.recv_until(0x008d)
        m.send(0x007d)
        cmd, raw, seen = m.recv_until(0x0b0a)
        idx619 = parse_bag(seen)[619][0]
        m.send(0x00a7, struct.pack("<HI", idx619, account_id))
        cmd, raw, _ = m.recv_until(0x019e)
        assert len(raw) == 2
        m.send(0x019f, struct.pack("<I", eid))
        cmd, raw, _ = m.recv_until(0x01a0)
        assert raw[2] in (0, 1), raw.hex()
        print(f"    capture roulette result={raw[2]}")
        # 孵化：蛋+孵化器+食物入包，孵化器使用 -> 蛋清單
        for item_id, amount in ((9001, 1), (643, 1), (531, 2)):
            m.send(0x008c,
                   f"@item {item_id} {amount}\0".encode(),
                   variable=True)
            cmd, raw, _ = m.recv_until(0x008d)
        m.send(0x007d)
        cmd, raw, seen = m.recv_until(0x0b0a)
        bag = parse_bag(seen)
        idx643, idx9001 = bag[643][0], bag[9001][0]
        m.send(0x00a7, struct.pack("<HI", idx643, account_id))
        cmd, raw, _ = m.recv_until(0x01a6)
        egg_indexes = [struct.unpack_from("<H", raw, off)[0]
                       for off in range(4, len(raw), 2)]
        assert idx9001 in egg_indexes, (egg_indexes, idx9001)
        m.send(0x01a7, struct.pack("<H", idx9001))
        cmd, raw, seen = m.recv_until(0x01a2)
        states = [r for c_, r in seen if c_ == 0x01a4]
        assert states and states[0][2] == 6  # 更新蛋
        assert states[-1][2] == 0  # init
        pet_eid, = struct.unpack_from("<I", states[-1], 3)
        assert pet_eid > 0
        assert read_fixed(raw, 2, 24) == "波利"
        assert raw[26] == 0  # renamed
        level, fullness, relation, accessory, job = \
            struct.unpack_from("<hhhhh", raw, 27)
        assert (level, fullness, relation, accessory, job) == \
            (1, 100, 250, 0, 1002), raw.hex()
        print(f"    hatched pet entity={pet_eid} "
              f"intimacy={relation}")
        cmd, raw, seen = m.recv_until(0x02d9)
        assert struct.unpack_from("<II", raw, 2) == (2, 0)
        cmd, raw, seen = m.recv_until(0x0b0a)
        assert 9001 not in parse_bag(seen) or \
            parse_bag(seen)[9001][1] == bag[9001][1] - 1
        # 選單資訊/餵食（親密度 250->270、飢餓/親密度推送）
        m.send(0x01a1, bytes([0]))
        cmd, raw, _ = m.recv_until(0x01a2)
        assert struct.unpack_from("<h", raw, 31)[0] == 250
        m.send(0x01a1, bytes([1]))
        cmd, raw, seen = m.recv_until(0x01a3)
        assert raw[2] == 1, raw.hex()  # 餵食成功
        assert struct.unpack_from("<I", raw, 3)[0] == 531
        pushes = [(r[2], struct.unpack_from("<i", r, 7)[0])
                  for c_, r in seen if c_ == 0x01a4]
        assert (2, 100) in pushes and (1, 270) in pushes, pushes
        cmd, raw, seen = m.recv_until(0x0b0a)
        assert parse_bag(seen)[531][1] == 1
        # 改名一次成功、第二次拒絕（資訊重送名不變）
        m.send(0x01a5, s_fixed("小波", 24))
        cmd, raw, _ = m.recv_until(0x01a2)
        assert read_fixed(raw, 2, 24) == "小波"
        assert raw[26] == 1  # renamed
        m.send(0x01a5, s_fixed("再改", 24))
        cmd, raw, seen = m.recv_until(0x01a2)
        assert read_fixed(raw, 2, 24) == "小波"
        # 表演（親密度 270 上限 1）+ 表情廣播 + 脫配件
        m.send(0x01a1, bytes([2]))
        cmd, raw, _ = m.recv_until(0x01a4, limit=1000)
        assert raw[2] == 4
        assert struct.unpack_from("<I", raw, 3)[0] == pet_eid
        assert struct.unpack_from("<i", raw, 7)[0] == 1
        m.send(0x01a9, struct.pack("<I", 42))
        cmd, raw, _ = m.recv_until(0x01aa, limit=1000)
        assert struct.unpack_from("<II", raw, 2) == (pet_eid, 42)
        m.send(0x01a1, bytes([4]))
        cmd, raw, _ = m.recv_until(0x01a4)
        assert raw[2] == 3
        assert struct.unpack_from("<i", raw, 7)[0] == 0
        # 自動餵食設定 ack（type 2）
        m.send(0x02d8, struct.pack("<II", 2, 1))
        cmd, raw, _ = m.recv_until(0x02d9)
        assert struct.unpack_from("<II", raw, 2) == (2, 1)
        m.send(0x02d8, struct.pack("<II", 2, 0))
        cmd, raw, _ = m.recv_until(0x02d9)
        assert struct.unpack_from("<II", raw, 2) == (2, 0)
        # 進化：無配方 result 3
        m.send(0x09fb, struct.pack("<Ihh", 9001, 2, 1),
               variable=True)
        cmd, raw, _ = m.recv_until(0x09fc)
        assert struct.unpack_from("<I", raw, 2)[0] == 3
        # 收回蛋：更新蛋推送 + 蛋回背包
        m.send(0x01a1, bytes([3]))
        cmd, raw, seen = m.recv_until(0x0b0a)
        states = [r for c_, r in seen if c_ == 0x01a4]
        assert states and states[-1][2] == 6, seen
        assert parse_bag(seen)[9001][1] >= 1

        print("== map: guild create/invite/join/info/members/"
              "notice/chat/leave (0x0165-0x017f/0x01b6/0x0154)")
        m.send(0x008c, b"@item 714 1\0", variable=True)
        cmd, raw, _ = m.recv_until(0x008d)
        assert "獲得" in raw[8:].decode(errors="replace")
        m.send(0x0165, struct.pack("<I", char_id) +
               s_fixed("ro公會", 24))
        cmd, raw, seen = m.recv_until(0x01b6)
        results = [r for c_, r in seen if c_ == 0x0167]
        assert results and results[-1][2] == 0, seen
        belongs = [r for c_, r in seen if c_ == 0x016c]
        guild_id, = struct.unpack_from("<I", belongs[-1], 2)
        assert guild_id > 0 and belongs[-1][14] == 1  # is_master
        assert read_fixed(belongs[-1], 19, 24) == "ro公會"
        assert struct.unpack_from("<I", raw, 2)[0] == guild_id
        assert struct.unpack_from("<I", raw, 10)[0] == 1  # members
        assert read_fixed(raw, 46, 24) == "ro公會"
        assert read_fixed(raw, 70, 24) == "Hero"
        print(f"    guild id={guild_id}")
        cmd, raw, seen = m.recv_until(0x0b0a)  # 材料消耗同步
        assert 714 not in parse_bag(seen), parse_bag(seen)
        m.send(0x0168, struct.pack("<III", mage_account,
                                   mage_char, guild_id))
        cmd, raw, _ = m.recv_until(0x0169)
        assert raw[2] == 0, raw.hex()
        cmd, raw, _ = g.recv_until(0x016a)
        assert struct.unpack_from("<I", raw, 2)[0] == guild_id
        assert read_fixed(raw, 6, 24) == "ro公會"
        g.send(0x016b, struct.pack("<II", guild_id, 1))
        cmd, raw, seen = g.recv_until(0x0154)
        member_names = [read_fixed(raw, off + 30, 24)
                        for off in range(4, len(raw), 54)]
        print(f"    guild members {member_names}")
        assert sorted(member_names) == ["Hero", "Mage"]
        cmd, raw, _ = m.recv_until(0x016d)
        assert struct.unpack_from("<II", raw, 6) == (mage_char, 1)
        m.send(0x014d, struct.pack("<I", 1))
        cmd, raw, _ = m.recv_until(0x0154)
        member_names = [read_fixed(raw, off + 30, 24)
                        for off in range(4, len(raw), 54)]
        assert sorted(member_names) == ["Hero", "Mage"]
        m.send(0x014d, struct.pack("<I", 0))
        cmd, raw, _ = m.recv_until(0x01b6)
        assert struct.unpack_from("<I", raw, 10)[0] == 2
        g.send(0x017e, b"Mage : guild hi\0", variable=True)
        cmd, raw, _ = g.recv_until(0x017f)
        assert "guild hi" in raw[4:].decode(errors="replace")
        cmd, raw, _ = m.recv_until(0x017f)
        assert "guild hi" in raw[4:].decode(errors="replace")
        m.send(0x016e, struct.pack("<I", guild_id) +
               s_fixed("公告", 60) + s_fixed("歡迎加入", 120))
        cmd, raw, _ = m.recv_until(0x016f)
        assert read_fixed(raw, 62, 120) == "歡迎加入"
        cmd, raw, _ = g.recv_until(0x016f)
        assert read_fixed(raw, 62, 120) == "歡迎加入"
        print("== map: WoE announce/occupy/castle list/"
              "investment/teleport (0x009a/0x0b27-0x0b2e/0x099b)")
        for cmd_text in (b"@battle woe_structure_hp_pct 1\0",
                         b"@battle woe_emperium_guard 0\0",
                         b"@woe reset 1\0", b"@zeny 200000\0"):
            m.send(0x008c, cmd_text, variable=True)
            m.recv_until(0x008d)
        m.send(0x008c, b"@woe start\0", variable=True)
        cmd, raw, _ = m.recv_until(0x009a)
        assert raw[4:].startswith(b"ssss"), raw
        assert "城戰" in raw[4:].decode(errors="replace")
        m.send(0x008c, b"@warp prtg_cas01 50 26\0",
               variable=True)
        cmd, raw, seen = m.recv_until(0x0091)
        assert read_fixed(raw, 2, 16) == "prtg_cas01.gat", raw
        # warp 後 spawn/地圖屬性在 0x0091 之後送，續收一小段
        m.sock.settimeout(1)
        try:
            while True:
                seen.append(m.recv())
        except (socket.timeout, TimeoutError):
            pass
        m.sock.settimeout(5)
        props = [r for c_, r in seen if c_ == 0x099b]
        assert props and \
            struct.unpack_from("<I", props[-1], 4)[0] == 6, seen
        emperium = None
        for c_, r in seen:
            if c_ in (0x09ff, 0x09fd) and len(r) == 79:
                eid, = struct.unpack_from("<I", r, 3)
                if unpack_pos(r[59:62])[:2] == (50, 25):
                    emperium = eid
        assert emperium, [hex(c_) for c_, _ in seen]
        occupied = None
        for _ in range(30):
            m.send(0x0089, struct.pack("<IB", emperium, 0))
            try:
                cmd, raw, seen = m.recv_until(0x009a, limit=10)
                occupied = raw
                break
            except AssertionError:
                continue
        assert occupied and occupied[4:].startswith(b"ssss")
        assert "佔領" in occupied[4:].decode(errors="replace")
        # 公會資訊推送城堡清單（client_id 1）
        m.send(0x014d, struct.pack("<I", 0))
        cmd, raw, seen = m.recv_until(0x0b27)
        assert list(raw[4:]) == [1], raw.hex()
        # 投資資訊查詢 + @woe invest 後推送新經濟值
        m.send(0x0b2c, bytes([1]))
        cmd, raw, _ = m.recv_until(0x0b2d)
        assert raw[2] == 1
        assert struct.unpack_from("<ii", raw, 3) == (0, 0)
        m.send(0x008c, b"@woe invest econ\0", variable=True)
        cmd, raw, _ = m.recv_until(0x0b2d)
        assert struct.unpack_from("<ii", raw, 3) == (1, 0), raw.hex()
        # 結束城戰公告 -> 回城 -> 傳送回城堡（費用 100）
        m.send(0x008c, b"@woe stop\0", variable=True)
        cmd, raw, _ = m.recv_until(0x009a)
        assert "結束" in raw[4:].decode(errors="replace")
        m.send(0x008c, b"@warp prontera 50 50\0", variable=True)
        m.recv_until(0x0091)
        m.send(0x0b28, bytes([1]))
        cmd, raw, seen = m.recv_until(0x0091)
        acks = [r for c_, r in seen if c_ == 0x0b2e]
        assert acks and struct.unpack_from("<h", acks[-1], 2)[0] == 0
        assert read_fixed(raw, 2, 16) == "prtg_cas01.gat"
        # 已在城堡地圖再傳送 -> result 2
        m.send(0x0b28, bytes([1]))
        cmd, raw, _ = m.recv_until(0x0b2e)
        assert struct.unpack_from("<h", raw, 2)[0] == 2
        # 費用拉高 -> zeny 不足 result 1，之後還原
        m.send(0x008c, b"@warp prontera 50 50\0", variable=True)
        m.recv_until(0x0091)
        m.send(0x008c, b"@battle woe_warp_cost 999999999\0",
               variable=True)
        m.recv_until(0x008d)
        m.send(0x0b28, bytes([1]))
        cmd, raw, _ = m.recv_until(0x0b2e)
        assert struct.unpack_from("<h", raw, 2)[0] == 1
        m.send(0x008c, b"@battle woe_warp_cost 100\0",
               variable=True)
        m.recv_until(0x008d)
        m.send(0x008c, b"@battle woe_structure_hp_pct 100\0",
               variable=True)
        m.recv_until(0x008d)
        m.send(0x008c, b"@battle woe_emperium_guard 1\0",
               variable=True)
        m.recv_until(0x008d)

        g.send(0x0172, struct.pack("<II", guild_id, mage_char))
        cmd, raw, _ = g.recv_until(0x0173)
        assert raw[2] == 0, raw.hex()
        cmd, raw, _ = g.recv_until(0x016c)
        assert struct.unpack_from("<I", raw, 2)[0] == 0
        cmd, raw, _ = m.recv_until(0x016d)
        assert struct.unpack_from("<II", raw, 6) == (mage_char, 0)
        g.send(0x018a)
        cmd, raw, _ = g.recv_until(0x018b)
        assert struct.unpack_from("<H", raw, 2)[0] == 0
        g.close()

        print("== map: restart ack while alive (0x00b2 -> 0x00b3)")
        m.send(0x00b2, bytes([0]))
        cmd, raw, _ = m.recv_until(0x00b3)
        assert raw[2] == 0

        print("== map: quit (0x018a -> 0x018b)")
        m.send(0x018a)
        cmd, raw, _ = m.recv_until(0x018b)
        assert struct.unpack_from("<H", raw, 2)[0] == 0
        m.close()
        print("RO CLIENT E2E PASSED")
    finally:
        proc.terminate()
        try:
            out, _ = proc.communicate(timeout=5)
        except subprocess.TimeoutExpired:
            proc.kill()
            out, _ = proc.communicate()
        print("--- driver output (tail) ---")
        print("\n".join(out.splitlines()[-200:]))
        for path, backup in backups.items():
            if os.path.exists(path):
                os.remove(path)
            shutil.move(backup, path)


if __name__ == "__main__":
    main()
