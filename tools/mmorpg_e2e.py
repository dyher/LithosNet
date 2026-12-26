#!/usr/bin/env python3
"""End-to-end test for the MMORPG skeleton (mudlib/).

Starts the driver with mudlib/config.mmorpg, then plays a binary
client through Login -> Char -> Map using only the wire format declared
in mudlib/adm/protocols.lpc (u16le cmd + u16le total length; the map
link additionally XOR-obfuscates cmd with a rotating LCG key, mirrored
here). Two clients enter the map to exercise AOI spawn/move/chat/despawn
broadcast, then verifies imported rAthena resources: resource-load log
counts, Poring hp/exp/drops from mob_db (Jellopy ground drop + pickup,
loot-protection competition between two clients), skill
list/cast (Bash damage + cooldown, Heal + SP), quest flow (accept
from Quest Guide, kill counting, complete + reward, persistence),
NPC events (OnInit greeting/counters, OnTimer crier broadcast,
OnTouch greeting + cooldown, OnPCLogin counter), shop
stock/warp queries, shop buy/sell with zeny, warp travel to a second
map (walk-on trigger and warp-use packet, unloaded-map refusal),
player death by Scorpion (aggro counterattacks, exp penalty, dead
move refusal) and save-point respawn, pbkdf2 password hashing in
the save file, and exp/inventory/zeny/map/position surviving restarts.
Segment 3 adds: refine to +3 inside the safe limit (deterministic
success), card insert (LUK bonus), account-shared storage
(deposit on Knight, withdraw on Hero), per-item equipment
instances (shop buy uid, bag/storage instance lists, refine/equip/
storage by uid), two-client party with
exp-share kill (85/22 each after Renewal level factor), Geffen warp round trip, instance
create+enter via the guard NPC, and the Rune Knight third-job
trial on the seeded rune/RuneHope demo account (99/50 + vouchers;
test assist, see account_d seed), rebirth to Novice High on the
seeded reborn/RebornHope account, and expanded-job changes
(Novice -> Taekwon, Ninja -> Kagerou) on expanded/*, and the
family/pet segment: trait (POW) allocation via 0x00d2 with
damage increase, Hero+Mage marriage, pet hatch/feed/return
and mount toggle, and a Summoner job change through the
mentor NPC (job-exp battle rate assist).

Usage:
    python3 tools/mmorpg_e2e.py [path-to-neolith-sharp.dll]

Exits 0 on success, prints each packet seen. Ports are the skeleton
defaults (login 16900, char 16121, map 15121).
"""
import socket
import struct
import os
import shutil
import subprocess
import sys
import time

LOGIN_PORT, CHAR_PORT, MAP_PORT = 16900, 16121, 15121

# Map-link cmd obfuscation constants: must match protocols.lpc.
LCG_SEED, LCG_MUL, LCG_INC, LCG_SHIFT, LCG_MASK, LCG_PRE = (
    305419896, 1103515245, 12345, 16, 0x7FFF, 2)


class Lcg:
    def __init__(self):
        self.state = LCG_SEED
        for _ in range(LCG_PRE):
            self.advance()

    def advance(self):
        self.state = (self.state * LCG_MUL + LCG_INC) & 0xFFFFFFFF

    def apply(self, cmd):
        wire = cmd ^ ((self.state >> LCG_SHIFT) & LCG_MASK)
        self.advance()
        return wire


def frame(cmd, payload=b""):
    return struct.pack("<HH", cmd, 4 + len(payload)) + payload


def s_fixed(text, n):
    b = text.encode()
    return b[:n].ljust(n, b"\0")


def read_fixed(buf, off, n):
    return buf[off:off + n].split(b"\0")[0].decode()


class Client:
    def __init__(self, port, obfuscate=False):
        self.sock = socket.create_connection(("127.0.0.1", port), timeout=5)
        self.buf = b""
        self.out_lcg = Lcg() if obfuscate else None
        self.in_lcg = Lcg() if obfuscate else None
        self.crier_seen = 0      # OnTimer announce broadcasts skipped
        self.quest_updates = 0   # 0x00ab pushes skipped
        self.last_warp = None    # last 0x0095 seen (even if skipped)
        self.spawn_log = []      # (entity_id, name) of 0x0078 seen
        self.family_state = []   # last 0x00d4 records seen

    def send(self, cmd, payload=b""):
        wire_cmd = self.out_lcg.apply(cmd) if self.out_lcg else cmd
        self.sock.sendall(frame(wire_cmd, payload))

    def recv_packet(self):
        while len(self.buf) < 4:
            chunk = self.sock.recv(65536)
            if not chunk:
                raise ConnectionError("server closed connection")
            self.buf += chunk
        wire_cmd, total = struct.unpack_from("<HH", self.buf, 0)
        while len(self.buf) < total:
            chunk = self.sock.recv(65536)
            if not chunk:
                raise ConnectionError("server closed connection")
            self.buf += chunk
        raw, self.buf = self.buf[:total], self.buf[total:]
        cmd = self.in_lcg.apply(wire_cmd) if self.in_lcg else wire_cmd
        print(f"    <- cmd 0x{cmd:04x} len {total} {raw.hex()}")
        payload = raw[4:]
        if cmd == 0x0095 and len(payload) >= 21:
            wx, wy, wok = struct.unpack_from("<HHB", payload, 16)
            self.last_warp = (read_fixed(payload, 0, 16), wx, wy, wok)
        if cmd == 0x00D4 and len(payload) >= 1:
            self.family_state = parse_family_state(payload)
        if cmd == 0x0078 and len(payload) >= 32:
            self.spawn_log.append(
                (struct.unpack_from("<I", payload, 0)[0],
                 read_fixed(payload, 8, 24)))
        return cmd, payload

    def is_crier(self, cmd, payload):
        # Quest Guide OnTimer2000 announce broadcast (chat packet)
        if cmd != 0x008D or len(payload) < 6:
            return False
        tlen = struct.unpack_from("<H", payload, 4)[0]
        text = payload[6:6 + tlen]
        return (text.startswith("[公告]".encode())
                or text.startswith("[退回]".encode()))

    def expect(self, want_cmd):
        # NPC patrol broadcasts (0x0086), mob respawn spawns (0x0078),
        # OnTimer crier announces and quest update pushes (0x00ab) may
        # interleave with the packet we wait for. The deadline keeps a
        # missing reply from hanging forever behind broadcast traffic.
        deadline = time.time() + 20
        while True:
            assert time.time() < deadline, \
                f"timeout waiting cmd 0x{want_cmd:04x}"
            cmd, payload = self.recv_packet()
            if cmd == 0x0086 and want_cmd != 0x0086:
                continue
            if cmd == 0x0078 and want_cmd != 0x0078:
                continue
            if cmd == 0x008A and want_cmd != 0x008A:
                continue  # AI mob swing interleaved
            if cmd == 0x00AB and want_cmd != 0x00AB:
                self.quest_updates += 1
                continue
            if cmd in (0x00A1, 0x00A2, 0x0080) and cmd != want_cmd:
                continue  # ground drop/despawn, entity despawn
            if cmd == 0x00D4 and want_cmd != 0x00D4:
                continue  # family/pet state push (map entry etc.)
            if self.is_crier(cmd, payload):
                self.crier_seen += 1
                continue
            assert cmd == want_cmd, \
                f"expected cmd 0x{want_cmd:04x}, got 0x{cmd:04x}"
            return payload

    def expect_any(self, want_cmds):
        deadline = time.time() + 20
        while True:
            assert time.time() < deadline, \
                f"timeout waiting {[hex(c) for c in want_cmds]}"
            cmd, payload = self.recv_packet()
            if cmd == 0x0086 and 0x0086 not in want_cmds:
                continue
            if cmd == 0x0078 and 0x0078 not in want_cmds:
                continue
            if cmd == 0x008A and 0x008A not in want_cmds:
                continue
            if cmd == 0x00AB and 0x00AB not in want_cmds:
                self.quest_updates += 1
                continue
            if cmd in (0x00A1, 0x00A2, 0x0080) and cmd not in want_cmds:
                continue
            if cmd == 0x00D4 and 0x00D4 not in want_cmds:
                continue
            if self.is_crier(cmd, payload):
                self.crier_seen += 1
                continue
            assert cmd in want_cmds, \
                f"expected one of {[hex(c) for c in want_cmds]}, " \
                f"got 0x{cmd:04x}"
            return cmd, payload

    def expect_skip(self, want_cmd, skip_cmds):
        # Read until want_cmd, skipping broadcasts meant for onlookers
        # (combat results, moves, spawns) queued on a second client.
        deadline = time.time() + 20
        while True:
            assert time.time() < deadline, \
                f"timeout waiting cmd 0x{want_cmd:04x}"
            cmd, payload = self.recv_packet()
            if cmd in skip_cmds:
                continue
            if cmd in (0x0086, 0x0078, 0x008A, 0x00A1, 0x00A2,
                       0x0080) and cmd != want_cmd:
                continue
            if cmd == 0x00AB:
                self.quest_updates += 1
                continue
            if self.is_crier(cmd, payload):
                self.crier_seen += 1
                continue
            assert cmd == want_cmd, \
                f"expected cmd 0x{want_cmd:04x}, got 0x{cmd:04x}"
            return payload

    def wait_crier(self, timeout=4.0):
        # Read until the Quest Guide OnTimer announce broadcast arrives
        # (patrol moves / quest updates may interleave).
        deadline = time.time() + timeout
        while time.time() < deadline:
            self.sock.settimeout(max(0.1, deadline - time.time()))
            try:
                cmd, payload = self.recv_packet()
            except (socket.timeout, TimeoutError):
                break
            if self.is_crier(cmd, payload):
                self.crier_seen += 1
                self.sock.settimeout(5)
                return True
            if cmd == 0x00AB:
                self.quest_updates += 1
        self.sock.settimeout(5)
        return False

    def close(self):
        self.sock.close()


def login(name, password):
    print(f"[login] {name}")
    c = Client(LOGIN_PORT)
    c.send(0x0064, struct.pack("<I", 20240001)
           + s_fixed(name, 24) + s_fixed(password, 24))
    p = c.expect(0x0069)
    auth, account_id, login2, char_port, sex = struct.unpack("<IIIHB", p)
    print(f"    auth={auth} account={account_id} char_port={char_port}")
    assert char_port == CHAR_PORT
    c.close()
    return auth, account_id, login2, sex


def parse_char_list(p):
    count = p[0]
    chars = []
    off = 1
    for _ in range(count):
        char_id, slot = struct.unpack_from("<IB", p, off)
        name = read_fixed(p, off + 5, 24)
        job, level = struct.unpack_from("<HH", p, off + 29)
        map_name = read_fixed(p, off + 33, 16)
        x, y = struct.unpack_from("<HH", p, off + 49)
        chars.append(dict(char_id=char_id, slot=slot, name=name, job=job,
                          level=level, map=map_name, x=x, y=y))
        off += 53
    print(f"    chars={count} {[(c['name'], c['x'], c['y']) for c in chars]}")
    return chars


def char_enter(auth, account_id, login2, sex):
    c = Client(CHAR_PORT)
    c.send(0x0065, struct.pack("<IIIB", account_id, auth, login2, sex))
    return c, parse_char_list(c.expect(0x006B))


def char_select(auth, account_id, login2, sex, slot=0):
    print("[char] enter + select")
    c, chars = char_enter(auth, account_id, login2, sex)
    assert chars
    chosen = chars[slot]
    char_id, name = chosen["char_id"], chosen["name"]
    c.send(0x0066, struct.pack("<B", slot))
    p = c.expect(0x0071)
    char_id2 = struct.unpack_from("<I", p, 0)[0]
    map_name = read_fixed(p, 4, 16)
    map_port, x, y = struct.unpack_from("<HHH", p, 20)
    token = read_fixed(p, 26, 32)
    print(f"    -> map {map_name} port={map_port} spawn {x},{y} "
          f"token={'yes' if token else 'no'}")
    assert char_id2 == char_id
    c.close()
    return char_id, x, y, map_port, token


def map_enter(auth, account_id, char_id, sex, port=None, token=""):
    print(f"[map] enter char {char_id}")
    c = Client(port or MAP_PORT, obfuscate=True)
    c.send(0x0072, struct.pack("<IIIIB32s", account_id, char_id, auth,
                               12345, sex, token.encode()))
    p = c.expect(0x0073)
    tick, x, y, direction = struct.unpack("<IHHB", p)
    print(f"    ack tick={tick} pos {x},{y}")
    c.status = recv_status(c)
    return c, x, y


def recv_status(c):
    p = c.expect(0x00A8)
    hp, max_hp, sp, max_sp = struct.unpack("<HHHH", p)
    print(f"    status hp={hp}/{max_hp} sp={sp}/{max_sp}")
    return hp, max_hp, sp, max_sp


def skill_list(c):
    c.send(0x00A4)
    p = c.expect(0x00A5)
    count = p[0]
    skills = {}
    off = 1
    for _ in range(count):
        skill_id, level, sp_cost, rng = struct.unpack_from("<IHHH", p, off)
        cast_ms, cooldown_ms = struct.unpack_from("<II", p, off + 10)
        target_type = p[off + 18]
        name = read_fixed(p, off + 19, 24)
        skills[skill_id] = dict(level=level, sp_cost=sp_cost, range=rng,
                                cast_ms=cast_ms, cooldown_ms=cooldown_ms,
                                target_type=target_type, name=name)
        off += 43
    print(f"    skills={skills}")
    return skills


def recv_cast_result(c):
    p = c.expect(0x00A7)
    ok, code, skill_id, target_id, amount = struct.unpack_from("<BBIIi", p, 0)
    target_hp, hp, max_hp, sp, max_sp = struct.unpack_from("<HHHHH", p, 14)
    cooldown_ms = struct.unpack_from("<I", p, 24)[0]
    print(f"    cast result ok={ok} code={code} skill={skill_id} "
          f"amount={amount} target_hp={target_hp} hp={hp} sp={sp} "
          f"cd={cooldown_ms}")
    return dict(ok=ok, code=code, skill_id=skill_id, target_id=target_id,
                amount=amount, target_hp=target_hp, hp=hp, sp=sp,
                cooldown_ms=cooldown_ms)


def cast(c, skill_id, level, target_id):
    c.send(0x00A6, struct.pack("<IH IHH".replace(" ", ""), skill_id, level,
                               target_id, 0, 0))
    return recv_cast_result(c)


def learn(c, skill_id):
    c.send(0x00B0, struct.pack("<I", skill_id))
    p = c.expect(0x00B1)
    ok, code, sid, level, points = struct.unpack("<BBIHH", p)
    print(f"    learn skill={sid} ok={ok} code={code} "
          f"level={level} points={points}")
    return ok, code, level, points


def use_item(c, item_id):
    c.send(0x00AC, struct.pack("<I", item_id))
    # script_d pushes a 0x009e status sync while the script runs
    p = c.expect_skip(0x00AD, {0x009E})
    ok, code, iid, count, hp, max_hp, sp, max_sp, zeny = \
        struct.unpack("<BBIHHHHHI", p)
    print(f"    use item={iid} ok={ok} code={code} count={count} "
          f"hp={hp}/{max_hp} sp={sp}/{max_sp}")
    if ok:
        recv_status(c)
    return ok, code, count, hp, sp


def equip(c, item_id, on, uid=0):
    payload = struct.pack("<IB", item_id, on)
    if uid:
        payload += struct.pack("<I", uid)  # tail uid (optional)
    c.send(0x00AE, payload)
    # Equip/UnEquipScript side effects (heal/getitem) push 0x009e first
    p = c.expect_skip(0x00AF, {0x009E})
    vals = struct.unpack_from("<BBI" + "h" * 15, p, 0)
    keys = ("ok", "code", "item_id", "attack", "defense", "max_hp",
            "max_sp", "magic_attack", "magic_defense", "hit", "flee",
            "critical", "str", "agi", "vit", "int", "dex", "luk")
    c.last_equip = dict(zip(keys, vals))
    if len(p) >= 42:  # tail uid/refine/broken
        c.last_equip["uid"], c.last_equip["refine"], \
            c.last_equip["broken"] = struct.unpack_from("<IBB", p, 36)
    print(f"    equip item={vals[2]} on={on} ok={vals[0]} "
          f"code={vals[1]} bonus={c.last_equip}")
    if vals[0]:
        c.status = recv_status(c)
    return vals[0], vals[1], vals[3], vals[4]


def recv_spawn(c):
    p = c.expect(0x0078)
    entity_id, x, y = struct.unpack_from("<IHH", p, 0)
    name = read_fixed(p, 8, 24)
    print(f"    spawn {name} id={entity_id} {x},{y}")
    return entity_id, name, x, y


def recv_spawns_until_self(c, char_id):
    names = []
    for _ in range(8):
        entity_id, name, x, y = recv_spawn(c)
        names.append(name)
        if entity_id == char_id:
            return names
    raise AssertionError(f"self spawn not seen, got {names}")


def find_wanderer(c, char_id, timeout=12.0):
    # Mob wander broadcasts (0x0086) reveal the entity id of a mob
    # near us; used to target a Scorpion whose spawn we never saw
    # (spawn packets only go out on map entry/warp/respawn).
    deadline = time.time() + timeout
    c.sock.settimeout(timeout)
    try:
        while time.time() < deadline:
            cmd, payload = c.recv_packet()
            if c.is_crier(cmd, payload):
                c.crier_seen += 1
                continue
            if cmd == 0x0086:
                entity_id, x, y = struct.unpack("<IHH", payload)
                if entity_id != char_id:
                    print(f"    wanderer id={entity_id} at {x},{y}")
                    return entity_id
    except (socket.timeout, TimeoutError):
        pass
    finally:
        c.sock.settimeout(5)
    raise AssertionError("no wandering mob seen near hero")


def recv_warp_result(c):
    p = c.expect(0x0095)
    map_name = read_fixed(p, 0, 16)
    x, y, ok, map_port = struct.unpack_from("<HHBH", p, 16)
    token = read_fixed(p, 23, 32)
    c.last_warp = (map_name, x, y, ok, map_port, token)
    print(f"    warp result map={map_name} {x},{y} ok={ok} "
          f"port={map_port} token={'yes' if token else 'no'}")
    return map_name, x, y, ok


def recv_ground_spawn(c):
    p = c.expect(0x00A1)
    ground_id, item_id, count, x, y = struct.unpack_from("<IIHHH", p, 0)
    name = read_fixed(p, 14, 24)
    uid = struct.unpack_from("<I", p, 38)[0] if len(p) >= 42 else 0
    print(f"    ground drop {name} id={ground_id} item={item_id} "
          f"x{count} at {x},{y} uid={uid}")
    return ground_id, item_id, count, x, y, name


def pickup(c, ground_id):
    c.send(0x00A0, struct.pack("<I", ground_id))
    p = c.expect(0x00A3)
    ok, code, gid, item_id, count = struct.unpack_from("<BBIIH", p, 0)
    uid = struct.unpack_from("<I", p, 12)[0] if len(p) >= 16 else 0
    print(f"    pickup ground={ground_id} -> ok={ok} code={code} "
          f"item={item_id} bag={count} uid={uid}")
    assert gid == ground_id
    return ok, code, item_id, count


def recv_ground_despawn(c):
    p = c.expect(0x00A2)
    ground_id, reason = struct.unpack("<IB", p)
    print(f"    ground despawn id={ground_id} reason={reason}")
    return ground_id, reason


def trade(c, cmd, shop, item_id, count):
    c.send(cmd, s_fixed(shop, 24) + struct.pack("<IH", item_id, count))
    p = c.expect(0x0098)
    ok, code, iid, bag, zeny = struct.unpack_from("<BBIHI", p, 0)
    c.last_trade_uid = struct.unpack_from("<I", p, 12)[0] \
        if len(p) >= 16 else 0
    print(f"    trade cmd=0x{cmd:04x} {shop} item={item_id} x{count} "
          f"-> ok={ok} code={code} bag={bag} zeny={zeny} "
          f"uid={c.last_trade_uid}")
    assert iid == item_id
    return ok, code, bag, zeny


def refine(c, item_id, ore_kind=0, uid=0):
    payload = struct.pack("<IB", item_id, ore_kind)
    if uid:
        payload += struct.pack("<I", uid)
    c.send(0x00B5, payload)
    p = c.expect(0x00B6)
    ok, code, success, broken, downgraded, iid, lvl, rate, zeny, ore = \
        struct.unpack_from("<BBBBBIBHIH", p, 0)
    ruid = struct.unpack_from("<I", p, 18)[0] if len(p) >= 22 else 0
    print(f"    refine item={iid} ok={ok} success={success} "
          f"broken={broken} +{lvl} rate={rate} zeny={zeny} ore={ore}")
    assert iid == item_id
    if ok:
        c.status = recv_status(c)
    return dict(ok=ok, code=code, success=success, broken=broken,
                downgraded=downgraded, refine=lvl, rate=rate,
                zeny=zeny, ore=ore, uid=ruid)


def card_insert(c, item_id, card_id, uid=0):
    payload = struct.pack("<II", item_id, card_id)
    if uid:
        payload += struct.pack("<I", uid)
    c.send(0x00B7, payload)
    p = c.expect(0x00B8)
    ok, code, iid, cid, used, slots, zeny = \
        struct.unpack_from("<BBIIBBI", p, 0)
    cuid = struct.unpack_from("<I", p, 16)[0] if len(p) >= 20 else 0
    print(f"    card insert item={iid} card={cid} ok={ok} "
          f"slots={used}/{slots} zeny={zeny}")
    assert (iid, cid) == (item_id, card_id)
    if ok:
        c.status = recv_status(c)
    return dict(ok=ok, code=code, used=used, slots=slots, zeny=zeny,
                uid=cuid)


def party_op(c, op, name="", target=""):
    c.send(0x00BB, struct.pack("<B", op) + s_fixed(name, 24)
           + s_fixed(target, 24))
    p = c.expect(0x00BC)
    ok, code, rop, party_id = struct.unpack("<BBBI", p)
    print(f"    party op={op} ok={ok} code={code} party={party_id}")
    assert rop == op
    return dict(ok=ok, code=code, party_id=party_id)


def party_info(c):
    p = c.expect(0x00BD)
    party_id = struct.unpack_from("<I", p, 0)[0]
    name = read_fixed(p, 4, 24)
    leader = read_fixed(p, 28, 24)
    exp_share, count = p[52], p[53]
    members = []
    off = 54
    for _ in range(count):
        cid = struct.unpack_from("<I", p, off)[0]
        mname = read_fixed(p, off + 4, 24)
        level = struct.unpack_from("<H", p, off + 28)[0]
        mmap = read_fixed(p, off + 30, 16)
        members.append(dict(char_id=cid, name=mname, level=level,
                            map=mmap, online=p[off + 46]))
        off += 47
    print(f"    party info id={party_id} name={name} leader={leader} "
          f"share={exp_share} members={members}")
    return dict(party_id=party_id, name=name, leader=leader,
                exp_share=exp_share, members=members)


def storage_op(c, op, item_id=0, count=0, uid=0):
    payload = struct.pack("<BIH", op, item_id, count)
    if uid:
        payload += struct.pack("<I", uid)
    c.send(0x00C1, payload)
    p = c.expect(0x00C3)
    ok, code, rop, iid, bag, stored, zeny = \
        struct.unpack_from("<BBBIHHI", p, 0)
    suid = struct.unpack_from("<I", p, 15)[0] if len(p) >= 19 else 0
    print(f"    storage op={op} item={iid} ok={ok} code={code} "
          f"bag={bag} stored={stored} zeny={zeny} uid={suid}")
    assert rop == op
    return dict(ok=ok, code=code, item_id=iid, bag=bag,
                stored=stored, zeny=zeny, uid=suid)


def parse_instances(p):
    count = p[0]
    items = []
    off = 1
    for _ in range(count):
        uid, iid = struct.unpack_from("<II", p, off)
        refine, cards, bound, broken, options = \
            struct.unpack_from("<BBBBB", p, off + 8)
        expire, equipped = struct.unpack_from("<IB", p, off + 13)
        items.append(dict(uid=uid, item_id=iid, refine=refine,
                          cards=cards, bound=bound, broken=broken,
                          options=options, expire=expire,
                          equipped=equipped,
                          name=read_fixed(p, off + 18, 24)))
        off += 42
    return items


def bag_instances(c):
    c.send(0x00C5, b"")
    items = parse_instances(c.expect(0x00C6))
    print(f"    bag instances {items}")
    return items


def storage_list(c):
    p = c.expect(0x00C2)
    capacity, count = struct.unpack_from("<HB", p, 0)
    items = []
    off = 3
    for _ in range(count):
        iid, cnt = struct.unpack_from("<IH", p, off)
        items.append((iid, cnt, read_fixed(p, off + 6, 24)))
        off += 30
    print(f"    storage list capacity={capacity} items={items}")
    # 裝備實例清單緊隨 0x00c2（0x00c4）
    c.last_storage_instances = parse_instances(c.expect(0x00C4))
    print(f"    storage instances {c.last_storage_instances}")
    return capacity, items


def recv_mes(c):
    p = c.expect_skip(0x009A, {0x009E, 0x00A8, 0x0095, 0x0078, 0x00DC})
    npc = read_fixed(p, 0, 24)
    tlen = struct.unpack_from("<H", p, 24)[0]
    text = p[26:26 + tlen].decode()
    print(f"    mes [{npc}] {text}")
    return text


def recv_prompt(c):
    p = c.expect_skip(0x009B, {0x009E, 0x00A8, 0x0095, 0x0078, 0x00DC})
    kind, count = p[0], p[1]
    options = [read_fixed(p, 2 + 48 * i, 48) for i in range(count)]
    print(f"    prompt kind={kind} options={options}")
    return kind, options


def dialogue_response(c, choice):
    c.send(0x009C, struct.pack("<B", choice))


def talk_guide(c, menu_choice):
    """Talk to Guide: mes x3, next, menu, then the chosen branch.
    Returns (visit_count, branch_mes_lines, status_or_none)."""
    c.send(0x0099, s_fixed("Guide", 24))
    assert recv_mes(c) == "[嚮導]"
    assert recv_mes(c) == "歡迎來到普隆德拉，Hero！"
    visit_line = recv_mes(c)  # 這是你第 N 次來找我。
    visits = int("".join(ch for ch in visit_line if ch.isdigit()))
    kind, _ = recv_prompt(c)
    assert kind == 1  # next
    dialogue_response(c, 0)
    kind, options = recv_prompt(c)
    assert kind == 3
    assert options == ["免費藥水", "幫我回復", "傳送到原野", "再見"], options
    dialogue_response(c, menu_choice)
    return visits


def quest_list(c):
    c.send(0x00A9)
    p = c.expect(0x00AA)
    count = p[0]
    quests = []
    off = 1
    for _ in range(count):
        quest_id, state = struct.unpack_from("<IB", p, off)
        progress, goal = struct.unpack_from("<HH", p, off + 5)
        title = read_fixed(p, off + 9, 32)
        target = read_fixed(p, off + 41, 24)
        reward_exp, reward_zeny = struct.unpack_from("<II", p, off + 65)
        quests.append(dict(quest_id=quest_id, state=state,
                           progress=progress, goal=goal, title=title,
                           target=target, reward_exp=reward_exp,
                           reward_zeny=reward_zeny))
        off += 73
    print(f"    quests={quests}")
    return quests


def talk_quest_guide(c):
    """Talk to Quest Guide; returns (counters, branch_mes_lines).
    counters: dict(init, ticks, logins, touches) from the OnInit /
    OnTimer / OnPCLogin / OnTouch NPC variables the script reports.
    The branch is driven to completion (accept / progress / reward /
    done) based on checkquest state."""
    c.send(0x0099, s_fixed("Quest Guide", 24))
    assert recv_mes(c) == "[委託嚮導]"
    assert recv_mes(c) == "波利之亂正在醞釀，旅人。"
    line = recv_mes(c)
    # "啟動 #1，計時 3，登入 2，觸碰 0。"
    nums = [int(tok) for tok in
            "".join(ch if ch.isdigit() else " " for ch in line).split()]
    counters = dict(zip(("init", "ticks", "logins", "touches"), nums))
    print(f"    quest guide counters={counters}")
    # reward branch sends getitem/getexp status packets before its mes
    statuses = []
    while True:
        cmd, payload = c.expect_any({0x009A, 0x009E})
        if cmd == 0x009E:
            statuses.append(struct.unpack_from("<IHI", payload, 0))
            continue
        npc = read_fixed(payload, 0, 24)
        tlen = struct.unpack_from("<H", payload, 24)[0]
        branch = payload[26:26 + tlen].decode()
        print(f"    mes [{npc}] {branch}")
        break
    counters["statuses"] = statuses
    if branch.startswith("波利在原野上氾濫"):
        kind, _ = recv_prompt(c)
        assert kind == 1  # next
        dialogue_response(c, 0)
        kind, options = recv_prompt(c)
        assert kind == 3 and options == ["接受", "婉拒"], options
        dialogue_response(c, 1)
        branch = recv_mes(c)
        assert branch == "委託接受：Poring Trouble（0/2）。祝好運！", branch
    elif branch.startswith("做得好！"):
        assert len(statuses) == 2, statuses  # getitem + getexp
    kind, _ = recv_prompt(c)
    assert kind == 2  # close
    dialogue_response(c, 0)
    assert c.expect(0x009D) == b"\x00"
    return counters, branch



# ---- 段2：交易/露天/郵件/atcommand helpers ----
def chat_cmd(c, text):
    b = text.encode()
    c.send(0x008C, struct.pack("<H", len(b)) + b)
    p = c.expect(0x008D)
    entity_id, tlen = struct.unpack_from("<IH", p, 0)
    reply = p[6:6 + tlen].decode()
    print(f"    chat {text!r} -> {reply!r}")
    return reply


def guild_op(c, op, name="", target=""):
    c.send(0x00BE, struct.pack("<B", op) + s_fixed(name, 24)
           + s_fixed(target, 24))
    p = c.expect(0x00BF)
    ok, code, rop, guild_id = struct.unpack("<BBB I".replace(" ", ""), p)
    print(f"    guild op={op} ok={ok} code={code} guild={guild_id}")
    assert rop == op
    if ok:
        info = c.expect(0x00C0)
        gid = struct.unpack_from("<I", info, 0)[0]
        gname = read_fixed(info, 4, 24)
        print(f"    guild info id={gid} name={gname}")
        assert gid == guild_id
    return ok, code, guild_id


def drain(c, timeout=0.4):
    """讀掉已排隊的廣播封包（公告/移動/spawn），避免污染
    下一個 expect。只在該 client 無待收回覆時用。"""
    import socket as _socket
    c.sock.settimeout(timeout)
    drained = []
    try:
        while True:
            cmd, payload = c.recv_packet()
            drained.append(cmd)
    except (_socket.timeout, TimeoutError):
        pass
    finally:
        c.sock.settimeout(5)
    if drained:
        print(f"    drained {[hex(x) for x in drained]}")
    return drained


def guild_chat(c, text):
    """@guild 指令：聊天回覆 + 公會資訊封包 0x00c0。"""
    reply = chat_cmd(c, text)
    c.expect(0x00C0)
    return reply


def move_to(c, x, y):
    c.send(0x0085, struct.pack("<HH", x, y))
    p = c.expect(0x0086)
    entity_id, mx, my = struct.unpack("<IHH", p)
    print(f"    move -> {mx},{my}")
    return mx, my


def attack_until_dead(c, target_id, max_hits=600):
    """普攻目標直到 0x008a dead=1；回 (hits, chats)。"""
    chats = []
    for hit in range(1, max_hits + 1):
        c.send(0x0089, struct.pack("<I", target_id))
        while True:
            cmd, payload = c.recv_packet()
            if c.is_crier(cmd, payload):
                continue
            if cmd == 0x008D:
                tlen = struct.unpack_from("<H", payload, 4)[0]
                chats.append(payload[6:6 + tlen].decode())
                continue
            if cmd == 0x008A:
                attacker, target, dmg, thp, dead = \
                    struct.unpack("<IIHHB", payload)
                if target != target_id:
                    continue  # 魔物反擊封包交錯，繼續等自己的結果
                if dead:
                    print(f"    target {target_id} dead after "
                          f"{hit} hits")
                    return hit, chats
                break
            if cmd == 0x0080:
                continue
    raise AssertionError(f"target {target_id} not dead")


def warp_cmd(c, map_name, x, y):
    text = f"@warp {map_name} {x} {y}".encode()
    c.send(0x008C, struct.pack("<H", len(text)) + text)
    p = c.expect_skip(0x0095, {0x008D, 0x0080, 0x0078, 0x0086, 0x00B3, 0x00D4})
    name = read_fixed(p, 0, 16)
    wx, wy, ok = struct.unpack_from("<HHB", p, 16)
    print(f"    warp_cmd {name} {wx},{wy} ok={ok}")
    return name, wx, wy, ok


def recv_chat(c):
    p = c.expect(0x008D)
    entity_id, tlen = struct.unpack_from("<IH", p, 0)
    text = p[6:6 + tlen].decode()
    print(f"    chat notice: {text!r}")
    return text


def parse_entry_records(p, off, count, with_price=False):
    items = []
    for _ in range(count):
        if with_price:
            iid, cnt, uid, refine, price = struct.unpack_from(
                "<IHI BI".replace(" ", ""), p, off)
            name = read_fixed(p, off + 15, 24)
            items.append(dict(item_id=iid, count=cnt, uid=uid,
                              refine=refine, price=price, name=name))
            off += 39
        else:
            side = p[off]
            iid, cnt, uid, refine = struct.unpack_from(
                "<IHI B".replace(" ", ""), p, off + 1)
            name = read_fixed(p, off + 12, 24)
            items.append(dict(side=side, item_id=iid, count=cnt,
                              uid=uid, refine=refine, name=name))
            off += 36
    return items


def recv_trade_state(c):
    p = c.expect(0x00C9)
    partner = read_fixed(p, 0, 24)
    my_zeny, other_zeny = struct.unpack_from("<II", p, 24)
    my_lock, other_lock, count = p[32], p[33], p[34]
    items = parse_entry_records(p, 35, count)
    print(f"    trade state partner={partner} my_zeny={my_zeny} "
          f"other_zeny={other_zeny} locks={my_lock}/{other_lock} "
          f"items={items}")
    return dict(partner=partner, my_zeny=my_zeny,
                other_zeny=other_zeny, my_lock=my_lock,
                other_lock=other_lock, items=items)


def trade_op(c, op, target="", item_id=0, count=0, uid=0, zeny=0,
             state=True, status=True):
    c.send(0x00C7, struct.pack("<B", op) + s_fixed(target, 24)
           + struct.pack("<IHII", item_id, count, uid, zeny))
    p = c.expect(0x00C8)
    ok, code, rop, my_zeny = struct.unpack_from("<BBBI", p, 0)
    partner = read_fixed(p, 7, 24)
    print(f"    trade op={op} ok={ok} code={code} zeny={my_zeny} "
          f"partner={partner}")
    assert rop == op
    result = dict(ok=ok, code=code, zeny=my_zeny, partner=partner)
    if state:
        result["state"] = recv_trade_state(c)
    if status and ok:
        c.status = recv_status(c)
    return result


def vending_op(c, op, name="", item_id=0, count=0, uid=0, price=0,
               seller_id=0, follow=None):
    c.send(0x00CA, struct.pack("<B", op) + s_fixed(name, 32)
           + struct.pack("<IHIII", item_id, count, uid, price,
                         seller_id))
    p = c.expect(0x00CB)
    ok, code, rop, zeny, total = struct.unpack("<BB BII".replace(" ", ""), p)
    print(f"    vending op={op} ok={ok} code={code} zeny={zeny} "
          f"total={total}")
    assert rop == op
    result = dict(ok=ok, code=code, zeny=zeny, total=total)
    if follow == "shops":
        p = c.expect(0x00CC)
        count_shops = p[0]
        shops = []
        off = 1
        for _ in range(count_shops):
            sid = struct.unpack_from("<I", p, off)[0]
            sname = read_fixed(p, off + 4, 24)
            title = read_fixed(p, off + 28, 32)
            smap = read_fixed(p, off + 60, 16)
            x, y = struct.unpack_from("<HH", p, off + 76)
            shops.append(dict(seller_id=sid, name=sname, title=title,
                              map=smap, x=x, y=y,
                              item_count=p[off + 80]))
            off += 81
        print(f"    shops={shops}")
        result["shops"] = shops
    elif follow == "items":
        p = c.expect(0x00CD)
        sid = struct.unpack_from("<I", p, 0)[0]
        sname = read_fixed(p, 4, 24)
        title = read_fixed(p, 28, 32)
        cnt = p[60]
        items = parse_entry_records(p, 61, cnt, with_price=True)
        print(f"    shop items seller={sid} {sname} {title} {items}")
        result["shop"] = dict(seller_id=sid, name=sname,
                              title=title, items=items)
    if ok:
        c.status = recv_status(c)
    return result


def auction_op(c, op, auction_id=0, item_id=0, count=0, uid=0,
               arg=0, arg2=0, follow_list=False):
    """拍賣 0x00d8 -> 0x00d9（+0x00da 清單）。"""
    c.send(0x00D8, struct.pack("<BIIHIII", op, auction_id, item_id,
                               count, uid, arg, arg2))
    p = c.expect(0x00D9)
    ok, code, rop, aid, value, zeny = struct.unpack("<BBBIII", p)
    print(f"    auction op={op} ok={ok} code={code} id={aid} "
          f"value={value} zeny={zeny}")
    assert rop == op
    result = dict(ok=ok, code=code, auction_id=aid, value=value,
                  zeny=zeny)
    if follow_list:
        p = c.expect(0x00DA)
        cnt = p[0]
        auctions = []
        off = 1
        for _ in range(cnt):
            aid2, seller_id = struct.unpack_from("<II", p, off)
            seller = read_fixed(p, off + 8, 24)
            iid, icnt, uid2 = struct.unpack_from("<IHI", p, off + 32)
            cur, buyout, bidder, ends = struct.unpack_from(
                "<IIII", p, off + 42)
            auctions.append(dict(
                auction_id=aid2, seller_id=seller_id, seller=seller,
                item_id=iid, count=icnt, uid=uid2,
                current_price=cur, buyout_price=buyout,
                bidder_id=bidder, ends=ends,
                name=read_fixed(p, off + 58, 24)))
            off += 82
        print(f"    auctions={auctions}")
        result["auctions"] = auctions
    if ok and op != 5:
        c.status = recv_status(c)
    return result


def mail_op(c, op, mail_id=0, target="", title="", body="",
            item_id=0, count=0, uid=0, zeny=0, follow=None):
    c.send(0x00CE, struct.pack("<BI", op, mail_id)
           + s_fixed(target, 24) + s_fixed(title, 32)
           + s_fixed(body, 64)
           + struct.pack("<IHII", item_id, count, uid, zeny))
    p = c.expect(0x00CF)
    ok, code, rop, mid, my_zeny = struct.unpack("<BB BII".replace(" ", ""), p)
    print(f"    mail op={op} ok={ok} code={code} mail={mid} "
          f"zeny={my_zeny}")
    assert rop == op
    result = dict(ok=ok, code=code, mail_id=mid, zeny=my_zeny)
    if follow == "inbox":
        p = c.expect(0x00D0)
        cnt = p[0]
        mails = []
        off = 1
        for _ in range(cnt):
            mid2 = struct.unpack_from("<I", p, off)[0]
            frm = read_fixed(p, off + 4, 24)
            ttl = read_fixed(p, off + 28, 32)
            mzeny = struct.unpack_from("<I", p, off + 60)[0]
            mails.append(dict(mail_id=mid2, **{"from": frm},
                              title=ttl, zeny=mzeny,
                              item_count=p[off + 64],
                              read=p[off + 65]))
            off += 74
        print(f"    inbox={mails}")
        result["mails"] = mails
    elif follow == "detail":
        p = c.expect(0x00D1)
        mid2 = struct.unpack_from("<I", p, 0)[0]
        frm = read_fixed(p, 4, 24)
        ttl = read_fixed(p, 28, 32)
        bdy = read_fixed(p, 60, 64)
        mzeny = struct.unpack_from("<I", p, 124)[0]
        cnt = p[128]
        items = []
        off = 129
        for _ in range(cnt):
            iid, icnt, uid2, refine = struct.unpack_from(
                "<IHIB", p, off)
            items.append(dict(item_id=iid, count=icnt, uid=uid2,
                              refine=refine,
                              name=read_fixed(p, off + 11, 24)))
            off += 35
        print(f"    mail detail id={mid2} from={frm} title={ttl} "
              f"body={bdy} zeny={mzeny} items={items}")
        result["detail"] = dict(mail_id=mid2, title=ttl, body=bdy,
                                zeny=mzeny, items=items)
    if ok:
        c.status = recv_status(c)
    return result


def parse_family_state(p):
    """0x00d4: count + records(kind B, value I, name s24, text s32)."""
    cnt = p[0]
    records = []
    off = 1
    for _ in range(cnt):
        kind = p[off]
        value = struct.unpack_from("<I", p, off + 1)[0]
        records.append(dict(kind=kind, value=value,
                            name=read_fixed(p, off + 5, 24),
                            text=read_fixed(p, off + 29, 32)))
        off += 61
    return records


def family_op(c, op, target="", arg=0, arg2=0, follow_state=False):
    """0x00d2 family/pet op -> 0x00d3 result (+0x00d4 state)."""
    c.send(0x00D2, struct.pack("<B", op) + s_fixed(target, 24)
           + struct.pack("<II", arg, arg2))
    p = c.expect(0x00D3)
    ok, code, rop, value, zeny = struct.unpack("<BBBII", p)
    print(f"    family op={op} ok={ok} code={code} value={value}")
    assert rop == op
    result = dict(ok=ok, code=code, value=value, zeny=zeny)
    if follow_state:
        result["state"] = parse_family_state(c.expect(0x00D4))
    return result


def service_op(c, op, name="", arg=0, arg2=0, follow_list=False):
    """service_d 封包 0x00d5 -> 0x00d6（+0x00d7 清單）。

    op 1 銀行查詢 2 存款 3 提款 4 點數查詢 5 cashshop 目錄
    6 cashshop 購買(arg item_id, arg2 數量）。成功且 op
    2/3/6 時 server 先推 0x00a8 狀態再回結果。"""
    c.send(0x00D5, struct.pack("<B", op) + s_fixed(name, 24)
           + struct.pack("<II", arg, arg2))
    cmd, p = c.expect_any({0x00A8, 0x00D6})
    if cmd == 0x00A8:
        p = c.expect(0x00D6)
    ok, code, rop, value, value2, zeny = struct.unpack(
        "<BBBIII", p)
    print(f"    service op={op} ok={ok} code={code} "
          f"value={value} value2={value2} zeny={zeny}")
    assert rop == op
    result = dict(ok=ok, code=code, value=value,
                  value2=value2, zeny=zeny)
    if follow_list:
        p = c.expect(0x00D7)
        count = p[0]
        records = []
        off = 1
        for _ in range(count):
            kind, v1, v2 = struct.unpack_from("<BII", p, off)
            records.append(dict(
                kind=kind, value=v1, value2=v2,
                name=read_fixed(p, off + 9, 24),
                text=read_fixed(p, off + 33, 32)))
            off += 65
        print(f"    service list={records}")
        result["records"] = records
    return result


def attack_once(c, target_id):
    """普攻一次，回該次傷害（跳過反擊/掉落等交錯封包）。"""
    c.send(0x0089, struct.pack("<I", target_id))
    deadline = time.time() + 10
    while time.time() < deadline:
        cmd, payload = c.recv_packet()
        if c.is_crier(cmd, payload):
            continue
        if cmd == 0x008A:
            attacker, target, dmg, thp, dead = struct.unpack(
                "<IIHHB", payload)
            if target == target_id and dmg > 0:
                print(f"    attack dmg={dmg} target_hp={thp}")
                return dmg, thp
    raise AssertionError("no damaging attack result seen")



def wait_poring_spawn(c, timeout=20.0):
    """等波利重生 spawn（0x0078 Poring）回 entity id。"""
    deadline = time.time() + timeout
    c.sock.settimeout(timeout)
    try:
        while time.time() < deadline:
            cmd, payload = c.recv_packet()
            if cmd == 0x0078 and len(payload) >= 32:
                eid = struct.unpack_from("<I", payload, 0)[0]
                if read_fixed(payload, 8, 24) == "Poring":
                    return eid
    except (socket.timeout, TimeoutError):
        pass
    finally:
        c.sock.settimeout(5)
    raise AssertionError("Poring respawn spawn not seen")

DATA_FILE = "mudlib/data/accounts.o"
SCRIPT_DATA_FILE = "mudlib/data/script_d.o"
SOCIAL_FILE = "mudlib/data/social.o"
WOE_FILE = "mudlib/data/woe.o"
TRADE_FILE = "mudlib/data/trade.o"
PET_FILE = "mudlib/data/pet.o"
SERVICE_FILE = "mudlib/data/service.o"
INSTANCE_FILE = "mudlib/data/instance.o"
# journal+snapshot store files (account_d/instance_d persistence);
# isolate them too (instance cooldown survives restarts by design)
STORE_FILES = ["mudlib/data/accounts.journal",
               "mudlib/data/accounts.snapshot",
               "mudlib/data/instance.journal",
               "mudlib/data/instance.snapshot"]


def start_driver(dll):
    # NEOLITH_BIN: run a published native binary directly (no dotnet host).
    native = os.environ.get("NEOLITH_BIN")
    cmd = [native] if native else ["/home/hatch/workspace/.dotnet/dotnet", dll]
    proc = subprocess.Popen(
        cmd + ["-f", "mudlib/config.mmorpg"],
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    deadline = time.time() + 15
    while True:
        if proc.poll() is not None:
            raise RuntimeError("driver exited early:\n" + proc.stdout.read())
        try:
            socket.create_connection(("127.0.0.1", LOGIN_PORT), timeout=1).close()
            break
        except OSError:
            if time.time() > deadline:
                raise RuntimeError("driver did not start listening")
            time.sleep(0.2)
    return proc


def stop_driver(proc):
    proc.terminate()
    try:
        out, _ = proc.communicate(timeout=5)
    except subprocess.TimeoutExpired:
        proc.kill()
        out, _ = proc.communicate()
    print("--- driver output ---")
    print(out)
    return out


def main():
    dll = sys.argv[1] if len(sys.argv) > 1 else \
        "/home/hatch/workspace/.tools/neolith-sharp.dll"
    # isolate persistence: back up any existing account save, start clean
    backup = None
    if os.path.exists(DATA_FILE):
        backup = DATA_FILE + ".e2e-backup"
        shutil.move(DATA_FILE, backup)
    script_backup = None
    if os.path.exists(SCRIPT_DATA_FILE):
        script_backup = SCRIPT_DATA_FILE + ".e2e-backup"
        shutil.move(SCRIPT_DATA_FILE, script_backup)
    social_backup = None
    if os.path.exists(SOCIAL_FILE):
        social_backup = SOCIAL_FILE + ".e2e-backup"
        shutil.move(SOCIAL_FILE, social_backup)
    woe_backup = None
    if os.path.exists(WOE_FILE):
        woe_backup = WOE_FILE + ".e2e-backup"
        shutil.move(WOE_FILE, woe_backup)
    trade_backup = None
    if os.path.exists(TRADE_FILE):
        trade_backup = TRADE_FILE + ".e2e-backup"
        shutil.move(TRADE_FILE, trade_backup)
    pet_backup = None
    if os.path.exists(PET_FILE):
        pet_backup = PET_FILE + ".e2e-backup"
        shutil.move(PET_FILE, pet_backup)
    service_backup = None
    if os.path.exists(SERVICE_FILE):
        service_backup = SERVICE_FILE + ".e2e-backup"
        shutil.move(SERVICE_FILE, service_backup)
    instance_backup = None
    if os.path.exists(INSTANCE_FILE):
        instance_backup = INSTANCE_FILE + ".e2e-backup"
        shutil.move(INSTANCE_FILE, instance_backup)
    store_backups = {}
    for path in STORE_FILES:
        if os.path.exists(path):
            store_backups[path] = path + ".e2e-backup"
            shutil.move(path, store_backups[path])
    proc = start_driver(dll)
    try:

        # bad password is refused
        print("[login] bad password")
        c = Client(LOGIN_PORT)
        c.send(0x0064, struct.pack("<I", 1) + s_fixed("hero", 24)
               + s_fixed("wrong", 24))
        assert c.expect(0x006A) == b"\x01"
        c.close()

        # client 1: hero through the full flow
        auth, account_id, login2, sex = login("hero", "secret")
        # multi-char: seed has Hero+Knight; create a third character
        c, chars = char_enter(auth, account_id, login2, sex)
        assert [ch["name"] for ch in chars] == ["Hero", "Knight"], chars
        assert [ch for ch in chars
                if ch["name"] == "Knight"][0]["job"] == 7, chars
        c.send(0x0067, s_fixed("Tester", 24) + struct.pack("<HB", 1, 2))
        chars = parse_char_list(c.expect(0x006B))
        assert [ch["name"] for ch in chars] == ["Hero", "Knight", "Tester"]
        c.close()
        char_id, x, y, mport, token = char_select(auth, account_id, login2, sex)
        hero, hx, hy = map_enter(auth, account_id, char_id, sex, mport, token)
        # NPC Poring is in view, then our own spawn broadcast
        npc_id, npc_name, npc_x, npc_y = recv_spawn(hero)
        assert npc_name == "Poring"
        self_id, self_name, _, _ = recv_spawn(hero)
        assert self_id == char_id and self_name == "Hero"

        # client 2: mage enters nearby; both sides see each other spawn
        auth2, account2, login2b, sex2 = login("mage", "secret")
        char2, _, _, mport2, token2 = char_select(auth2, account2, login2b, sex2)
        mage, mx, my = map_enter(auth2, account2, char2, sex2, mport2, token2)
        seen = {recv_spawn(mage)[1] for _ in range(3)}  # poring, hero, self
        assert seen == {"Poring", "Hero", "Mage"}, seen
        assert recv_spawn(hero)[1] == "Mage"

        # hero moves; both clients get the AOI move broadcast
        print("[map] hero moves")
        hero.send(0x0085, struct.pack("<HH", hx + 3, hy))
        for client in (hero, mage):
            p = client.expect(0x0086)
            entity_id, nx, ny = struct.unpack("<IHH", p)
            assert entity_id == char_id and (nx, ny) == (hx + 3, hy)

        # moving into the wall is rejected with a position correction
        print("[map] hero moves into wall (rejected)")
        hero.send(0x0085, struct.pack("<HH", 60, 10))
        p = hero.expect(0x0086)
        entity_id, nx, ny = struct.unpack("<IHH", p)
        assert (nx, ny) == (hx + 3, hy), (nx, ny)

        # chat broadcast within AOI
        print("[map] mage chats")
        text = b"hello prontera"
        mage.send(0x008C, struct.pack("<H", len(text)) + text)
        for client in (hero, mage):
            p = client.expect(0x008D)
            entity_id, tlen = struct.unpack_from("<IH", p, 0)
            assert entity_id == char2 and p[6:6 + tlen] == text

        # quest: accept Poring Trouble (7001, kill 2) from Quest Guide;
        # OnInit greeting/counters and OnPCLogin count are observable
        print("[map] talk to Quest Guide (accept quest 7001)")
        counters, branch = talk_quest_guide(hero)
        assert counters["init"] == 1, counters
        assert counters["logins"] >= 2, counters  # hero + mage entered
        assert counters["touches"] == 0, counters
        # OnTimer2000 announce reaches players on the NPC's map
        assert hero.wait_crier(), "no OnTimer crier broadcast"
        quests = quest_list(hero)
        assert quests == [dict(quest_id=7001, state=0, progress=0,
                               goal=2, title="Poring Trouble",
                               target="PORING", reward_exp=300,
                               reward_zeny=200)], quests

        # shop stock from npc script + item_db prices (price -1 -> Buy)
        print("[map] shop query Tool Dealer")
        hero.send(0x0090, s_fixed("Tool Dealer", 24))
        p = hero.expect(0x0091)
        count = p[0]
        items = []
        off = 1
        for _ in range(count):
            item_id, price = struct.unpack_from("<II", p, off)
            items.append((item_id, price, read_fixed(p, off + 8, 24)))
            off += 32
        print(f"    shop items={items}")
        assert items == [(501, 10, "紅色藥水"), (601, 250, "蒼蠅翅膀"),
                         (512, 15, "蘋果"), (1101, 100, "短劍")], items

        # warp table from npc script warp lines
        print("[map] warp query")
        hero.send(0x0092)
        p = hero.expect(0x0093)
        count = p[0]
        warps = []
        off = 1
        for _ in range(count):
            name = read_fixed(p, off, 24)
            x, y = struct.unpack_from("<HH", p, off + 24)
            dest = read_fixed(p, off + 28, 16)
            dx, dy = struct.unpack_from("<HH", p, off + 44)
            warps.append((name, x, y, dest, dx, dy))
            off += 48
        print(f"    warps={warps}")
        assert warps == [("prt_south", 50, 8, "prt_fild08", 50, 90),
                         ("prt_north", 50, 92, "prt_fild01", 50, 10),
                         ("prt_west", 8, 50, "prt_fild00", 88, 50),
                         ("prt_east", 92, 50, "prt_fild06", 12, 50),
                         ("prt_castle", 88, 88, "prtg_cas01", 50, 92)], warps

        # hero attacks the Poring until it dies (combat batch + respawn);
        # hp 55 / BaseExp 150 / Jellopy drop all come from imported mob_db
        print("[map] hero attacks Poring")
        hero.send(0x0085, struct.pack("<HH", npc_x, npc_y))
        hero.expect(0x0086)
        assert hero.status == (100, 100, 30, 30), hero.status

        # skill list from skill_db + default learned set
        print("[map] skill list + cast Bash")
        skills = skill_list(hero)
        assert set(skills) == {1, 5, 25, 28}, skills
        assert skills[5]["level"] == 1 and skills[5]["sp_cost"] == 8
        assert skills[5]["cast_ms"] == 300
        assert skills[5]["cooldown_ms"] == 3000
        assert skills[5]["target_type"] == 1  # Attack
        assert skills[28]["sp_cost"] == 13 and skills[28]["range"] == 9
        assert skills[28]["cooldown_ms"] == 500  # AfterCastActDelay
        assert skills[28]["target_type"] == 2  # Support
        # refusals: unknown skill, passive skill, invalid targets
        assert cast(hero, 999, 1, npc_id)["code"] == 1
        assert cast(hero, 1, 1, 0)["code"] == 7
        assert cast(hero, 5, 1, char_id)["code"] == 4
        assert cast(hero, 28, 1, 9999)["code"] == 4
        # Bash: cast time, combat-batch damage, mob counterattack,
        # result + status; SP 30 -> 22
        hero.send(0x00A6, struct.pack("<IHIHH", 5, 1, npc_id, 0, 0))
        p = hero.expect(0x008A)
        atk, tgt, dmg, hp, is_dead = struct.unpack("<IIHHB", p)
        print(f"    bash dmg={dmg} poring_hp={hp}")
        assert tgt == npc_id and dmg > 0 and not is_dead
        p = hero.expect(0x008A)  # counterattack
        atk, tgt, dmg, hero_hp, is_dead = struct.unpack("<IIHHB", p)
        print(f"    counter dmg={dmg} hero_hp={hero_hp}")
        assert atk == npc_id and tgt == char_id and hero_hp <= 100
        r = recv_cast_result(hero)
        assert r["ok"] == 1 and r["amount"] > 0 and r["sp"] == 22, r
        assert recv_status(hero) == (hero_hp, 100, 22, 30)
        # immediate recast refused by cooldown, SP untouched
        r = cast(hero, 5, 1, npc_id)
        assert r["code"] == 3 and r["cooldown_ms"] > 0 and r["sp"] == 22, r

        dead = False
        for _ in range(10):
            hero.send(0x0089, struct.pack("<I", npc_id))
            p = hero.expect(0x008A)
            atk, tgt, dmg, hp, is_dead = struct.unpack("<IIHHB", p)
            print(f"    hit dmg={dmg} poring_hp={hp} dead={is_dead}")
            assert tgt == npc_id and dmg > 0
            if not is_dead:
                p = hero.expect(0x008A)  # counterattack
                atk, tgt, dmg, hero_hp, _ = struct.unpack("<IIHHB", p)
                assert atk == npc_id and tgt == char_id
            if is_dead:
                dead = True
                p = hero.expect(0x0080)
                assert struct.unpack_from("<I", p, 0)[0] == npc_id
                # kill reward: exp only; the deterministic drop
                # (drop_seed 5 -> Jellopy, Renewal drop factor applied)
                # lands as a ground item entity
                p = hero.expect(0x008B)
                base_exp, job_exp, total_exp, item_id = \
                    struct.unpack_from("<IIII", p, 0)
                print(f"    reward base_exp={base_exp} job_exp={job_exp} "
                      f"total={total_exp}")
                # Renewal 等級差修正：Hero lv10 打 Poring lv1，差 -9
                # -> 95%，150*95/100=142、40*95/100=38
                assert (base_exp, job_exp, total_exp) == (142, 38, 142)
                assert item_id == 0  # ground mode: no direct-to-bag item
                ground_id, item_id, count, gx, gy, name = \
                    recv_ground_spawn(hero)
                assert (item_id, count, name) == (909, 1, "黏稠液體")
                # mage in AOI sees the same ground spawn broadcast
                # (behind the combat/move broadcasts queued for her)
                mp = mage.expect_skip(0x00A1, {0x0086, 0x008A, 0x0080,
                                               0x0078})
                assert struct.unpack_from("<I", mp, 0)[0] == ground_id
                # quest Drops: 7001 rolls a Blue Potion off the Poring
                # (Rate 10000 sample, Count cap 1) straight to the bag
                p = hero.expect(0x008B)
                q_base, q_job, q_total, q_item = \
                    struct.unpack_from("<IIII", p, 0)
                q_count = struct.unpack_from("<H", p, 16)[0]
                print(f"    quest drop item={q_item} count={q_count}")
                assert (q_base, q_item, q_count) == (0, 505, 1), p.hex()
                break
        assert dead, "Poring did not die"

        # loot competition: mage cannot take hero's drop during the
        # killer-protection window (code 4), hero walks onto it and
        # picks it up, both see the ground despawn, and mage's retry
        # finds it gone (code 1)
        print("[map] ground drop pickup (competition)")
        assert pickup(mage, ground_id) == (0, 4, 909, 0)
        hero.send(0x0085, struct.pack("<HH", gx, gy))
        p = hero.expect(0x0086)
        assert struct.unpack("<IHH", p)[1:] == (gx, gy)
        assert pickup(hero, ground_id) == (1, 0, 909, 1)
        assert recv_ground_despawn(hero) == (ground_id, 0)
        assert recv_ground_despawn(mage) == (ground_id, 0)
        assert pickup(mage, ground_id) == (0, 1, 0, 0)

        # quest kill counting: first Poring advanced 7001 to 1/2
        quests = quest_list(hero)
        assert quests[0]["state"] == 0 and quests[0]["progress"] == 1, \
            quests

        # mage disconnects; hero sees despawn
        print("[map] mage disconnects")
        mage.close()
        p = hero.expect(0x0080)
        entity_id, reason = struct.unpack("<IB", p)
        assert entity_id == char2

        # Heal self: hp back to full, SP 22 -> 9; immediate recast
        # hits the after-cast delay, and once that expires the SP
        # cost (13) exceeds the remaining pool (9)
        print("[map] cast Heal")
        r = cast(hero, 28, 1, 0)
        assert r["ok"] == 1 and r["hp"] == 100 and r["sp"] == 9, r
        assert r["amount"] == 100 - hero_hp, (r, hero_hp)
        assert recv_status(hero) == (100, 100, 9, 30)
        assert cast(hero, 28, 1, 0)["code"] == 3
        time.sleep(1.1)
        r = cast(hero, 28, 1, 0)
        assert r["code"] == 2 and r["sp"] == 9, r

        # move somewhere distinctive; position must persist over restart
        hero.send(0x0085, struct.pack("<HH", 55, 55))
        hero.expect(0x0086)
        hero.close()
        out = stop_driver(proc)
        proc = None
        assert "[resource] items=89 mobs=24 skills=106 quests=6 warps=28 " \
               "shops=10 spawns=43 scripts=31 skill_trees=182" in out, out
        assert "quest drop Blue_Potion" in out, out
        assert "event Quest Guide OnInit -> ended" in out, out
        assert "quest 7001 progress 1/2" in out, out
        assert "spawned Poring id=2001 hp=55" in out, out
        assert "[map] prt_maze01 100x100" in out, out
        assert "[map] prt_fild00 100x100" in out, out
        assert "[map] lasagna 100x100" in out, out
        assert os.path.exists(DATA_FILE), "account save file not written"

        print("[restart] driver restart, data must survive")
        proc = start_driver(dll)
        auth, account_id, login2, sex = login("hero", "secret")
        c, chars = char_enter(auth, account_id, login2, sex)
        names = [ch["name"] for ch in chars]
        assert "Tester" in names, names
        hero_char = [ch for ch in chars if ch["name"] == "Hero"][0]
        assert (hero_char["x"], hero_char["y"]) == (55, 55), hero_char
        # delete the created character again (delete flow)
        slot = [ch["slot"] for ch in chars if ch["name"] == "Tester"][0]
        c.send(0x0068, struct.pack("<B", slot))
        chars = parse_char_list(c.expect(0x006B))
        assert "Tester" not in [ch["name"] for ch in chars]
        c.close()

        # exp + inventory persisted: second kill totals 284 exp, 2 Jellopy
        print("[restart] re-enter map, kill Poring again")
        char_id, x, y, mport, token = char_select(auth, account_id, login2, sex)
        hero, hx, hy = map_enter(auth, account_id, char_id, sex, mport, token)
        npc_id, npc_name, npc_x, npc_y = recv_spawn(hero)
        assert npc_name == "Poring"
        recv_spawn(hero)  # self
        # hp/sp and learned skills persisted over the restart
        assert hero.status == (100, 100, 9, 30), hero.status
        assert skill_list(hero)[5]["level"] == 1
        # quest state survived the restart (active, 1/2)
        quests = quest_list(hero)
        assert quests[0]["state"] == 0 and quests[0]["progress"] == 1, \
            quests
        hero.send(0x0085, struct.pack("<HH", npc_x, npc_y))
        hero.expect(0x0086)
        for _ in range(10):
            hero.send(0x0089, struct.pack("<I", npc_id))
            p = hero.expect(0x008A)
            if not struct.unpack("<IIHHB", p)[4]:
                hero.expect(0x008A)  # counterattack
                continue
            if struct.unpack("<IIHHB", p)[4]:
                hero.expect(0x0080)
                p = hero.expect(0x008B)
                base_exp, job_exp, total_exp, item_id = \
                    struct.unpack_from("<IIII", p, 0)
                print(f"    reward total={total_exp}")
                assert (base_exp, total_exp, item_id) == (142, 284, 0)
                ground_id, item_id, count, gx, gy, name = \
                    recv_ground_spawn(hero)
                assert (item_id, count, name) == (909, 1, "黏稠液體")
                hero.send(0x0085, struct.pack("<HH", gx, gy))
                hero.expect(0x0086)
                # bag persisted over restart: second Jellopy makes x2
                assert pickup(hero, ground_id) == (1, 0, 909, 2)
                assert recv_ground_despawn(hero) == (ground_id, 0)
                break
        else:
            raise AssertionError("Poring did not die after restart")

        # second kill met the objective; complete + claim the reward
        # (getitem 2 Red Potion, getexp 300, +200 zeny from the script)
        print("[map] quest objectives met, claim reward")
        quests = quest_list(hero)
        assert quests[0]["state"] == 1 and quests[0]["progress"] == 2, \
            quests
        counters, branch = talk_quest_guide(hero)
        assert counters["init"] == 2, counters  # OnInit ran again
        assert counters["ticks"] >= 1, counters  # OnTimer fired
        ticks_at_reward = counters["ticks"]
        assert branch.startswith("做得好！"), branch
        # getitem status: 2 Red Potion, zeny still 1000 at that point
        assert counters["statuses"][0] == (501, 2, 1000), counters
        quests = quest_list(hero)
        assert quests[0]["state"] == 2, quests  # completed
        assert hero.quest_updates >= 2, hero.quest_updates  # kill+complete

        # shop trade: zeny 1200 (1000 seed + 200 quest reward),
        # prices from npc line / item_db
        print("[map] shop trade")
        # buy 2 Red Potion @10 (shop price -1 -> item_db Buy)
        assert trade(hero, 0x0096, "Tool Dealer", 501, 2) == (1, 0, 4, 1180)
        # insufficient zeny: 100 Fly Wing @250
        assert trade(hero, 0x0096, "Tool Dealer", 601, 100) == (0, 2, 0, 1180)
        # Knife is not sold by Tool Dealer
        assert trade(hero, 0x0096, "Tool Dealer", 1201, 1) == (0, 1, 0, 1180)
        # sell 1 of 2 Jellopy @ item_db Sell 3 (Buy 6 / 2)
        assert trade(hero, 0x0097, "Tool Dealer", 909, 1) == (1, 0, 1, 1183)
        # sell more than owned / unknown shop
        assert trade(hero, 0x0097, "Tool Dealer", 909, 5) == (0, 4, 1, 1183)
        assert trade(hero, 0x0097, "Nope", 909, 1) == (0, 5, 1, 1183)

        # NPC dialogue: Guide script executes (mes/next/menu/getitem);
        # char variables GuideVisits/GuidePotion persist in the record
        print("[map] talk to Guide (free potion)")
        visits = talk_guide(hero, 1)
        assert visits == 1, visits
        p = hero.expect(0x009E)  # getitem status update
        item_id, count, zeny = struct.unpack_from("<IHI", p, 0)
        assert (item_id, count, zeny) == (501, 5, 1183), (item_id, count, zeny)
        assert recv_mes(hero) == "[嚮導]"
        assert recv_mes(hero) == \
            "這瓶紅色藥水送你。你現在有 x5。"
        kind, _ = recv_prompt(hero)
        assert kind == 2  # close
        dialogue_response(hero, 0)
        assert hero.expect(0x009D) == b"\x00"  # dialogue ended ok

        # second talk: visit counter advanced, choose Bye
        print("[map] talk to Guide again (bye)")
        visits = talk_guide(hero, 4)
        assert visits == 2, visits
        assert recv_mes(hero) == "[嚮導]"
        assert recv_mes(hero) == "下次見，路上小心。"
        kind, _ = recv_prompt(hero)
        assert kind == 2
        dialogue_response(hero, 0)
        assert hero.expect(0x009D) == b"\x00"

        # warp south by walking onto the warp cell (prt_south 50,8)
        print("[map] warp to prt_fild08 (walk-on)")
        hero.send(0x0085, struct.pack("<HH", 50, 8))
        hero.expect(0x0086)
        assert recv_warp_result(hero) == ("prt_fild08", 50, 90, 1)
        names = recv_spawns_until_self(hero, char_id)
        assert names.count("Poring") == 2, names  # field spawns
        # warp table: return warp + izlude warp (segment 2 towns)
        hero.send(0x0092)
        p = hero.expect(0x0093)
        warp_names = [read_fixed(p, 1 + 48 * i, 24)
                      for i in range(p[0])]
        assert warp_names == ["fild08_north", "fild08_izlude"], \
            warp_names

        # explicit warp-use packet back (landing cell is in its area)
        print("[map] warp back (packet)")
        hero.send(0x0094, s_fixed("fild08_north", 24))
        assert recv_warp_result(hero) == ("prontera", 50, 10, 1)
        recv_spawns_until_self(hero, char_id)

        # south again, settle in the field, restart there
        hero.send(0x0085, struct.pack("<HH", 50, 8))
        hero.expect(0x0086)
        assert recv_warp_result(hero) == ("prt_fild08", 50, 90, 1)
        recv_spawns_until_self(hero, char_id)
        hero.send(0x0085, struct.pack("<HH", 50, 84))
        p = hero.expect(0x0086)
        assert struct.unpack("<IHH", p)[1:] == (50, 84)
        hero.close()
        out = stop_driver(proc)
        proc = None
        assert "warped prontera -> prt_fild08" in out, out
        assert "bought Red_Potion x2" in out, out

        print("[restart] re-enter in prt_fild08, zeny/bag persisted")
        proc = start_driver(dll)
        auth, account_id, login2, sex = login("hero", "secret")
        c, chars = char_enter(auth, account_id, login2, sex)
        hero_char = [ch for ch in chars if ch["name"] == "Hero"][0]
        assert hero_char["map"] == "prt_fild08", hero_char
        assert (hero_char["x"], hero_char["y"]) == (50, 84), hero_char
        c.close()
        char_id, x, y, mport, token = char_select(auth, account_id, login2, sex)
        hero, hx, hy = map_enter(auth, account_id, char_id, sex, mport, token)
        assert (hx, hy) == (50, 84)
        names = recv_spawns_until_self(hero, char_id)
        assert "Poring" in names, names
        # zeny 1183 and 5 Red Potion (2 quest + 2 bought + 1 Guide)
        # survived; sell one @ Sell 5
        assert trade(hero, 0x0097, "Tool Dealer", 501, 1) == (1, 0, 4, 1188)
        # walk onto return warp cell -> prontera
        hero.send(0x0085, struct.pack("<HH", 50, 88))
        hero.expect(0x0086)
        assert recv_warp_result(hero) == ("prontera", 50, 10, 1)
        recv_spawns_until_self(hero, char_id)
        # completed quest state survived the restart too
        quests = quest_list(hero)
        assert quests[0]["state"] == 2 and quests[0]["progress"] == 2, \
            quests

        # OnTouch: walk next to Quest Guide (48,58) and get greeted;
        # leaving and returning inside the cooldown does not re-fire
        print("[map] OnTouch greeting + cooldown")
        hero.send(0x0085, struct.pack("<HH", 49, 58))
        hero.expect(0x0086)
        assert recv_mes(hero) == "[委託嚮導]"
        touch_line = recv_mes(hero)
        assert touch_line.startswith("小心波利，Hero！"), \
            touch_line
        hero.send(0x0085, struct.pack("<HH", 55, 55))
        hero.expect(0x0086)
        hero.send(0x0085, struct.pack("<HH", 49, 58))
        hero.expect(0x0086)
        # no second greeting: the quest list answer comes first
        quests = quest_list(hero)
        assert quests[0]["state"] == 2, quests
        # OnTimer keeps firing in this boot too (crier broadcast)
        assert hero.wait_crier(), "no OnTimer crier broadcast (boot 3)"
        # counters: OnInit third boot, OnTimer kept ticking across
        # restarts (npc variables persist), touch was counted
        counters, branch = talk_quest_guide(hero)
        assert counters["init"] == 3, counters
        assert counters["ticks"] > ticks_at_reward, counters
        assert counters["touches"] >= 1, counters
        assert branch.startswith("謝謝你先前清掉了"), branch

        # script variables survived the restart: visit #3, potion
        # already claimed (GuidePotion char variable)
        print("[restart] talk to Guide (variables persisted)")
        visits = talk_guide(hero, 1)
        assert visits == 3, visits
        assert recv_mes(hero) == "[嚮導]"
        assert recv_mes(hero) == "你已經領過藥水了。"
        kind, _ = recv_prompt(hero)
        assert kind == 2
        dialogue_response(hero, 0)
        assert hero.expect(0x009D) == b"\x00"


        # skill tree learning: Magnum requires Bash 5 (code 2 first),
        # spend points up the tree; Pneuma is not in the Swordman
        # tree (code 1)
        print("[map] skill tree learn (Bash 5 -> Magnum)")
        assert learn(hero, 7) == (0, 2, 0, 10)
        for lv in range(2, 6):
            assert learn(hero, 5) == (1, 0, lv, 11 - lv)
        assert learn(hero, 7) == (1, 0, 1, 5)
        assert learn(hero, 25)[1] == 1
        assert skill_list(hero)[7]["level"] == 1

        # buy + equip a Sword: attack bonus from item_db Attack,
        # unequip drops it, re-equip restores it
        print("[map] buy + equip Sword")
        assert trade(hero, 0x0096, "Tool Dealer", 1101, 1) == \
            (1, 0, 1, 1088)
        assert equip(hero, 1101, 1) == (1, 0, 25, 0)
        assert equip(hero, 1101, 0) == (1, 0, 0, 0)
        assert equip(hero, 1101, 1) == (1, 0, 25, 0)
        assert equip(hero, 501, 1)[1] == 2  # potion not equipable

        # EquipScript/bonus: buy the sample bonus gear, equip both;
        # stats/pools in the equip result come from bonus declarations
        print("[map] EquipScript bonus gear")
        assert trade(hero, 0x0096, "Weapon Dealer", 30002, 1) == \
            (1, 0, 1, 588)
        assert trade(hero, 0x0096, "Weapon Dealer", 30003, 1) == \
            (1, 0, 1, 188)
        assert equip(hero, 30002, 1) == (1, 0, 22, 0)
        assert hero.last_equip["str"] == 20, hero.last_equip
        assert equip(hero, 30003, 1) == (1, 0, 22, 4)
        assert hero.last_equip["max_hp"] == 40, hero.last_equip
        assert hero.last_equip["max_sp"] == 10, hero.last_equip
        assert hero.last_equip["vit"] == 17, hero.last_equip
        assert hero.last_equip["hit"] == 3, hero.last_equip
        assert hero.last_equip["critical"] == 5, hero.last_equip
        assert hero.status[1] == 140 and hero.status[3] == 40, hero.status
        # unequip ends bonuses (pools clamp), plain Sword back on
        assert equip(hero, 30003, 0) == (1, 0, 22, 0)
        assert hero.status[1] == 100 and hero.status[3] == 30, hero.status
        assert equip(hero, 30002, 0) == (1, 0, 0, 0)
        assert hero.last_equip["str"] == 15, hero.last_equip
        assert equip(hero, 1101, 1) == (1, 0, 25, 0)

        # item Script: the quest-drop Blue Potion runs
        # itemheal 0,rand(60,80) and refills SP 9 -> 30, consumed;
        # a second use finds none left
        print("[map] use Blue Potion (item Script)")
        ok, code, count, hp, sp = use_item(hero, 505)
        assert (ok, code, count, sp) == (1, 0, 0, 30) and hp > 90, \
            (ok, code, count, hp, sp)
        assert use_item(hero, 505)[1] == 2
        assert use_item(hero, 909)[1] == 3  # Jellopy has no Script

        # splash skill: warp to the field, stand on the two Porings
        # (45,85), Magnum Break hits both in one batch. Sword off
        # first so they survive (no reward packet flood).
        print("[map] Magnum Break splash (two Porings)")
        assert equip(hero, 1101, 0) == (1, 0, 0, 0)
        hero.send(0x0085, struct.pack("<HH", 50, 8))
        hero.expect(0x0086)
        assert recv_warp_result(hero) == ("prt_fild08", 50, 90, 1)
        names = recv_spawns_until_self(hero, char_id)
        assert names.count("Poring") == 2, names
        hero.send(0x0085, struct.pack("<HH", 45, 85))
        hero.expect(0x0086)
        hero.send(0x00A6, struct.pack("<IHIHH", 7, 1, 0, 0, 0))
        hits = []
        for _ in range(2):
            p = hero.expect(0x008A)
            atk, tgt, dmg, hp, is_dead = struct.unpack("<IIHHB", p)
            hits.append((tgt, dmg, hp, is_dead))
        print(f"    magnum hits={hits}")
        assert len({h[0] for h in hits}) == 2, hits
        assert all(h[1] > 0 and not h[3] for h in hits), hits
        # 屬性相剋傷害差異：怒爆火屬性打水屬性波利倍率 90%
        # （段C attr_fix 逐值，舊骨架 50%），同攻擊池的
        # 無屬性狂擊約 29 傷，怒爆每隻應略低
        assert all(h[1] <= 28 for h in hits), hits
        r = recv_cast_result(hero)
        assert r["ok"] == 1 and r["amount"] == sum(h[1] for h in hits), r
        assert r["sp"] == 25, r
        recv_status(hero)

        # ground skill: Pneuma zone at the caster's cell
        print("[map] Pneuma ground zone")
        hero.send(0x00A6, struct.pack("<IHIHH", 25, 1, 0, 45, 85))
        r = recv_cast_result(hero)
        assert r["ok"] == 1 and r["amount"] == 1 and r["sp"] == 15, r
        recv_status(hero)
        # ground cast onto a blocked cell is refused
        hero.send(0x00A6, struct.pack("<IHIHH", 25, 1, 0, 0, 0))
        r = recv_cast_result(hero)
        assert r["code"] in (4, 5), r

        # Red Potion item Script heals the hp lost earlier (96 -> 100)
        print("[map] Red Potion item Script")
        ok, code, count, hp, sp = use_item(hero, 501)
        assert ok == 1 and count == 3 and hp == 100, (ok, count, hp)
        # re-equip for the restart check
        assert equip(hero, 1101, 1) == (1, 0, 25, 0)
        hero.close()
        out = stop_driver(proc)
        proc = None
        assert "ground zone at 45,85" in out, out
        assert "learns SM_MAGNUM" in out, out
        assert "uses Blue_Potion" in out, out

        # restart: learned Magnum, skill points and worn Sword persist
        print("[restart] equipment + learned skills persisted")
        proc = start_driver(dll)
        auth, account_id, login2, sex = login("hero", "secret")
        char_id, x, y, mport, token = char_select(auth, account_id, login2, sex)
        hero, hx, hy = map_enter(auth, account_id, char_id, sex, mport, token)
        recv_spawns_until_self(hero, char_id)
        assert skill_list(hero)[7]["level"] == 1
        # still worn: unequip reports the bonus dropping to 0, and
        # re-equip restores +25 without re-buying
        assert equip(hero, 1101, 0) == (1, 0, 0, 0)
        assert equip(hero, 1101, 1) == (1, 0, 25, 0)
        # points persisted too: Magnum lv2 spends 5 -> 4
        assert learn(hero, 7) == (1, 0, 2, 4)
        # walk back to prontera for the unloaded-warp check below
        hero.send(0x0085, struct.pack("<HH", 50, 88))
        hero.expect(0x0086)
        assert recv_warp_result(hero) == ("prontera", 50, 10, 1)
        recv_spawns_until_self(hero, char_id)

        # new-map warp round trip: north gate -> prt_fild01 ->
        # prt_maze01 entrance -> back to prontera (回城)
        print("[map] warp round trip prt_fild01/prt_maze01")
        hero.send(0x0085, struct.pack("<HH", 50, 92))
        hero.expect(0x0086)
        assert recv_warp_result(hero) == ("prt_fild01", 50, 10, 1)
        recv_spawns_until_self(hero, char_id)
        hero.send(0x0092)
        p = hero.expect(0x0093)
        assert p[0] == 3, p[0]  # south/maze/northeast warps
        hero.send(0x0085, struct.pack("<HH", 50, 88))
        hero.expect(0x0086)
        assert recv_warp_result(hero) == ("prt_maze01", 50, 10, 1)
        recv_spawns_until_self(hero, char_id)
        hero.send(0x0085, struct.pack("<HH", 50, 8))
        hero.expect(0x0086)
        assert recv_warp_result(hero) == ("prt_fild01", 50, 86, 1)
        recv_spawns_until_self(hero, char_id)
        hero.send(0x0085, struct.pack("<HH", 50, 8))
        hero.expect(0x0086)
        assert recv_warp_result(hero) == ("prontera", 50, 90, 1)
        recv_spawns_until_self(hero, char_id)

        # death / respawn: unequip the Sword first and do not
        # fight back (renewal hard-defense pool: hero atk 20 vs
        # Scorpion def16 now deals ~19 a round and would kill
        # it first; the aggressive Scorpion + assist kin deal
        # ~10 a swing and kill the idle hero). Walk to the
        # Scorpion spawn (30,30) and wait for the AI kill.
        print("[map] death by Scorpion + respawn")
        assert equip(hero, 1101, 0) == (1, 0, 0, 0)
        hero.send(0x0085, struct.pack("<HH", 30, 30))
        while True:   # own move ack; wander broadcasts may interleave
            p = hero.expect(0x0086)
            entity_id, nx, ny = struct.unpack("<IHH", p)
            if entity_id == char_id:
                assert (nx, ny) == (30, 30), (nx, ny)
                break
        # active AI: the aggressive Scorpion chases and swings on its
        # own (in_range attack) without hero attacking first
        print("[map] aggressive Scorpion chase/attack (AI)")
        hero.sock.settimeout(6)
        ai_attack = None
        try:
            deadline = time.time() + 6
            while time.time() < deadline:
                cmd, payload = hero.recv_packet()
                if hero.is_crier(cmd, payload):
                    continue
                if cmd == 0x008A:
                    atk, tgt, dmg, hp, is_dead = \
                        struct.unpack("<IIHHB", payload)
                    if tgt == char_id and atk != char_id:
                        ai_attack = (atk, dmg, hp)
                        break
        finally:
            hero.sock.settimeout(5)
        assert ai_attack, "aggressive Scorpion never attacked"
        print(f"    ai attack from {ai_attack[0]} dmg={ai_attack[1]} "
              f"hero_hp={ai_attack[2]}")
        scorpion_id = ai_attack[0]
        rounds = 0
        exp_loss = None
        hero_dead = False
        hero.sock.settimeout(10)
        try:
            while rounds < 60 and not hero_dead:
                cmd, payload = hero.recv_packet()
                if hero.is_crier(cmd, payload):
                    continue
                if cmd != 0x008A:
                    continue
                atk, tgt, dmg, hp, is_dead = \
                    struct.unpack("<IIHHB", payload)
                if tgt != char_id or atk == char_id:
                    continue
                rounds += 1
                hero_dead = bool(is_dead)
                print(f"    ai swing {rounds}: dmg={dmg} "
                      f"hero_hp={hp} dead={hero_dead}")
        finally:
            hero.sock.settimeout(5)
        if hero_dead:
            p = hero.expect_skip(0x00B3, {0x0086, 0x008A})
            entity_id, killer_id, exp_loss = \
                struct.unpack_from("<III", p, 0)
            respawn_map = read_fixed(p, 12, 16)
            rx, ry = struct.unpack_from("<HH", p, 28)
            print(f"    death entity={entity_id} "
                  f"killer={killer_id} exp_loss={exp_loss} "
                  f"respawn={respawn_map} {rx},{ry}")
            assert entity_id == char_id
            assert killer_id != char_id
            assert exp_loss == 5, exp_loss  # 1% of 584 (142+142+300)
            assert (respawn_map, rx, ry) == ("prontera", 50, 50)
        else:
            raise AssertionError("hero did not die to Scorpion")
        print(f"    hero died after {rounds} rounds, "
              f"exp_loss={exp_loss}")

        # dead: move gets no 0x0086 ack (the next answer is the
        # respawn result; crier chat may interleave and is skipped
        # by expect_skip). Bad choice refused (code 2), then
        # choice 0 revives at the save point with full hp.
        hero.send(0x0085, struct.pack("<HH", 50, 50))
        hero.send(0x00B2, struct.pack("<B", 1))
        p = hero.expect_skip(0x00B4, set())
        ok, code = p[0], p[1]
        print(f"    respawn choice=1 -> ok={ok} code={code}")
        assert (ok, code) == (0, 2), (ok, code)
        hero.send(0x00B2, struct.pack("<B", 0))
        p = hero.expect_skip(0x00B4, set())
        ok, code = p[0], p[1]
        respawn_map = read_fixed(p, 2, 16)
        rx, ry, hp, max_hp = struct.unpack_from("<HHHH", p, 18)
        print(f"    respawn choice=0 -> ok={ok} code={code} "
              f"{respawn_map} {rx},{ry} hp={hp}/{max_hp}")
        assert (ok, code) == (1, 0), (ok, code)
        assert (respawn_map, rx, ry) == ("prontera", 50, 50)
        assert hp == max_hp == 100, (hp, max_hp)
        # surroundings spawn, own spawn broadcast last
        recv_spawns_until_self(hero, char_id)
        # respawning again while alive is refused (code 1)
        hero.send(0x00B2, struct.pack("<B", 0))
        p = hero.expect_skip(0x00B4, {0x0086, 0x0078})
        assert (p[0], p[1]) == (0, 1), (p[0], p[1])
        # movement works again after respawn
        hero.send(0x0085, struct.pack("<HH", 52, 50))
        while True:
            p = hero.expect(0x0086)
            entity_id, nx, ny = struct.unpack("<IHH", p)
            if entity_id == char_id:
                assert (nx, ny) == (52, 50), (nx, ny)
                break
        hero.close()

        # 繁中轉職流程：初心者找轉職官轉劍士（job 0 -> 1），
        # 並確認角色列表回報新職業。
        print("[map] 初心者轉職劍士（轉職官繁中對話）")
        auth, account_id, login2, sex = login("hero", "secret")
        c, chars = char_enter(auth, account_id, login2, sex)
        c.send(0x0067, s_fixed("Novice1", 24) + struct.pack("<HB", 0, 2))
        chars = parse_char_list(c.expect(0x006B))
        slot = [ch["slot"] for ch in chars
                if ch["name"] == "Novice1"][0]
        assert [ch for ch in chars
                if ch["name"] == "Novice1"][0]["job"] == 0
        c.close()
        nid, nx, ny, nport, ntoken = char_select(
            auth, account_id, login2, sex, slot=slot)
        novice, _, _ = map_enter(auth, account_id, nid, sex,
                                 nport, ntoken)
        recv_spawns_until_self(novice, nid)
        novice.send(0x0099, s_fixed("轉職官", 24))
        assert recv_mes(novice) == "[轉職官]"
        assert "初心者" in recv_mes(novice)
        assert "職業" in recv_mes(novice)
        kind, _ = recv_prompt(novice)
        assert kind == 1
        dialogue_response(novice, 0)
        kind, options = recv_prompt(novice)
        assert kind == 3
        assert options[:6] == ["劍士", "法師", "弓箭手", "服事",
                               "商人", "盜賊"], options
        dialogue_response(novice, 1)  # 劍士
        assert recv_mes(novice) == "[轉職官]"
        assert "恭喜轉職為劍士" in recv_mes(novice)
        kind, _ = recv_prompt(novice)
        dialogue_response(novice, 0)
        assert novice.expect(0x009D) == b"\x00"
        # 裝備職業限制：劍士買權杖（Jobs: Mage/Acolyte）裝不上
        print("[map] 裝備限制拒絕（劍士裝權杖）")
        assert trade(novice, 0x0096, "Weapon Dealer", 1601, 1) == \
            (1, 0, 1, 800)
        assert equip(novice, 1601, 1)[1] == 2
        # 增益技能真結算：學挑釁 x5 -> 霸體，施放不回 HP、扣 SP
        print("[map] 增益技能霸體（status 結算）")
        for lv in range(1, 6):
            assert learn(novice, 6)[0] == 1
        assert learn(novice, 8) == (1, 0, 1, 4)
        r = cast(novice, 8, 1, 0)
        assert r["ok"] == 1 and r["amount"] == 1, r
        assert r["hp"] == r["target_hp"] == 100 and r["sp"] == 12, r
        recv_status(novice)
        # 商店分工：箭矢商人買箭（明碼價 1z）+ 火箭矢
        print("[map] 箭矢商人買箭")
        assert trade(novice, 0x0096, "箭矢商人", 1750, 10) == \
            (1, 0, 10, 790)
        assert trade(novice, 0x0096, "箭矢商人", 1752, 5) == \
            (1, 0, 5, 775)
        # 急救術：初心者技能樹繼承學習 + 施放（小量回復）
        print("[map] 急救術施放")
        assert learn(novice, 142) == (1, 0, 1, 3)
        r = cast(novice, 142, 1, 0)
        assert r["ok"] == 1 and r["sp"] == 9, r
        recv_status(novice)
        # 二轉門檻：劍士 JobLevel 1 找轉職官被拒（需 40）
        print("[map] 二轉條件不足（JobLevel 門檻）")
        novice.send(0x0099, s_fixed("轉職官", 24))
        assert recv_mes(novice) == "[轉職官]"
        assert "條件不足" in recv_mes(novice)
        kind, _ = recv_prompt(novice)
        assert kind == 2
        dialogue_response(novice, 0)
        assert novice.expect(0x009D) == b"\x00"
        novice.close()
        c, chars = char_enter(auth, account_id, login2, sex)
        assert [ch for ch in chars
                if ch["name"] == "Novice1"][0]["job"] == 1, chars
        c.close()

        # ---- 段3：精煉/鑲卡/倉庫（Knight，zeny 1000 起）----
        # 安全值內必成路徑：短劍武器等級1安全+7，精煉+1..+3
        # 成功率皆 10000（確定性，不靠運氣）。
        print("[map] 精煉+3（安全值內）+ 鑲卡（Knight）")
        auth, account_id, login2, sex = login("hero", "secret")
        kid, kx, ky, kport, ktoken = char_select(
            auth, account_id, login2, sex, slot=1)  # Knight
        knight, _, _ = map_enter(auth, account_id, kid, sex,
                                 kport, ktoken)
        recv_spawns_until_self(knight, kid)
        assert trade(knight, 0x0096, "Weapon Dealer", 1101, 1) == \
            (1, 0, 1, 900)
        sword_uid = knight.last_trade_uid
        assert sword_uid > 0, "shop buy must return instance uid"
        insts = bag_instances(knight)
        assert [(i["uid"], i["item_id"], i["refine"])
                for i in insts] == [(sword_uid, 1101, 0)], insts
        assert trade(knight, 0x0096, "Weapon Dealer", 1010, 3) == \
            (1, 0, 3, 300)  # 鋁 Phracon x3 @200
        for lvl in (1, 2, 3):
            r = refine(knight, 1101, uid=sword_uid)
            assert r["uid"] == sword_uid, r
            assert r["ok"] == 1 and r["success"] == 1, r
            assert r["broken"] == 0 and r["refine"] == lvl, r
            assert r["rate"] == 10000, r  # 安全值內必成
            assert r["zeny"] == 300 - 50 * lvl, r
            assert r["ore"] == 3 - lvl, r
        # 精煉加成進結算：短劍 ATK 25 + 3級*2 = 31
        assert equip(knight, 1101, 1, uid=sword_uid) == (1, 0, 31, 0)
        assert knight.last_equip["uid"] == sword_uid
        assert knight.last_equip["refine"] == 3
        luk0 = knight.last_equip["luk"]
        # 鑲卡：雜貨商人買波利卡片（bLuk+2）鑲入短劍（3洞）
        assert trade(knight, 0x0096, "雜貨商人", 4001, 1) == \
            (1, 0, 1, 130)
        r = card_insert(knight, 1101, 4001, uid=sword_uid)
        assert r["ok"] == 1 and r["used"] == 1 and r["slots"] == 3, r
        assert r["uid"] == sword_uid, r
        assert equip(knight, 1101, 0) == (1, 0, 0, 0)
        assert equip(knight, 1101, 1) == (1, 0, 31, 0)
        assert knight.last_equip["luk"] == luk0 + 2, knight.last_equip

        # 倉庫實例：卸下短劍存入（uid/精煉/卡片保留）、領回穿上
        print("[map] 倉庫實例存取（Knight 短劍）")
        assert equip(knight, 1101, 0, uid=sword_uid) == (1, 0, 0, 0)
        r = storage_op(knight, 1)  # 開倉費 50（zeny 130->80）
        assert r["ok"] == 1 and r["zeny"] == 80, r
        capacity, items = storage_list(knight)
        assert items == [] and knight.last_storage_instances == []
        r = storage_op(knight, 2, 1101, 1, uid=sword_uid)
        assert r["ok"] == 1 and r["uid"] == sword_uid, r
        assert r["bag"] == 0 and r["stored"] == 1, r
        storage_list(knight)
        sinsts = knight.last_storage_instances
        assert [(i["uid"], i["refine"], i["cards"]) for i in sinsts] \
            == [(sword_uid, 3, 1)], sinsts
        r = storage_op(knight, 3, 1101, 1, uid=sword_uid)
        assert r["ok"] == 1 and r["uid"] == sword_uid, r
        storage_list(knight)
        assert knight.last_storage_instances == []
        assert equip(knight, 1101, 1, uid=sword_uid) == (1, 0, 31, 0)

        # 倉庫：存紅色藥水x2、領回x1（留x1給 Hero 驗證同帳號
        # 共享；倉庫 session 已開，後續開倉不重收費）
        print("[map] 倉庫存取（Knight 存入）")
        assert trade(knight, 0x0096, "Tool Dealer", 501, 2) == \
            (1, 0, 2, 60)
        r = storage_op(knight, 1)  # 開倉
        assert r["ok"] == 1 and r["zeny"] == 60, r
        capacity, items = storage_list(knight)
        assert capacity == 600 and items == [], (capacity, items)
        r = storage_op(knight, 2, 501, 2)  # 存入
        assert r["ok"] == 1 and r["bag"] == 0 and r["stored"] == 2, r
        capacity, items = storage_list(knight)
        assert items == [(501, 2, "紅色藥水")], items
        r = storage_op(knight, 3, 501, 1)  # 領出
        assert r["ok"] == 1 and r["bag"] == 1 and r["stored"] == 1, r
        capacity, items = storage_list(knight)
        assert items == [(501, 1, "紅色藥水")], items
        assert storage_op(knight, 4)["ok"] == 1  # 關倉
        knight.close()

        # ---- 段3：組隊經驗分享（Hero + Mage 雙 client）----
        print("[map] 組隊 + 經驗分享打波利（雙 client）")
        auth, account_id, login2, sex = login("hero", "secret")
        char_id, x, y, mport, token = char_select(
            auth, account_id, login2, sex)
        hero, hx, hy = map_enter(auth, account_id, char_id, sex,
                                 mport, token)
        poring_id = None
        for _ in range(8):
            eid, ename, ex, ey = recv_spawn(hero)
            if ename == "Poring":
                poring_id, px, py = eid, ex, ey
            if eid == char_id:
                break
        assert poring_id, "prontera Poring not in view"
        assert equip(hero, 1101, 1) == (1, 0, 25, 0)
        # 同帳號倉庫共享：Hero 開倉領出 Knight 存的紅色藥水
        print("[map] 倉庫同帳號共享（Hero 領出）")
        r = storage_op(hero, 1)
        assert r["ok"] == 1 and r["zeny"] == 138, r  # 188-50 開倉費
        capacity, items = storage_list(hero)
        assert items == [(501, 1, "紅色藥水")], items
        r = storage_op(hero, 3, 501, 1)
        assert r["ok"] == 1 and r["bag"] == 4 and r["stored"] == 0, r
        storage_list(hero)
        assert storage_op(hero, 4)["ok"] == 1

        auth2, account2, login2b, sex2 = login("mage", "secret")
        char2, _, _, mport2, token2 = char_select(
            auth2, account2, login2b, sex2)
        mage, mx, my = map_enter(auth2, account2, char2, sex2,
                                 mport2, token2)
        recv_spawns_until_self(mage, char2)
        assert recv_spawn(hero)[1] == "Mage"
        r = party_op(hero, 1, name="勇者隊")
        assert r["ok"] == 1 and r["party_id"] > 0, r
        info = party_info(hero)
        assert info["name"] == "勇者隊" and info["leader"] == "Hero"
        assert info["exp_share"] == 1, info
        assert [m["name"] for m in info["members"]] == ["Hero"], info
        r = party_op(hero, 2, target="Mage")  # 邀請
        assert r["ok"] == 1, r
        info = party_info(hero)  # invite also broadcasts the list
        assert [m["name"] for m in info["members"]] == ["Hero"], info
        p = mage.expect(0x008D)  # 組隊邀請聊天通知
        tlen = struct.unpack_from("<H", p, 4)[0]
        assert "組隊邀請" in p[6:6 + tlen].decode(), p
        r = party_op(mage, 3)  # 接受
        assert r["ok"] == 1, r
        for client in (mage, hero):
            info = party_info(client)
            assert info["exp_share"] == 1, info
            assert {m["name"] for m in info["members"]} == \
                {"Hero", "Mage"}, info
            assert all(m["online"] == 1 for m in info["members"]), info
        # Hero 打死波利：先套等級差修正 95%（142/38），
        # 經驗分享總量+20%均分，兩人各 base 142*120/100/2=85、
        # job 38*120/100/2=22
        hero.send(0x0085, struct.pack("<HH", px, py))
        hero.expect(0x0086)
        dead = False
        for _ in range(10):
            hero.send(0x0089, struct.pack("<I", poring_id))
            p = hero.expect(0x008A)
            atk, tgt, dmg, hp, is_dead = struct.unpack("<IIHHB", p)
            assert tgt == poring_id
            if not is_dead:
                hero.expect(0x008A)  # counterattack
                continue
            hero.expect(0x0080)
            p = hero.expect(0x008B)
            base_exp, job_exp = struct.unpack_from("<II", p, 0)
            print(f"    party reward hero base={base_exp} "
                  f"job={job_exp}")
            assert (base_exp, job_exp) == (85, 22), p.hex()
            dead = True
            break
        assert dead, "party Poring did not die"
        p = mage.expect_skip(0x008B, {0x008D})
        base_exp, job_exp, total_exp = struct.unpack_from(
            "<III", p, 0)
        print(f"    party reward mage base={base_exp} job={job_exp} "
              f"total={total_exp}")
        assert (base_exp, job_exp, total_exp) == (85, 22, 85), p.hex()
        assert party_op(hero, 5)["ok"] == 1  # Hero 離隊
        info = party_info(hero)
        assert info["party_id"] == 0 and info["members"] == [], info
        assert party_op(mage, 5)["ok"] == 1  # Mage 離隊（隊長移交後）
        party_info(mage)
        mage.close()

        # ---- 段3：吉芬 warp 往返 ----
        print("[map] 吉芬 warp 往返")
        hero.send(0x0085, struct.pack("<HH", 8, 50))  # prt_west
        hero.expect(0x0086)
        assert recv_warp_result(hero) == ("prt_fild00", 88, 50, 1)
        recv_spawns_until_self(hero, char_id)
        hero.send(0x0085, struct.pack("<HH", 8, 50))  # fild00_geffen
        hero.expect(0x0086)
        assert recv_warp_result(hero) == ("geffen", 90, 50, 1)
        recv_spawns_until_self(hero, char_id)
        hero.send(0x0090, s_fixed("吉芬道具商人", 24))
        p = hero.expect(0x0091)
        assert p[0] >= 1 and struct.unpack_from("<I", p, 1)[0] == 501
        hero.send(0x0085, struct.pack("<HH", 92, 50))  # geffen_east
        hero.expect(0x0086)
        assert recv_warp_result(hero) == ("prt_fild00", 10, 50, 1)
        recv_spawns_until_self(hero, char_id)
        hero.send(0x0085, struct.pack("<HH", 92, 50))  # fild00_east
        hero.expect(0x0086)
        assert recv_warp_result(hero) == ("prontera", 10, 50, 1)
        recv_spawns_until_self(hero, char_id)

        # ---- 段3：instance 建立並進入（副本守衛 NPC）----
        print("[map] instance 建立並進入（副本守衛）")
        hero.last_warp = None
        hero.send(0x0099, s_fixed("副本守衛", 24))
        assert recv_mes(hero) == "[副本守衛]"
        assert "封印試煉場" in recv_mes(hero)
        kind, _ = recv_prompt(hero)
        assert kind == 1  # next
        dialogue_response(hero, 0)
        kind, options = recv_prompt(hero)
        assert kind == 3 and options[0] == "建立並進入副本", options
        dialogue_response(hero, 1)
        assert recv_mes(hero) == "[副本守衛]"
        assert "已進入封印試煉場（第 1 次）" in recv_mes(hero)
        kind, _ = recv_prompt(hero)
        assert kind == 2  # close
        dialogue_response(hero, 0)
        assert hero.expect_skip(0x009D, {0x0078, 0x0095}) == b"\x00"
        assert hero.last_warp and \
            hero.last_warp[0].startswith("inst1_"), hero.last_warp
        assert hero.last_warp[1:] == (50, 12, 1), hero.last_warp
        # 段B：instance NPC 複製——實例內與 clone 迷宮守衛
        # 對話（clone 名 "<id>@迷宮守衛"、OnInit 就緒），
        # 完成試煉結算獎勵並起冷卻（持久化，跨重啟驗證）
        inst_id = int(hero.last_warp[0].split("_")[1])
        print(f"[map] instance NPC clone 對話 {inst_id}@迷宮守衛")
        hero.send(0x0099, s_fixed(f"{inst_id}@迷宮守衛", 24))
        assert recv_mes(hero) == "[迷宮守衛]"
        assert "迷宮森林" in recv_mes(hero)
        assert "岩壁錯綜" in recv_mes(hero)
        clone_line = recv_mes(hero)
        assert f"{inst_id}@迷宮守衛" in clone_line, clone_line
        assert "就緒 1" in clone_line, clone_line
        kind, _ = recv_prompt(hero)
        assert kind == 1  # next
        dialogue_response(hero, 0)
        kind, options = recv_prompt(hero)
        assert kind == 3 and options[-1] == "完成試煉", options
        dialogue_response(hero, len(options))
        assert recv_mes(hero) == "[迷宮守衛]"
        assert "試煉完成，獎勵已結算" in recv_mes(hero)
        kind, _ = recv_prompt(hero)
        assert kind == 2  # close
        dialogue_response(hero, 0)
        assert hero.expect_skip(0x009D, {0x0078, 0x0095}) == b"\x00"
        hero.close()
        out = stop_driver(proc)
        proc = None
        assert "death Hero killed by Scorpion" in out, out
        assert "acquired char=" in out, out  # aggressive AI
        # 不還手死亡段：aggro threat log 只在還手時產生，
        # 改驗 aggressive AI acquired 形狀
        assert "ai Scorpion" in out and "acquired char=" in out, out
        assert "respawn Hero at prontera 50,50" in out, out
        assert "refine Knight Sword ok=1 success=1" in out, out
        assert "[instance] created 封印試煉場" in out, out
        assert "entered id=" in out and "map=inst1_" in out, out
        assert "[instance] npc clones id=" in out, out
        assert "cloned 1 script npc" in out, out
        assert "[instance] completed id=" in out, out
        assert "[instance] cooldown def=1" in out, out

        # 重啟：實例地圖不在 registry，Hero 落點 fallback 回
        # prontera（instance 不跨重啟，誠實形狀）
        print("[restart] instance 後重啟，fallback prontera")
        proc = start_driver(dll)
        auth, account_id, login2, sex = login("hero", "secret")
        char_id, x, y, mport, token = char_select(
            auth, account_id, login2, sex)
        hero, hx, hy = map_enter(auth, account_id, char_id, sex,
                                 mport, token)
        recv_spawns_until_self(hero, char_id)
        hero.send(0x0085, struct.pack("<HH", 52, 50))
        while True:
            p = hero.expect(0x0086)
            entity_id, nx, ny = struct.unpack("<IHH", p)
            if entity_id == char_id:
                assert (nx, ny) == (52, 50), (nx, ny)
                break
        # 段B：冷卻持久化跨重啟——完成試煉的冷卻仍在，
        # 副本守衛建立被擋（journal store 還原）
        print("[restart] instance 冷卻跨重啟仍擋建立")
        hero.send(0x0099, s_fixed("副本守衛", 24))
        assert recv_mes(hero) == "[副本守衛]"
        assert "封印試煉場" in recv_mes(hero)
        kind, _ = recv_prompt(hero)
        assert kind == 1
        dialogue_response(hero, 0)
        kind, options = recv_prompt(hero)
        assert kind == 3 and options[0] == "建立並進入副本", options
        dialogue_response(hero, 1)
        assert recv_mes(hero) == "[副本守衛]"
        assert "副本建立失敗" in recv_mes(hero)
        kind, _ = recv_prompt(hero)
        assert kind == 2
        dialogue_response(hero, 0)
        assert hero.expect_skip(0x009D, {0x0078, 0x0095}) == b"\x00"
        hero.close()


        # ---- 段2：交易/露天/郵件/atcommand/battle config ----
        print("[map] 段2 交易/露天/郵件（Hero <-> Mage）")
        auth, account_id, login2, sex = login("hero", "secret")
        char_id, x, y, mport, token = char_select(
            auth, account_id, login2, sex)
        hero, hx, hy = map_enter(auth, account_id, char_id, sex,
                                 mport, token)
        recv_spawns_until_self(hero, char_id)
        mauth, maccount, mlogin2, msex = login("mage", "secret")
        mage_id, mx, my, mmport, mtoken = char_select(
            mauth, maccount, mlogin2, msex)
        mage, _, _ = map_enter(mauth, maccount, mage_id, msex,
                               mmport, mtoken)
        recv_spawns_until_self(mage, mage_id)
        # atcommand 權限：Mage（等級 0）@item 被拒，Hero（GM）可用
        assert "權限不足" in chat_cmd(mage, "@item 1101 1")
        assert "可用" in chat_cmd(mage, "@help")
        # Hero 準備精煉短劍：@item 短劍+礦石，精煉 +1（安全值內）
        assert "獲得" in chat_cmd(hero, "@item 1101 1")
        hero.status = recv_status(hero)
        assert "獲得" in chat_cmd(hero, "@item 1010 3")
        hero.status = recv_status(hero)
        swords = [i for i in bag_instances(hero)
                  if i["item_id"] == 1101]
        assert swords, "hero has no sword"
        sword_uid = swords[-1]["uid"]
        r = refine(hero, 1101, 0, sword_uid)
        assert r["ok"] and r["success"] and r["refine"] >= 1, r
        sword_refine = r["refine"]
        assert "zeny=" in chat_cmd(hero, "@zeny 50000")
        hero.status = recv_status(hero)
        # 交易：邀請 -> 接受 -> 放精煉實例+zeny -> 雙方確認
        r = trade_op(hero, 1, target="Mage", state=False,
                     status=False)
        assert r["ok"], r
        assert "交易邀請" in recv_chat(mage)
        r = trade_op(mage, 2)
        assert r["ok"] and r["state"]["partner"] == "Hero", r
        recv_trade_state(hero)
        r = trade_op(hero, 4, item_id=1101, count=1, uid=sword_uid)
        assert r["ok"], r
        assert any(i["uid"] == sword_uid and
                   i["refine"] == sword_refine
                   for i in r["state"]["items"]), r
        recv_trade_state(mage)
        r = trade_op(hero, 5, zeny=5000)
        assert r["ok"] and r["state"]["my_zeny"] == 5000, r
        recv_trade_state(mage)
        r = trade_op(mage, 5, zeny=100)
        assert r["ok"], r
        recv_trade_state(hero)
        r = trade_op(hero, 7)
        assert r["ok"] and r["state"]["my_lock"] == 1, r
        recv_trade_state(mage)
        # Mage 確認完成交換：Mage 收結果+狀態，Hero 收狀態+結果
        r = trade_op(mage, 7)
        assert r["ok"], r
        recv_trade_state(hero)
        p = hero.expect(0x00C8)
        assert p[0] == 1 and p[2] == 7, p.hex()
        hero.status = recv_status(hero)
        mage_swords = [i for i in bag_instances(mage)
                       if i["uid"] == sword_uid]
        assert mage_swords and \
            mage_swords[0]["refine"] == sword_refine, mage_swords
        # 露天：Mage 擺攤上架精煉短劍，Hero 瀏覽購買（扣稅）
        r = vending_op(mage, 1, name="法師小攤", follow="items")
        assert r["ok"], r
        r = vending_op(mage, 2, item_id=1101, count=1,
                       uid=sword_uid, price=10000, follow="items")
        assert r["ok"] and r["shop"]["items"][0]["price"] == 10000, r
        r = vending_op(hero, 5, follow="shops")
        assert any(sh["seller_id"] == mage_id for sh in r["shops"]), r
        r = vending_op(hero, 6, seller_id=mage_id, follow="items")
        assert r["shop"]["items"][0]["uid"] == sword_uid, r
        r = vending_op(hero, 7, item_id=1101, count=1,
                       uid=sword_uid, seller_id=mage_id,
                       follow="items")
        assert r["ok"] and r["total"] == 10000, r
        assert r["shop"]["items"] == [], r  # 售罄下架
        hero_swords = [i for i in bag_instances(hero)
                       if i["uid"] == sword_uid]
        assert hero_swords and \
            hero_swords[0]["refine"] == sword_refine, hero_swords
        r = vending_op(mage, 4)
        assert r["ok"], r
        # 離線擺攤：Hero 上架紅藥水轉離線，Mage 購買（賣家在線
        # 但攤位離線形狀；斷線保留由單元測試驗證）
        assert "獲得" in chat_cmd(hero, "@item 501 5")
        hero.status = recv_status(hero)
        r = vending_op(hero, 1, name="離線小攤", follow="items")
        assert r["ok"], r
        r = vending_op(hero, 2, item_id=501, count=3, price=50,
                       follow="items")
        assert r["ok"], r
        r = vending_op(hero, 8, price=1, follow="items")
        assert r["ok"], r
        r = vending_op(mage, 7, item_id=501, count=1,
                       seller_id=char_id, follow="items")
        assert r["ok"] and r["total"] == 50, r
        r = vending_op(hero, 4)
        assert r["ok"], r
        # 拍賣：Hero 上架紅藥水、Mage 出價後一口價成交
        r = auction_op(hero, 1, item_id=501, count=2, arg=100,
                       arg2=1000, follow_list=True)
        assert r["ok"] and r["value"] > 0, r
        auction_id = r["value"]
        assert any(a["auction_id"] == auction_id
                   for a in r["auctions"]), r["auctions"]
        r = auction_op(mage, 2, auction_id=auction_id, arg=200,
                       follow_list=True)
        assert r["ok"] and r["value"] == 200, r
        r = auction_op(mage, 3, auction_id=auction_id,
                       follow_list=True)
        assert r["ok"] and r["value"] == 1000, r
        assert all(a["auction_id"] != auction_id
                   for a in r["auctions"]), r["auctions"]
        # 郵件：Hero 寄 zeny+紅藥水給 Mage，Mage 讀信領附件
        assert "獲得" in chat_cmd(hero, "@item 501 2")
        hero.status = recv_status(hero)
        r = mail_op(hero, 1, target="Mage", title="段2測試信",
                    body="附件請查收", item_id=501, count=2,
                    zeny=500)
        assert r["ok"] and r["mail_id"] > 0, r
        mail_id = r["mail_id"]
        assert "新郵件" in recv_chat(mage)
        r = mail_op(mage, 2, follow="inbox")
        assert any(m["mail_id"] == mail_id for m in r["mails"]), r
        mage_zeny_before = r["zeny"]
        r = mail_op(mage, 3, mail_id=mail_id, follow="detail")
        assert r["detail"]["zeny"] == 500, r
        assert r["detail"]["items"][0]["item_id"] == 501, r
        r = mail_op(mage, 4, mail_id=mail_id, follow="inbox")
        assert r["ok"] and r["zeny"] == mage_zeny_before + 500, r
        assert all(m["mail_id"] != mail_id for m in r["mails"]), r
        # battle config 倍率生效：@battle 經驗 100 倍打怪驗證
        assert "base_exp_rate=10000" in chat_cmd(
            hero, "@battle base_exp_rate 10000")
        assert "位置" in chat_cmd(hero, "@where")
        hero.send(0x0085, struct.pack("<HH", 50, 50))
        hero.expect_skip(0x0086, {0x008D})
        mage.close()
        # @warp 到原野找怪（warp 結果封包 0x0095 + 狀態/出生）
        warp_text = "@warp prt_fild08 50 90".encode()
        hero.send(0x008C, struct.pack("<H", len(warp_text))
                  + warp_text)
        # @warp 回 warp 結果封包（非聊天回覆、無狀態封包）
        assert recv_warp_result(hero) == ("prt_fild08", 50, 90, 1)
        mob_id = find_wanderer(hero, char_id)
        reward = None
        deadline = time.time() + 30
        while reward is None and time.time() < deadline:
            hero.send(0x0089, struct.pack("<I", mob_id))
            try:
                cmd, payload = hero.recv_packet()
            except (socket.timeout, TimeoutError):
                continue
            if hero.is_crier(cmd, payload):
                continue
            if cmd == 0x008B:
                base_exp = struct.unpack_from("<I", payload, 0)[0]
                if base_exp > 0:
                    reward = base_exp
            elif cmd == 0x0086:
                eid, ex, ey = struct.unpack("<IHH", payload)
                if eid == mob_id:
                    hero.send(0x0085, struct.pack("<HH", ex, ey))
        assert reward is not None and reward >= 1500, reward
        print(f"    battle exp rate x100 reward base_exp={reward}")
        assert "覆寫已清除" in chat_cmd(hero, "@reloadbattleconf")
        hero.close()

        # ---- 段3：三轉轉職（種子帳號 rune/RuneHope，騎士
        # 99/50 + 獸人獠牙x10，測試輔助見 account_d seed）----
        print("[map] 三轉轉職盧恩騎士（種子帳號試煉全流程）")
        auth, account_id, login2, sex = login("rune", "secret")
        c, chars = char_enter(auth, account_id, login2, sex)
        assert [(ch["name"], ch["job"], ch["level"])
                for ch in chars] == [("RuneHope", 7, 99)], chars
        c.close()
        rid, rx, ry, rport, rtoken = char_select(
            auth, account_id, login2, sex)
        rune, _, _ = map_enter(auth, account_id, rid, sex,
                               rport, rtoken)
        recv_spawns_until_self(rune, rid)
        rune.send(0x0099, s_fixed("三轉轉職官", 24))
        assert recv_mes(rune) == "[三轉轉職官]"
        assert "盧恩騎士試煉開始" in recv_mes(rune)
        kind, _ = recv_prompt(rune)
        assert kind == 2
        dialogue_response(rune, 0)
        assert rune.expect(0x009D) == b"\x00"
        rune.send(0x0099, s_fixed("三轉轉職官", 24))
        assert recv_mes(rune) == "[三轉轉職官]"
        assert "收集完成" in recv_mes(rune)
        kind, _ = recv_prompt(rune)
        assert kind == 1  # next
        dialogue_response(rune, 0)
        kind, options = recv_prompt(rune)
        assert kind == 3 and options[0] == "守護王國與人民", options
        dialogue_response(rune, 1)  # 誓言考驗答對
        assert recv_mes(rune) == "[三轉轉職官]"
        assert "恭喜轉職為盧恩騎士" in recv_mes(rune)
        kind, _ = recv_prompt(rune)
        assert kind == 2
        dialogue_response(rune, 0)
        assert rune.expect(0x009D) == b"\x00"
        rune.close()
        c, chars = char_enter(auth, account_id, login2, sex)
        assert chars[0]["job"] == 4054, chars  # 盧恩騎士持久化
        c.close()

        # ---- 段3收尾：四轉轉職（種子 dragon/DragonHope，
        # 盧恩騎士 200/70，測試輔助見 account_d seed）----
        print("[map] 四轉轉職龍騎士（種子帳號）")
        auth, account_id, login2, sex = login("dragon", "secret")
        c, chars = char_enter(auth, account_id, login2, sex)
        assert [(ch["name"], ch["job"], ch["level"])
                for ch in chars] == [("DragonHope", 4054, 200)], chars
        c.close()
        did, dx, dy, dport, dtoken = char_select(
            auth, account_id, login2, sex)
        dragon, _, _ = map_enter(auth, account_id, did, sex,
                                 dport, dtoken)
        recv_spawns_until_self(dragon, did)
        dragon.send(0x0099, s_fixed("四轉轉職官", 24))
        assert recv_mes(dragon) == "[四轉轉職官]"
        assert "四轉門檻" in recv_mes(dragon)
        kind, _ = recv_prompt(dragon)
        assert kind == 1  # next
        dialogue_response(dragon, 0)
        kind, options = recv_prompt(dragon)
        assert kind == 3 and options[0] == "確定轉職", options
        dialogue_response(dragon, 1)
        assert recv_mes(dragon) == "[四轉轉職官]"
        assert "恭喜轉職為龍騎士" in recv_mes(dragon)
        kind, _ = recv_prompt(dragon)
        assert kind == 2
        dialogue_response(dragon, 0)
        assert dragon.expect(0x009D) == b"\x00"
        dragon.close()
        c, chars = char_enter(auth, account_id, login2, sex)
        assert chars[0]["job"] == 4252, chars  # 龍騎士持久化
        c.close()

        # ---- 轉生（種子 reborn/RebornHope，騎士 99/50）----
        print("[map] 轉生進階初心者（種子帳號）")
        auth, account_id, login2, sex = login("reborn", "secret")
        c, chars = char_enter(auth, account_id, login2, sex)
        assert [(ch["name"], ch["job"], ch["level"])
                for ch in chars] == [("RebornHope", 7, 99)], chars
        c.close()
        bid, bx, by, bport, btoken = char_select(
            auth, account_id, login2, sex)
        reborn, _, _ = map_enter(auth, account_id, bid, sex,
                                 bport, btoken)
        recv_spawns_until_self(reborn, bid)
        reborn.send(0x0099, s_fixed("轉生使者", 24))
        assert recv_mes(reborn) == "[轉生使者]"
        assert "52" in recv_mes(reborn)
        kind, _ = recv_prompt(reborn)
        assert kind == 1  # next
        dialogue_response(reborn, 0)
        kind, options = recv_prompt(reborn)
        assert kind == 3 and options[0] == "確定轉生", options
        dialogue_response(reborn, 1)
        assert recv_mes(reborn) == "[轉生使者]"
        assert "恭喜轉生為進階初心者" in recv_mes(reborn)
        kind, _ = recv_prompt(reborn)
        assert kind == 2
        dialogue_response(reborn, 0)
        assert reborn.expect(0x009D) == b"\x00"
        # 進階初心者 JobLv 1 找轉職官被拒（需 10）
        reborn.send(0x0099, s_fixed("轉職官", 24))
        assert recv_mes(reborn) == "[轉職官]"
        assert "進階初心者" in recv_mes(reborn)
        kind, _ = recv_prompt(reborn)
        assert kind == 2
        dialogue_response(reborn, 0)
        assert reborn.expect(0x009D) == b"\x00"
        reborn.close()
        c, chars = char_enter(auth, account_id, login2, sex)
        assert (chars[0]["job"], chars[0]["level"]) == (4001, 1), chars
        c.close()

        # ---- 擴充職業（種子 expanded：初心者轉跆拳道、
        # 忍者 99/50 轉影狼）----
        print("[map] 擴充職業轉職（跆拳道/影狼）")
        auth, account_id, login2, sex = login("expanded", "secret")
        c, chars = char_enter(auth, account_id, login2, sex)
        assert [(ch["name"], ch["job"], ch["level"])
                for ch in chars] == [("ExpandedHope", 0, 10),
                                     ("NinjaHope", 25, 99)], chars
        c.close()
        eid, ex, ey, eport, etoken = char_select(
            auth, account_id, login2, sex, slot=0)
        expc, _, _ = map_enter(auth, account_id, eid, sex,
                               eport, etoken)
        recv_spawns_until_self(expc, eid)
        expc.send(0x0099, s_fixed("擴充職業導師", 24))
        assert recv_mes(expc) == "[擴充職業導師]"
        assert "初心者" in recv_mes(expc)
        kind, _ = recv_prompt(expc)
        assert kind == 1
        dialogue_response(expc, 0)
        kind, options = recv_prompt(expc)
        assert kind == 3 and options[:3] == ["跆拳道", "忍者",
                                             "槍手"], options
        dialogue_response(expc, 1)  # 跆拳道
        assert recv_mes(expc) == "[擴充職業導師]"
        assert "恭喜轉職為跆拳道" in recv_mes(expc)
        kind, _ = recv_prompt(expc)
        assert kind == 2
        dialogue_response(expc, 0)
        assert expc.expect(0x009D) == b"\x00"
        expc.close()
        nid2, nx2, ny2, nport2, ntoken2 = char_select(
            auth, account_id, login2, sex, slot=1)
        ninja, _, _ = map_enter(auth, account_id, nid2, sex,
                                nport2, ntoken2)
        recv_spawns_until_self(ninja, nid2)
        ninja.send(0x0099, s_fixed("擴充職業導師", 24))
        assert recv_mes(ninja) == "[擴充職業導師]"
        assert "忍者修練有成" in recv_mes(ninja)
        kind, _ = recv_prompt(ninja)
        assert kind == 1
        dialogue_response(ninja, 0)
        kind, options = recv_prompt(ninja)
        assert kind == 3 and options[:2] == ["影狼", "朧"], options
        dialogue_response(ninja, 1)  # 影狼
        assert recv_mes(ninja) == "[擴充職業導師]"
        assert "恭喜轉職為影狼" in recv_mes(ninja)
        kind, _ = recv_prompt(ninja)
        assert kind == 2
        dialogue_response(ninja, 0)
        assert ninja.expect(0x009D) == b"\x00"
        ninja.close()
        c, chars = char_enter(auth, account_id, login2, sex)
        assert [ch["job"] for ch in chars] == [4046, 4211], chars
        c.close()

        # ---- 特性/家庭/寵物（0x00d2 契約）+ 召喚師轉職 ----
        print("[map] 特性配點傷害/結婚/寵物孵化（Hero+Mage）")
        auth, account_id, login2, sex = login("hero", "secret")
        char_id, x, y, mport, token = char_select(
            auth, account_id, login2, sex)
        hero, hx, hy = map_enter(auth, account_id, char_id, sex,
                                 mport, token)
        recv_spawns_until_self(hero, char_id)
        mauth, maccount, mlogin2, msex = login("mage", "secret")
        mage_id, mx, my, mmport, mtoken = char_select(
            mauth, maccount, mlogin2, msex)
        mage, _, _ = map_enter(mauth, maccount, mage_id, msex,
                               mmport, mtoken)
        recv_spawns_until_self(mage, mage_id)
        drain(hero)
        drain(mage)
        # 特性配點：Hero（GM）轉龍騎士 + 升級至 275 取得特性點，
        # POW 配 60 前後普攻波利傷害應明顯上升（pow_atk +60、
        # 物理傷害 +30%，遠超 variance 10%）
        assert "職業已變更" in chat_cmd(hero, "@jobchange 4252")
        hero.status = recv_status(hero)
        for _ in range(8):
            reply = chat_cmd(hero, "@levelup 50")
            hero.status = recv_status(hero)
            if "BaseLv=275" in reply:
                break
        assert "BaseLv=275" in reply, reply
        assert warp_cmd(hero, "prontera", 53, 54)[3] == 1
        drain(hero)
        poring_id = None
        for eid, ename in hero.spawn_log:
            if ename == "Poring":
                poring_id = eid
        if poring_id is None:
            poring_id = find_wanderer(hero, char_id)
        dmg_before, poring_hp = attack_once(hero, poring_id)
        drain(hero)
        r = family_op(hero, 2, follow_state=True)
        assert r["ok"] and r["value"] >= 60, r
        pow_rec = [rec for rec in r["state"] if rec["kind"] == 1]
        assert pow_rec and pow_rec[0]["value"] == 0, r["state"]
        for i in range(60):
            r = family_op(hero, 1, arg=0, follow_state=True)
            assert r["ok"] and r["value"] == i + 1, r
        pow_rec = [rec for rec in r["state"] if rec["kind"] == 1]
        assert pow_rec[0]["value"] == 60, r["state"]
        # 波利重生/遊蕩後再攻（同種目標，傷害應上升）
        if poring_hp == 0:
            poring_id = wait_poring_spawn(hero)
        dmg_after, _ = attack_once(hero, poring_id)
        assert dmg_after > dmg_before, (dmg_before, dmg_after)
        print(f"    trait POW damage {dmg_before} -> {dmg_after}")
        drain(hero)
        # 結婚：Hero 求婚 Mage、Mage 接受（op 3/4），狀態含伴侶
        r = family_op(hero, 3, target="Mage")
        assert r["ok"] and r["value"] == mage_id, r
        drain(mage)   # 求婚通知聊天
        r = family_op(mage, 4, follow_state=True)
        assert r["ok"] and r["value"] == char_id, r
        partner_rec = [rec for rec in r["state"]
                       if rec["kind"] == 8]
        assert partner_rec[0]["value"] == char_id, r["state"]
        assert partner_rec[0]["name"] == "Hero", r["state"]
        drain(hero)   # 結婚通知 + 狀態推送
        # 寵物孵化/餵食/坐騎/收回（op 8/9/11/10）
        assert "獲得" in chat_cmd(hero, "@item 9001 1")
        hero.status = recv_status(hero)
        assert "獲得" in chat_cmd(hero, "@item 531 1")
        hero.status = recv_status(hero)
        r = family_op(hero, 8, target="Poring_Egg",
                      follow_state=True)
        assert r["ok"] and r["value"] == 250, r
        pet_rec = [rec for rec in r["state"] if rec["kind"] == 11]
        assert pet_rec[0]["value"] == 250, r["state"]
        assert pet_rec[0]["text"] == "PORING", r["state"]
        # 寵物實體：op14 value=entity id（800001 區段）、kind14
        r = family_op(hero, 14, follow_state=True)
        assert r["ok"] and r["value"] >= 800001, r
        pet_entity_rec = [rec for rec in r["state"]
                          if rec["kind"] == 14]
        assert pet_entity_rec[0]["value"] == r["value"], r["state"]
        assert any(eid == r["value"] for eid, _ in hero.spawn_log), \
            hero.spawn_log
        r = family_op(hero, 9, follow_state=True)
        assert r["ok"] and r["value"] == 270, r
        # 結婚技能 WE_CALLPARTNER(5411)：召喚伴侶至身邊
        drain(mage)
        cast_r = cast(hero, 5411, 1, 0)
        assert cast_r["ok"] and cast_r["amount"] == 1, cast_r
        hero.status = recv_status(hero)
        drain(mage)   # warp 結果/通知/spawn 廣播
        r = family_op(hero, 11, follow_state=True)
        assert r["ok"] and r["value"] == 25, r
        r = family_op(hero, 11, follow_state=True)
        assert r["ok"] and r["value"] == 0, r
        r = family_op(hero, 10, follow_state=True)
        assert r["ok"] and r["value"] == 1, r   # 蛋回背包
        hero.close()
        mage.close()
        # 召喚師轉職：hero 帳號新建初心者，job 經驗倍率輔助
        # 擊殺波利達 JobLv 10 後找召喚師導師轉職
        print("[map] 召喚師轉職（新建初心者 + 導師 NPC）")
        auth, account_id, login2, sex = login("hero", "secret")
        c, chars = char_enter(auth, account_id, login2, sex)
        if "SummonHope" not in [ch["name"] for ch in chars]:
            c.send(0x0067, s_fixed("SummonHope", 24)
                   + struct.pack("<HB", 0, 2))
            chars = parse_char_list(c.expect(0x006B))
        slot = [ch["slot"] for ch in chars
                if ch["name"] == "SummonHope"][0]
        c.close()
        sid, sx, sy, sport, stoken = char_select(
            auth, account_id, login2, sex, slot=slot)
        summoner, _, _ = map_enter(auth, account_id, sid, sex,
                                   sport, stoken)
        recv_spawns_until_self(summoner, sid)
        drain(summoner)
        assert "job_exp_rate=10000" in chat_cmd(
            summoner, "@battle job_exp_rate 10000")
        drain(summoner)
        assert warp_cmd(summoner, "prontera", 53, 54)[3] == 1
        drain(summoner)
        poring_id = None
        for eid, ename in summoner.spawn_log:
            if ename == "Poring":
                poring_id = eid
        if poring_id is None:
            poring_id = find_wanderer(summoner, sid)
        attack_until_dead(summoner, poring_id)
        drain(summoner)
        chat_cmd(summoner, "@reloadbattleconf")
        drain(summoner)
        summoner.send(0x0099, s_fixed("召喚師導師", 24))
        assert recv_mes(summoner) == "[召喚師導師]"
        assert "初心者" in recv_mes(summoner)
        kind, _ = recv_prompt(summoner)
        assert kind == 1
        dialogue_response(summoner, 0)
        kind, options = recv_prompt(summoner)
        assert kind == 3 and options[0] == "成為召喚師", options
        dialogue_response(summoner, 1)
        assert recv_mes(summoner) == "[召喚師導師]"
        assert "恭喜轉職為召喚師" in recv_mes(summoner)
        kind, _ = recv_prompt(summoner)
        assert kind == 2
        dialogue_response(summoner, 0)
        assert summoner.expect(0x009D) == b"\x00"
        summoner.close()
        c, chars = char_enter(auth, account_id, login2, sex)
        assert [ch["job"] for ch in chars
                if ch["name"] == "SummonHope"] == [4218], chars
        c.close()

        # ---- 段3收尾：公會城戰（開攻城->破守護石->佔領->
        # 寶箱 + GvG PvP 開關）----
        print("[map] 公會城戰佔領流程（Hero 攻方 vs Mage 守方）")
        auth, account_id, login2, sex = login("hero", "secret")
        char_id, x, y, mport, token = char_select(
            auth, account_id, login2, sex)
        hero, hx, hy = map_enter(auth, account_id, char_id, sex,
                                 mport, token)
        recv_spawns_until_self(hero, char_id)
        mauth, maccount, mlogin2, msex = login("mage", "secret")
        mage_id, mx, my, mmport, mtoken = char_select(
            mauth, maccount, mlogin2, msex)
        mage, _, _ = map_enter(mauth, maccount, mage_id, msex,
                               mmport, mtoken)
        recv_spawns_until_self(mage, mage_id)
        # 建會材料：Hero @item Emperium x2，郵寄一顆給 Mage
        assert "獲得" in chat_cmd(hero, "@item 714 2")
        hero.status = recv_status(hero)
        r = mail_op(hero, 1, target="Mage", title="建會材料",
                    body="恩培利姆一顆", item_id=714, count=1)
        assert r["ok"], r
        assert "新郵件" in recv_chat(mage)
        r = mail_op(mage, 2, follow="inbox")
        mail_id = [m["mail_id"] for m in r["mails"]
                   if m["title"] == "建會材料"][0]
        r = mail_op(mage, 4, mail_id=mail_id, follow="inbox")
        assert r["ok"], r
        ok, code, guild_a = guild_op(hero, 1, name="攻城公會")
        assert ok and guild_a > 0
        ok, code, guild_b = guild_op(mage, 1, name="守城公會")
        assert ok and guild_b > 0 and guild_b != guild_a
        # 城堡管理員狀態選單（script getcastlename/
        # getcastledata/agitcheck）
        mage.send(0x0099, s_fixed("城堡管理員", 24))
        assert recv_mes(mage) == "[城堡管理員]"
        assert "公會城戰" in recv_mes(mage)
        assert "寶箱" in recv_mes(mage)
        kind, _ = recv_prompt(mage)
        assert kind == 1
        dialogue_response(mage, 0)
        kind, options = recv_prompt(mage)
        assert kind == 3 and "城戰狀態" in options[2], options
        dialogue_response(mage, 3)
        assert recv_mes(mage) == "[城堡管理員]"
        assert "普隆德拉城堡" in recv_mes(mage)
        assert "吉芬城堡" in recv_mes(mage)
        assert "非攻城時段" in recv_mes(mage)
        kind, _ = recv_prompt(mage)
        assert kind == 2
        dialogue_response(mage, 0)
        assert mage.expect(0x009D) == b"\x00"
        # 進城堡：Hero @warp（GM），Mage 走城堡管理員傳送形狀
        # 以 @warp 代替（Mage 無 GM 權限，改由 Hero 先進、
        # Mage 以 warp 點步行太遠——用 NPC 對話傳送）
        warp_text = "@warp prtg_cas01 50 92".encode()
        hero.send(0x008C, struct.pack("<H", len(warp_text))
                  + warp_text)
        assert recv_warp_result(hero) == ("prtg_cas01", 50, 92, 1)
        mage.send(0x0099, s_fixed("城堡管理員", 24))
        assert recv_mes(mage) == "[城堡管理員]"
        assert "公會城戰" in recv_mes(mage)
        assert "寶箱" in recv_mes(mage)
        kind, _ = recv_prompt(mage)
        assert kind == 1
        dialogue_response(mage, 0)
        kind, options = recv_prompt(mage)
        assert kind == 3 and "普隆德拉城堡" in options[0], options
        dialogue_response(mage, 1)
        assert recv_warp_result(mage) == ("prtg_cas01", 50, 92, 1)
        # 城門阻擋：城門存活時入口往北移動被擋（位置不變）
        assert move_to(hero, 50, 70) == (50, 92)
        # 非攻城時段 PvP 拒絕
        hero.send(0x0089, struct.pack("<I", mage_id))
        assert "不可攻擊" in recv_chat(hero)
        # script 指令開城戰：Hero 回普隆德拉找城戰裁判
        # （agitstart + 全服公告，雙方都收到）
        drain(hero)
        assert warp_cmd(hero, "prontera", 55, 55)[3] == 1
        hero.send(0x0099, s_fixed("城戰裁判", 24))
        assert recv_mes(hero) == "[城戰裁判]"
        assert "城戰開關" in recv_mes(hero)
        kind, _ = recv_prompt(hero)
        assert kind == 1
        dialogue_response(hero, 0)
        kind, options = recv_prompt(hero)
        assert kind == 3 and options[0] == "開啟城戰", options
        dialogue_response(hero, 1)
        assert "城戰開始" in recv_chat(hero)   # agitstart 公告
        assert recv_mes(hero) == "[城戰裁判]"
        assert "城戰已開啟" in recv_mes(hero)
        kind, _ = recv_prompt(hero)
        assert kind == 2
        dialogue_response(hero, 0)
        assert hero.expect(0x009D) == b"\x00"
        # Mage 對話 close 封包可能排在公告前，跳過非聊天封包
        p = mage.expect_skip(0x008D, {0x009B, 0x009C, 0x009D,
                                      0x0078, 0x0080, 0x0086})
        tlen = struct.unpack_from("<H", p, 4)[0]
        assert "城戰開始" in p[6:6 + tlen].decode()
        assert warp_cmd(hero, "prtg_cas01", 50, 92)[3] == 1
        # GvG PvP：Hero 普攻 Mage 造成傷害（Mage 先升等回復，
        # 避免 POW60 一擊致死干擾後續同盟驗證）
        assert "woe_pvp_damage_pct=10" in chat_cmd(
            hero, "@battle woe_pvp_damage_pct 10")
        drain(hero)
        drain(mage)
        hero.send(0x0089, struct.pack("<I", mage_id))
        p = hero.expect(0x008A)
        attacker, target, dmg, thp, dead = struct.unpack(
            "<IIHHB", p)
        assert target == mage_id and dmg > 0 and not dead, p.hex()
        print(f"    pvp dmg={dmg} mage_hp={thp}")
        mage.expect(0x008A)  # Mage 也收到受擊廣播
        assert "woe_pvp_damage_pct=100" in chat_cmd(
            hero, "@battle woe_pvp_damage_pct 100")
        drain(mage)
        # 破城門 -> 動態阻擋解除，移動可通過城門缺口
        hero.spawn_log.clear()
        assert warp_cmd(hero, "prtg_cas01", 50, 77)[3] == 1
        gate_id = None
        for _ in range(12):
            cmd, payload = hero.recv_packet()
            if hero.is_crier(cmd, payload):
                continue
            for eid, ename in hero.spawn_log:
                if ename == "城門":
                    gate_id = eid
            if gate_id:
                break
        assert gate_id, hero.spawn_log
        hits, chats = attack_until_dead(hero, gate_id)
        print(f"    城門 broken hits={hits} chats={chats}")
        chats.append(recv_chat(hero))   # 破門公告隨後到達
        assert any("城門被擊破" in t for t in chats), chats
        assert move_to(hero, 50, 70) == (50, 70)
        # 破守護石一/二（@warp 到石旁，spawn 找 entity id）
        for stone, sx, sy in (("守護石一", 35, 57),
                              ("守護石二", 65, 57)):
            hero.spawn_log.clear()
            assert warp_cmd(hero, "prtg_cas01", sx, sy)[3] == 1
            # warp 後 AOI spawn 陸續到達：讀到守護石為止
            stone_id = None
            for _ in range(12):
                cmd, payload = hero.recv_packet()
                if hero.is_crier(cmd, payload):
                    continue
                for eid, ename in hero.spawn_log:
                    if ename == stone:
                        stone_id = eid
                if stone_id:
                    break
            assert stone_id, (stone, hero.spawn_log)
            hits, chats = attack_until_dead(hero, stone_id)
            print(f"    {stone} broken hits={hits} chats={chats}")
        # 破華麗金屬 -> 佔領公告 + 歸屬變更
        hero.spawn_log.clear()
        assert warp_cmd(hero, "prtg_cas01", 50, 27)[3] == 1
        emp_id = None
        for _ in range(12):
            cmd, payload = hero.recv_packet()
            if hero.is_crier(cmd, payload):
                continue
            for eid, ename in hero.spawn_log:
                if ename == "華麗金屬":
                    emp_id = eid
            if emp_id:
                break
        assert emp_id, hero.spawn_log
        # 華麗金屬擊破即佔領（dead 旗標 0，結構回復）：
        # 以佔領公告為準逐擊讀取
        occupied = False
        for hit in range(1, 601):
            hero.send(0x0089, struct.pack("<I", emp_id))
            while True:
                cmd, payload = hero.recv_packet()
                if hero.is_crier(cmd, payload):
                    continue
                if cmd == 0x008D:
                    tlen = struct.unpack_from("<H", payload, 4)[0]
                    text = payload[6:6 + tlen].decode()
                    print(f"    announce: {text}")
                    if "佔領了普隆德拉城堡" in text:
                        occupied = True
                        break
                    continue
                if cmd == 0x008A:
                    break
            if occupied:
                print(f"    emperium broken hits={hit}")
                break
        assert occupied
        # 狀態與寶箱
        text = "@woe status".encode()
        hero.send(0x008C, struct.pack("<H", len(text)) + text)
        status = ""
        for _ in range(4):
            status = recv_chat(hero)
            if "歸屬" in status:
                break
        assert "攻城進行中" in status and "攻城公會" in status, status
        # 城堡經營：佔領經驗配守護者研究、商業投資、稅率、
        # 守護者召喚（entity spawn 驗證）
        assert "zeny=" in chat_cmd(hero, "@zeny 200000")
        hero.status = recv_status(hero)
        assert "完成" in guild_chat(hero, "@guild skill 10000")
        assert "完成" in guild_chat(hero, "@guild skill 10002")
        assert "投資完成：經濟 1" in chat_cmd(
            hero, "@woe invest econ")
        hero.status = recv_status(hero)
        assert "稅率已設為 10%" in chat_cmd(hero, "@woe tax 10")
        hero.status = recv_status(hero)
        text = "@woe guardian 1".encode()
        hero.send(0x008C, struct.pack("<H", len(text)) + text)
        assert "守護者·劍士被召喚" in recv_chat(hero)
        assert "守護者已召喚" in recv_chat(hero)
        hero.status = recv_status(hero)
        hero.spawn_log.clear()
        assert warp_cmd(hero, "prtg_cas01", 45, 72)[3] == 1
        guardian_id = None
        for _ in range(12):
            cmd, payload = hero.recv_packet()
            if hero.is_crier(cmd, payload):
                continue
            for eid, ename in hero.spawn_log:
                if ename == "守護者·劍士":
                    guardian_id = eid
            if guardian_id:
                break
        assert guardian_id, hero.spawn_log
        # 投資後寶箱領取
        assert "領取寶箱" in chat_cmd(hero, "@woe treasure")
        hero.status = recv_status(hero)
        # 同盟：邀請/接受 -> 同盟 PvP 拒絕 -> 解除
        drain(mage)
        ok, code, _ = guild_op(hero, 10, target="守城公會")
        assert ok, code
        drain(mage)   # 同盟邀請通知
        ok, code, _ = guild_op(mage, 11)
        assert ok, code
        assert warp_cmd(hero, "prtg_cas01", 50, 92)[3] == 1
        drain(mage)
        hero.send(0x0089, struct.pack("<I", mage_id))
        assert "不可攻擊" in recv_chat(hero)   # 同盟友軍
        ok, code, _ = guild_op(hero, 12, target="守城公會")
        assert ok, code
        drain(mage)
        # 公會倉庫權限：Mage 解散守城公會加入攻城公會（成員
        # 職位可存不可領 -> 升副會長可領 -> 踢除）
        ok, code, _ = guild_op(mage, 6)
        assert ok, code
        ok, code, _ = guild_op(hero, 2, target="Mage")
        assert ok, code
        drain(mage)   # 公會邀請通知
        ok, code, joined = guild_op(mage, 3)
        assert ok and joined == guild_a, (code, joined)
        assert "完成" in guild_chat(
            hero, "@guild notice 週六攻城集合")
        assert "獲得" in chat_cmd(hero, "@item 501 5")
        hero.status = recv_status(hero)
        r = storage_op(hero, 5)          # 開公會倉庫
        assert r["ok"], r
        storage_list(hero)
        r = storage_op(hero, 6, 501, 3)  # 存入紅藥水 x3
        assert r["ok"] and r["stored"] == 3, r
        storage_list(hero)
        r = storage_op(mage, 5)
        assert r["ok"], r
        capacity, items = storage_list(mage)
        assert any(iid == 501 and cnt == 3
                   for iid, cnt, _ in items), items
        r = storage_op(mage, 7, 501, 1)  # 成員領出被拒
        assert not r["ok"] and r["code"] == 5, r
        ok, code, _ = guild_op(hero, 8, name="1", target="Mage")
        assert ok, code                  # 升副會長
        r = storage_op(mage, 7, 501, 1)  # 領出允許
        assert r["ok"] and r["stored"] == 2, r
        storage_list(mage)
        ok, code, _ = guild_op(hero, 9, target="Mage")
        assert ok, code                  # 踢除
        drain(mage)
        assert "城戰結束" in chat_cmd(hero, "@woe stop")

        # ---- service_d：bank 存提 + cashshop 購買（0x00d5）----
        print("[map] service bank/cashshop")
        drain(hero)
        drain(mage)
        r = service_op(hero, 1)              # 銀行查詢
        assert r["ok"] and r["value"] == 0, r
        zeny0 = r["zeny"]
        assert zeny0 > 20000, zeny0
        r = service_op(hero, 2, arg=10000)   # 存款
        assert r["ok"] and r["value"] == 10000, r
        assert r["zeny"] == zeny0 - 10000, r
        r = service_op(hero, 3, arg=4000)    # 提款
        assert r["ok"] and r["value"] == 6000, r
        assert r["zeny"] == zeny0 - 6000, r
        r = service_op(hero, 3, arg=999999)  # 超額提款拒絕
        assert not r["ok"] and r["code"] == 3, r
        assert r["value"] == 6000 and r["zeny"] == zeny0 - 6000, r
        r = service_op(hero, 2, arg=zeny0)   # 超額存款拒絕
        assert not r["ok"] and r["code"] == 2, r
        assert r["value"] == 6000 and r["zeny"] == zeny0 - 6000, r
        # cashshop：目錄 -> 點數不足不扣款 -> GM 發點 -> 成功發貨
        r = service_op(hero, 4)              # 點數查詢
        assert r["ok"] and r["value"] == 0, r
        r = service_op(hero, 5, follow_list=True)
        assert r["ok"], r
        catalog = {rec["name"]: (rec["value"], rec["value2"])
                   for rec in r["records"]}
        assert catalog.get("Red_Potion") == (10, 0), catalog
        assert catalog.get("Wing_Of_Fly") == (5, 100), catalog
        assert catalog.get("Sword") == (500, 0), catalog
        r = service_op(hero, 6, arg=1101, arg2=1)  # Sword 500 點
        assert not r["ok"] and r["code"] == 4, r   # 點數不足
        assert r["value"] == 0 and r["zeny"] == zeny0 - 6000, r
        r = service_op(hero, 6, arg=999999, arg2=1)
        assert not r["ok"] and r["code"] == 2, r   # 未知物品
        assert "權限不足" in chat_cmd(mage, "@cashpoints 100")
        assert "cashpoints=100" in chat_cmd(hero, "@cashpoints 100")
        r = service_op(hero, 6, arg=501, arg2=1)   # 紅藥水 10 點
        assert r["ok"] and r["value"] == 90, r
        bag1 = r["value2"]
        assert bag1 >= 1, r
        r = service_op(hero, 6, arg=501, arg2=1)
        assert r["ok"] and r["value"] == 80, r
        assert r["value2"] == bag1 + 1, r          # 發貨入背包
        r = service_op(hero, 6, arg=601, arg2=1)   # 蒼蠅翅膀
        assert r["ok"] and r["value"] == 75, r     # 5 點 + 100 zeny
        assert r["zeny"] == zeny0 - 6100, r
        r = service_op(hero, 6, arg=1101, arg2=1)  # 仍買不起 Sword
        assert not r["ok"] and r["code"] == 4, r
        assert r["value"] == 75 and r["zeny"] == zeny0 - 6100, r
        r = service_op(hero, 4)
        assert r["ok"] and r["value"] == 75, r     # 失敗不扣點
        hero.close()
        mage.close()

        out = stop_driver(proc)
        proc = None
        # passwords persist only as pbkdf2 hashes, never plaintext
        with open(DATA_FILE, "rb") as fh:
            save = fh.read()
        assert b"$pbkdf2-sha256$i=100000$" in save, save[:200]
        assert b"secret" not in save, "plaintext password in save"
        for path in STORE_FILES:
            if os.path.exists(path):
                with open(path, "rb") as fh:
                    assert b"secret" not in fh.read(), path

        # ---- 覆寫分層：conf/import 差分倍率生效 + 還原 ----
        # 寫 battle_conf.txt（base_exp_rate x1000）重啟打怪驗
        # 經驗倍率與 driver import 日誌；刪檔重啟確認回預設
        # （無 import 日誌）。既有差分檔先備份、測後還原，
        # 不污染工作樹。
        print("[overlay] conf/import battle_conf.txt")
        conf_path = "mudlib/conf/import/battle_conf.txt"
        conf_backup = None
        if os.path.exists(conf_path):
            conf_backup = conf_path + ".e2e-backup"
            shutil.move(conf_path, conf_backup)
        try:
            with open(conf_path, "w") as fh:
                fh.write("// e2e overlay 差分（測後自動刪除）\n"
                         "base_exp_rate: 100000\n")
            proc = start_driver(dll)
            auth, account_id, login2, sex = login("hero", "secret")
            char_id, _, _, mport, token = char_select(
                auth, account_id, login2, sex)
            hero, _, _ = map_enter(auth, account_id, char_id, sex,
                                   mport, token)
            warp_text = "@warp prt_fild08 50 90".encode()
            hero.send(0x008C, struct.pack("<H", len(warp_text))
                      + warp_text)
            assert recv_warp_result(hero) == ("prt_fild08", 50, 90, 1)
            mob_id = find_wanderer(hero, char_id)
            reward = None
            deadline = time.time() + 30
            while reward is None and time.time() < deadline:
                hero.send(0x0089, struct.pack("<I", mob_id))
                try:
                    cmd, payload = hero.recv_packet()
                except (socket.timeout, TimeoutError):
                    continue
                if hero.is_crier(cmd, payload):
                    continue
                if cmd == 0x008B:
                    base_exp = struct.unpack_from(
                        "<I", payload, 0)[0]
                    if base_exp > 0:
                        reward = base_exp
                elif cmd == 0x0086:
                    eid, ex, ey = struct.unpack("<IHH", payload)
                    if eid == mob_id:
                        hero.send(0x0085, struct.pack("<HH", ex, ey))
            assert reward is not None and reward >= 1500, reward
            print(f"    overlay exp rate x1000 reward={reward}")
            hero.close()
            out = stop_driver(proc)
            proc = None
            assert "[battle] import" in out and "套用 1" in out, \
                out[-2000:]
            os.remove(conf_path)
            proc = start_driver(dll)
            auth, account_id, login2, sex = login("hero", "secret")
            char_id, _, _, mport, token = char_select(
                auth, account_id, login2, sex)
            hero, _, _ = map_enter(auth, account_id, char_id, sex,
                                   mport, token)
            assert "位置" in chat_cmd(hero, "@where")
            hero.close()
            out = stop_driver(proc)
            proc = None
            assert "[battle] import" not in out, out[-2000:]
            print("    overlay removed: back to defaults")
        finally:
            if proc is not None:
                stop_driver(proc)
                proc = None
            if os.path.exists(conf_path):
                os.remove(conf_path)
            if conf_backup and os.path.exists(conf_backup):
                shutil.move(conf_backup, conf_path)

        print("E2E OK: login -> char(create/list) -> map, AOI, skills, "
              "quest (accept/kill-count/complete/reward), npc events "
              "(OnInit/OnTimer/OnTouch/OnPCLogin), resources "
              "(shop/warp/exp/drop), combat, shop trade, npc dialogue "
              "(mes/menu/getitem, script vars), warp travel, "
              "item Script/equip, skill tree/splash/ground, "
              "field maps/warp net, arrow shop, first aid, "
              "quest Drops, death/respawn + aggro, password hashing, "
              "restart persistence, delete, refine+3/card/storage, "
              "party exp share, geffen warp, instance enter + "
              "npc clone dialogue/complete, cooldown restart, "
              "third-job Rune Knight trial, trade/vending/mail, "
              "atcommands, battle-config exp rate, "
              "fourth-job Dragon Knight, WoE script agitstart/gate "
              "blocking/guardian/invest/treasure, alliance + "
              "guild storage permissions, trait POW damage, "
              "marriage, pet hatch/feed, summoner job change, "
              "bank deposit/withdraw, cashshop buy "
              "(fail-no-charge + delivery), conf/import overlay "
              "exp rate + restore")
        return 0
    finally:
        if proc is not None:
            stop_driver(proc)
        if os.path.exists(DATA_FILE):
            os.remove(DATA_FILE)
        if backup and os.path.exists(backup):
            shutil.move(backup, DATA_FILE)
        if os.path.exists(SCRIPT_DATA_FILE):
            os.remove(SCRIPT_DATA_FILE)
        if script_backup and os.path.exists(script_backup):
            shutil.move(script_backup, SCRIPT_DATA_FILE)
        if os.path.exists(SOCIAL_FILE):
            os.remove(SOCIAL_FILE)
        if social_backup and os.path.exists(social_backup):
            shutil.move(social_backup, SOCIAL_FILE)
        if os.path.exists(WOE_FILE):
            os.remove(WOE_FILE)
        if woe_backup and os.path.exists(woe_backup):
            shutil.move(woe_backup, WOE_FILE)
        if os.path.exists(TRADE_FILE):
            os.remove(TRADE_FILE)
        if trade_backup and os.path.exists(trade_backup):
            shutil.move(trade_backup, TRADE_FILE)
        if os.path.exists(PET_FILE):
            os.remove(PET_FILE)
        if pet_backup and os.path.exists(pet_backup):
            shutil.move(pet_backup, PET_FILE)
        if os.path.exists(SERVICE_FILE):
            os.remove(SERVICE_FILE)
        if service_backup and os.path.exists(service_backup):
            shutil.move(service_backup, SERVICE_FILE)
        if os.path.exists(INSTANCE_FILE):
            os.remove(INSTANCE_FILE)
        if instance_backup and os.path.exists(instance_backup):
            shutil.move(instance_backup, INSTANCE_FILE)
        for path in STORE_FILES:
            if os.path.exists(path):
                os.remove(path)
            if path in store_backups and os.path.exists(store_backups[path]):
                shutil.move(store_backups[path], path)


if __name__ == "__main__":
    sys.exit(main())
