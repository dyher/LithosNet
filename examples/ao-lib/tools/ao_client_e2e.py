#!/usr/bin/env python3
# AO 模擬 client e2e：照 ../封包表.md 框架公式獨立實作，
# 登入(Login:11031) → 伺服器列表 → Game:2000 握手/再驗 →
# 角色列表 → 選角 → 載入(210/211/分頁) → cmd44 進圖 AOI →
# cmd50 聊天/移動廣播（雙 client）。用法：
#   python3 tools/ao_client_e2e.py [login_port] [game_port]
import socket
import struct
import sys
import time

LOGIN_PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 11031
GAME_PORT = int(sys.argv[2]) if len(sys.argv) > 2 else 2000


def encode(key: bytes, cmd: int, body: bytes = b"", seed: int = 0x5A) -> bytes:
    plain = struct.pack("<I", cmd) + body
    enc = bytes(((~b) + key[i % len(key)] + seed) & 0xFF
                for i, b in enumerate(plain))
    return struct.pack("<HBB", (~len(plain)) & 0xFFFF, (~seed) & 0xFF, 0) + enc


class Conn:
    def __init__(self, port: int, key: bytes):
        self.sock = socket.create_connection(("127.0.0.1", port), timeout=5)
        self.key = key
        self.buf = b""

    def send(self, cmd: int, body: bytes = b""):
        self.sock.sendall(encode(self.key, cmd, body))

    def recv(self):
        while len(self.buf) < 4:
            chunk = self.sock.recv(4096)
            if not chunk:
                raise ConnectionError("closed by server")
            self.buf += chunk
        raw_len, raw_seed, _pad = struct.unpack("<HBB", self.buf[:4])
        plen = (~raw_len) & 0xFFFF
        seed = (~raw_seed) & 0xFF
        while len(self.buf) < 4 + plen:
            chunk = self.sock.recv(4096)
            if not chunk:
                raise ConnectionError("closed by server")
            self.buf += chunk
        enc = self.buf[4:4 + plen]
        self.buf = self.buf[4 + plen:]
        plain = bytes((~((b - self.key[i % len(self.key)] - seed) & 0xFF)) & 0xFF
                      for i, b in enumerate(enc))
        cmd = struct.unpack("<I", plain[:4])[0]
        return cmd, plain[4:]

    def expect(self, want_cmd: int, what: str):
        cmd, body = self.recv()
        assert cmd == want_cmd, f"{what}: want cmd{want_cmd} got cmd{cmd} {body.hex()}"
        print(f"  ok {what}: cmd{cmd} body={len(body)}B")
        return body

    def close(self):
        self.sock.close()


def fixed(s: str, n: int) -> bytes:
    b = s.encode()
    return b[:n].ljust(n, b"\0")


# cmd51 內層 record 長度（含 opcode）：定長表 + 變長 220
INNER_LEN = {210: 196, 211: 136, 212: 60, 213: 32, 214: 52,
             215: None, 221: None, 222: None, 223: 12, 224: 8, 232: 16,
             236: 20, 244: 8, 245: 16, 246: None, 249: 8,
             251: 8, 254: None, 265: None, 266: None,
             280: 32, 281: None, 290: 4, 291: None, 292: None,
             303: 20, 304: None, 320: 4}


def parse_inner(body: bytes):
    """cmd51 body -> [(op, payload)]，依封包表第 9 節形狀。"""
    recs, off = [], 0
    while off + 4 <= len(body):
        op = struct.unpack("<I", body[off:off + 4])[0]
        if op == 220:  # 聊天 24+len payload
            tlen = struct.unpack("<H", body[off + 4 + 22:off + 4 + 24])[0]
            total = 4 + 24 + tlen
        elif op in (215, 221, 222, 246, 254, 281):
            count = struct.unpack("<I", body[off + 4:off + 8])[0]
            total = 8 + count * {215: 2, 221: 8, 222: 12,
                                 246: 8, 254: 8, 281: 2}[op]
        elif op in (265, 266):
            count = struct.unpack("<H", body[off + 4:off + 6])[0]
            total = 8 + count * 12
        elif op in (291, 292):  # 商店清單 count + n×20B
            count = struct.unpack("<H", body[off + 4:off + 6])[0]
            total = 8 + count * 20
        elif op == 304:  # NPC 對話 12+len
            tlen = struct.unpack("<H", body[off + 10:off + 12])[0]
            total = 12 + tlen
        else:
            total = INNER_LEN[op]
        recs.append((op, body[off + 4:off + total]))
        off += total
    assert off == len(body), (off, len(body))
    return recs


def inner(op: int, body: bytes = b"") -> bytes:
    return struct.pack("<I", op) + body


def enter_world(game: Conn, slot: int):
    """選角 -> 210 -> cmd43 211 -> cmd42 分頁 -> cmd44 AOI。"""
    game.send(31, bytes([slot]))
    body = game.expect(21, "選角結果")
    assert body[0] == 1, body
    recs = parse_inner(game.expect(51, "狀態20 224+addmain"))
    assert [op for op, _ in recs] == [224, 210], recs
    map_id = struct.unpack("<I", recs[0][1][:4])[0]
    p = recs[1][1]
    char_num = struct.unpack("<H", p[0:2])[0]
    name = p[4:20].split(b"\0")[0]
    x, y = struct.unpack("<HH", p[68:72])
    print(f"  addmain id={char_num} name={name} pos=({x},{y})")
    game.send(43)
    recs = parse_inner(game.expect(51, "addmainsimple"))
    assert [op for op, _ in recs] == [211], recs
    summaries = {}
    for page, want in ((2, 246), (3, 265), (4, 266)):
        game.send(42, bytes([page]))
        recs = parse_inner(game.expect(51, f"分頁{page}"))
        assert [op for op, _ in recs] == [want], recs
        summaries[want] = recs[0][1]
        print(f"  summary op{want}: {len(recs[0][1])}B")
    aoi = load_aoi(game)
    print(f"  enter map={map_id} pos=({x},{y})")
    return char_num, summaries, map_id, aoi


def load_aoi(game):
    """cmd44 -> AOI records（NPC/怪物依地圖真分佈）。"""
    game.send(44)
    recs = parse_inner(game.expect(51, "進圖 AOI"))
    ops = [op for op, _ in recs]
    print(f"  AOI npc={ops.count(213)} monster={ops.count(214)} "
          f"player={ops.count(212)}")
    return recs


def reload_world(game):
    """換圖 op224 後重走 cmd43/42/44 載入流程。"""
    game.send(43)
    recs = parse_inner(game.expect(51, "換圖 addmainsimple"))
    assert [op for op, _ in recs] == [211], recs
    for page, want in ((2, 246), (3, 265), (4, 266)):
        game.send(42, bytes([page]))
        recs = parse_inner(game.expect(51, f"換圖分頁{page}"))
        assert [op for op, _ in recs] == [want], recs
    return load_aoi(game)


def parse_items(payload):
    count = struct.unpack("<H", payload[:2])[0]
    out = []
    for i in range(count):
        idx, item, amount, _z = struct.unpack(
            "<HHII", payload[4 + i * 12:16 + i * 12])
        out.append((idx, item, amount))
    return out


def collect(game, want_ops, timeout=6.0):
    """收 cmd51 直到出現 want_ops 任一，回傳全部 records。"""
    deadline = time.time() + timeout
    got = []
    try:
        while True:
            remain = deadline - time.time()
            if remain <= 0:
                return got
            game.sock.settimeout(remain)
            cmd, body = game.recv()
            assert cmd == 51, (cmd, body.hex())
            got += parse_inner(body)
            if any(op in want_ops for op, _ in got):
                return got
    except (TimeoutError, socket.timeout):
        return got
    finally:
        game.sock.settimeout(5)


def main():
    print("[login] connect", LOGIN_PORT)
    login = Conn(LOGIN_PORT, b"LOGIN")
    login.send(0)
    login.expect(1, "idle 回覆")
    login.send(5, fixed("AglaiaClient", 12) + bytes([2, 2, 3]))
    body = login.expect(6, "HELLO 成功")
    assert body == fixed("KIWIOnline", 10), body
    login.send(7, fixed("hero", 20) + fixed("secret", 10))
    body = login.expect(16, "登入成功+伺服器列表")
    count = body[0]
    assert count == 1 and len(body) == 1 + 72 * count, (count, len(body))
    name = body[1:33].split(b"\0")[0]
    ip = body[33:49].split(b"\0")[0]
    port = struct.unpack("<I", body[49:53])[0]
    print(f"  server list: {name} {ip}:{port}")
    assert port == GAME_PORT
    login.close()

    print("[login] 密碼錯誤應回 cmd15")
    bad = Conn(LOGIN_PORT, b"LOGIN")
    bad.send(5, fixed("AglaiaClient", 12) + bytes([2, 2, 3]))
    bad.expect(6, "HELLO 成功")
    bad.send(7, fixed("hero", 20) + fixed("wrong", 10))
    bad.expect(15, "密碼錯誤")
    bad.close()

    print("[login] 舊版應回 cmd23")
    old = Conn(LOGIN_PORT, b"LOGIN")
    old.send(5, fixed("AglaiaClient", 12) + bytes([2, 2, 2]))
    old.expect(23, "版本太舊")
    old.close()

    print("[game] connect", GAME_PORT)
    game = Conn(GAME_PORT, b"AGLAIA")
    body = game.expect(5, "Game 主動 hello")
    assert body == b"AglaiaGameServer", body
    game.send(5, fixed("AglaiaClient", 12) + bytes([2, 2, 3]))
    body = game.expect(6, "HELLO 成功")
    assert body == fixed("KIWIOnline", 10), body
    # 每跑用新帳號（AO_AUTOREGISTER=1），新手包/背包狀態乾淨
    acct = ("e2e%d" % int(time.time()))[:20]
    game.send(7, fixed(acct, 20) + fixed("secret", 10))
    game.send(33)
    body = game.expect(30, "角色列表 3x92B")
    assert len(body) == 3 * 92, len(body)
    game.send(32, fixed("Mage", 20))
    body = game.expect(30, "創角後列表")
    names = [body[i * 92:i * 92 + 20].split(b"\0")[0] for i in range(3)]
    assert names[0] == b"Mage", names
    mage_num, summaries, mage_map, aoi = enter_world(game, 0)
    # 出生 map13 風之聖地 (121,180)【推斷落點】，城鎮圖無怪
    assert mage_map == 13, mage_map
    assert [op for op, _ in aoi].count(213) == 36
    assert [op for op, _ in aoi].count(214) == 0
    npcs = {struct.unpack("<H", pl[0:2])[0]:
            (pl[4:20].split(b"\0")[0].decode(errors="replace"),
             struct.unpack("<HH", pl[20:24]),
             struct.unpack("<H", pl[26:28])[0])
            for op, pl in aoi if op == 213}
    assert npcs[2000][0].startswith("武器店老") and npcs[2000][1:] == ((338, 345), 1), npcs[2000]  # name16 UTF-8 截斷
    assert npcs[2015][0] == "神官" and npcs[2015][1] == (122, 164)
    print(f"  ok 真座標 NPC shop={npcs[2000]} priest={npcs[2015]}")
    # 背包摘要應含新手包蘋果100/獸人錘1000，技能摘要含 7/46
    inv = parse_items(summaries[266])
    print(f"  inventory: {inv}")
    assert (0, 100, 5) in inv and (1, 1000, 1) in inv, inv
    sk = summaries[246]
    assert struct.unpack("<I", sk[:4])[0] == 2, sk.hex()

    print("[game] 第二 client 進圖 + 聊天/移動廣播")
    game2 = Conn(GAME_PORT, b"AGLAIA")
    game2.expect(5, "Game 主動 hello")
    game2.send(5, fixed("AglaiaClient", 12) + bytes([2, 2, 3]))
    game2.expect(6, "HELLO 成功")
    game2.send(7, fixed("hero", 20) + fixed("secret", 10))
    game2.send(33)
    game2.expect(30, "角色列表")
    hero_num, _s2, hero_map, _aoi2 = enter_world(game2, 0)
    assert hero_map == 13, hero_map
    # game 收到 game2 出現（212）
    recs = parse_inner(game.expect(51, "其他玩家出現"))
    assert [op for op, _ in recs] == [212], recs
    assert struct.unpack("<H", recs[0][1][0:2])[0] == hero_num

    text = "hello AO".encode()
    game.send(50, inner(100, struct.pack("<HH", mage_num, len(text)) + text))
    for conn, who in ((game, "自己"), (game2, "對方")):
        recs = parse_inner(conn.expect(51, f"聊天廣播({who})"))
        assert [op for op, _ in recs] == [220], recs
        p = recs[0][1]
        assert p[4:20].split(b"\0")[0] == b"Mage", p
        assert struct.unpack("<H", p[20:22])[0] == mage_num
        assert p[24:] == text, p

    game.send(50, inner(101, struct.pack("<HHHH", mage_num, 122, 181, 0)))
    for conn, who in ((game, "自己"), (game2, "對方")):
        recs = parse_inner(conn.expect(51, f"移動廣播({who})"))
        assert [op for op, _ in recs] == [221], recs
        count, eid, _t, x, y = struct.unpack("<IHHHH", recs[0][1])
        assert (count, eid, x, y) == (1, mage_num, 122, 181), recs

    # NPC 對話：神官 2015 SELECT 選項分支
    game.send(50, inner(104, struct.pack("<HH", mage_num, 2015)))
    recs = collect(game, {303})
    ops = [op for op, _ in recs]
    assert 304 in ops and 303 in ops, ops
    dlg = b"".join(p[8:] for op, p in recs if op == 304).decode()
    print(f"  npc dialog: {dlg[:40]}...")
    assert "冒险者" in dlg, dlg
    # 選項 5（谢谢,再见）-> 結束 320
    game.send(50, inner(105, struct.pack("<HHB3x", mage_num, 2015, 5)))
    recs = collect(game, {320})
    assert any(op == 320 for op, _ in recs), recs
    print("  ok SELECT 選項分支 + 320 結束")

    # 商店：武器店老板娘 2000 -> 304+290 -> 買小刀 -> 賣回
    print("[shop] 武器店買賣")
    game.send(50, inner(104, struct.pack("<HH", mage_num, 2000)))
    recs = collect(game, {290})
    ops = [op for op, _ in recs]
    assert 304 in ops and 290 in ops, ops
    dlg = b"".join(p[8:] for op, p in recs if op == 304).decode()
    assert "欢迎光临" in dlg, dlg
    game.send(50, inner(105, struct.pack("<HHB3x", mage_num, 2000, 1)))
    recs = collect(game, {291})
    shop = [p for op, p in recs if op == 291][0]
    count = struct.unpack("<H", shop[:2])[0]
    rows = []
    for i in range(count):
        r = shop[4 + i * 20:24 + i * 20]
        rows.append((struct.unpack("<H", r[4:6])[0],
                     struct.unpack("<I", r[12:16])[0],
                     struct.unpack("<I", r[16:20])[0]))
    print(f"  buy list {count} rows first={rows[0]}")
    assert count == 14 and rows[0] == (300, 100, 50), rows
    # 買位置序 0（小刀）x1，entries 補齊整張清單
    entries = b"".join(struct.pack("<HH", item, 1 if i == 0 else 0)
                        for i, (item, _b, _s) in enumerate(rows))
    game.send(50, inner(106, struct.pack("<HH", 2000, count) + entries))
    recs = collect(game, {266})
    money = struct.unpack("<I", [p for op, p in recs
                                  if op == 251][0][:4])[0]
    inv = parse_items([p for op, p in recs if op == 266][0])
    print(f"  after buy money={money} inv={inv}")
    assert money == 900, money  # 新手金錢 1000 - 小刀 100
    knife_slot = [i for i, item, _a in inv if item == 300][0]
    # 賣清單 -> 賣小刀
    game.send(50, inner(105, struct.pack("<HHB3x", mage_num, 2000, 2)))
    recs = collect(game, {292})
    sell = [p for op, p in recs if op == 292][0]
    scount = struct.unpack("<H", sell[:2])[0]
    srows = []
    for i in range(scount):
        r = sell[4 + i * 20:24 + i * 20]
        srows.append((struct.unpack("<H", r[4:6])[0],
                      struct.unpack("<I", r[12:16])[0],
                      struct.unpack("<I", r[16:20])[0]))
    print(f"  sell list {scount} rows {srows}")
    assert (300, knife_slot, 50) in srows, srows
    game.send(50, inner(107, struct.pack(
        "<HH", 2000, 1) + struct.pack("<HH", knife_slot, 1)))
    recs = collect(game, {266})
    money = struct.unpack("<I", [p for op, p in recs
                                  if op == 251][0][:4])[0]
    inv = parse_items([p for op, p in recs if op == 266][0])
    print(f"  after sell money={money} inv={inv}")
    assert money == 950 and all(item != 300 for _i, item, _a in inv), \
        (money, inv)
    game.send(50, inner(105, struct.pack("<HHB3x", mage_num, 2000, 5)))
    recs = collect(game, {320})
    assert any(op == 320 for op, _ in recs), recs
    print("  ok 商店買賣 + 離開")

    # 換圖：风的诗人 2046 付 500 傳送 map13 -> map10 ArminVillage
    print("[teleport] 诗人傳送換圖")
    game.send(50, inner(104, struct.pack("<HH", mage_num, 2046)))
    recs = collect(game, {303})
    assert 303 in [op for op, _ in recs], recs
    for opt in (2, 1, 1):  # 見聞 -> 再唱 -> 神秘地方（付 500）
        game.send(50, inner(105, struct.pack("<HHB3x", mage_num, 2046, opt)))
        recs = collect(game, {303, 224})
        if any(op == 224 for op, _ in recs):
            break
    ops = [op for op, _ in recs]
    assert 224 in ops, ops
    new_map = struct.unpack("<I", [p for op, p in recs
                                   if op == 224][0][:4])[0]
    assert new_map == 10, new_map
    recs = collect(game, {320})
    assert any(op == 320 for op, _ in recs), recs
    # 舊圖 game2 收到 Mage 移除 215（AOI 依地圖）
    recs = collect(game2, {215})
    assert any(op == 215 for op, _ in recs), recs
    print("  ok op224 換圖 map10 + 舊圖移除廣播")
    aoi = reload_world(game)
    ops = [op for op, _ in aoi]
    assert ops.count(213) == 33 and ops.count(214) == 55, ops
    npcs = {struct.unpack("<H", pl[0:2])[0]:
            (pl[4:20].split(b"\0")[0].decode(errors="replace"),
             struct.unpack("<HH", pl[20:24]))
            for op, pl in aoi if op == 213}
    assert npcs[2257] == ("神官", (218, 480)), npcs.get(2257)
    print(f"  ok map10 AOI npc33/monster55 priest={npcs[2257]}")

    game2.close()
    # 不同地圖不應收到離開廣播
    recs = collect(game, {215}, timeout=1.0)
    assert not any(op == 215 for op, _ in recs), recs
    print("  ok 跨圖不廣播離開")

    # ---- 戰鬥：打怪至死 -> 經驗/掉落 -> 拾取 ----
    # 伺服器需 AO_DROP_MULT 放大掉落（測試便利，預設機率照表）
    print("[combat] 攻擊怪物至死")
    mons = []
    for op, pl in aoi:
        if op == 214:
            mid = struct.unpack("<H", pl[0:2])[0]
            mx, my = struct.unpack("<HH", pl[24:28])
            mhp = struct.unpack("<H", pl[40:42])[0]
            mons.append((mhp, mid, mx, my,
                         pl[8:24].split(b"\0")[0].decode(errors="replace")))
    mons.sort()
    targets = [m[1] for m in mons[:5]]
    print(f"  真分佈怪 targets={mons[:3]}")
    # 移動到第一隻怪身邊（op101 任意格，server 驗邊界）
    game.send(50, inner(101, struct.pack(
        "<HHHH", mage_num, mons[0][2], mons[0][3], 0)))
    collect(game, {221})
    drop = None
    exp_seen = False
    killed = set()
    for target in targets:
        for _hit in range(30):
            game.send(50, inner(102, struct.pack("<HH", mage_num, target)))
            recs = collect(game, {215, 280, 232}, timeout=1.5)
            if any(op == 215 for op, _ in recs):
                recs += collect(game, {280}, timeout=1.0)
            ops = [op for op, _ in recs]
            if 249 in ops:
                exp_seen = True
                exp_val = struct.unpack(
                    "<I", [p for op, p in recs if op == 249][0][:4])[0]
                print(f"  exp total={exp_val}")
            if 280 in ops:
                drop = [p for op, p in recs if op == 280][0]
            if 215 in ops:
                print(f"  monster {target} died")
                killed.add(target)
                break
        if drop is not None:
            break
    assert exp_seen, "未收到經驗 op249"
    assert drop is not None, "未掉落 op280（伺服器需 AO_DROP_MULT=100）"
    gid, _flag, gx, gy, drop_item, drop_amt = struct.unpack(
        "<HHHHHH", drop[:12])
    print(f"  drop gid={gid} item={drop_item} x{drop_amt} @({gx},{gy})")

    game.send(50, inner(103, struct.pack("<HH", mage_num, gid)))
    recs = collect(game, {266})
    ops = [op for op, _ in recs]
    assert 281 in ops and 266 in ops, ops
    inv = parse_items([p for op, p in recs if op == 266][0])
    print(f"  inventory after pickup: {inv}")
    assert any(item == drop_item for _i, item, _a in inv), inv

    # ---- 用物品：蘋果回復 ----
    apple = [i for i, item, _a in inv if item == 100][0]
    before = [a for i, item, a in inv if item == 100][0]
    game.send(50, inner(108, struct.pack("<HH", mage_num, apple)))
    recs = collect(game, {245})
    inv2 = parse_items([p for op, p in recs if op == 266][0])
    after = [a for i, item, a in inv2 if item == 100]
    print(f"  apple {before} -> {after}")
    assert after and after[0] == before - 1, inv2

    # ---- 拖曳：獸人錘背包 -> 裝備 ----
    weapon = [i for i, item, _a in inv2 if item == 1000][0]
    game.send(50, inner(111, struct.pack(
        "<HHHHHH", mage_num, 0, weapon, 1, 0, 1)))
    recs = collect(game, {265})
    eq = parse_items([p for op, p in recs if op == 265][0])
    print(f"  equipment: {eq}")
    assert (0, 1000, 1) in eq, eq

    # ---- 技能：火球打下一隻怪 ----
    alive = [m for m in mons if m[1] not in killed]
    game.send(50, inner(101, struct.pack(
        "<HHHH", mage_num, alive[0][2], alive[0][3], 0)))
    collect(game, {221})
    game.send(50, inner(112, struct.pack(
        "<HHBBHHHH", mage_num, 0, 0, 46, alive[0][1],
        alive[0][2], alive[0][3], 0)))
    recs = collect(game, {232})
    ops = [op for op, _ in recs]
    assert 236 in ops and 232 in ops, ops
    dmg = struct.unpack("<H", [p for op, p in recs if op == 232][0][:2])[0]
    print(f"  fireball damage={dmg}")
    assert dmg == 25, dmg

    game.send(0)
    # AI tick 可能插播 221/232，先排空到心跳回覆 cmd1
    game.sock.settimeout(6)
    while True:
        cmd, _body = game.recv()
        if cmd == 1:
            break
    print("  ok 進圖後心跳仍通")
    game.close()

    print("AO CLIENT E2E PASSED")


if __name__ == "__main__":
    main()
