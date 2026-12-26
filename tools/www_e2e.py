#!/usr/bin/env python3
"""www 頁遊 e2e：HTTP 靜態服務 + WebSocket(wsproxy 形狀) demo 協定。

啟動 driver（mudlib/config.mmorpg），驗證：
1. GET / 回 mudlib/www/index.html（繁中標題），路徑穿越回 404。
2. SPR/ACT 實體渲染 UI（sprFile/actFile/sprAll/sprScale/
   sprStatus）與 /spr.js 的 drawEntitySprite 等 helpers 存在
   （資源使用者本機自備不上傳，e2e 不附真資源）。
3. ws://127.0.0.1:5999/127.0.0.1:<port> 分別連 login/char/map，
   走登入→選角→進圖→移動→聊天→NPC 對話（Guide）→商店查詢+購買
   （Tool Dealer 買紅色藥水 501）→技能清單+施放（AL_HEAL 治自己）
   （demo 協定，map 連結 LCG 混淆）。示範帳號每跑備份還原，
   購買消耗 zeny／施放消耗 SP 不影響重跑。
5. 玩法 UI 封包：使用物品（0x00ac/0x00ad）、背包裝備實例
   （0x00c5/0x00c6）+ 買武器穿脫（0x00ae/0x00af）、組隊
   建立/列表/離開（0x00bb/0x00bc/0x00bd）、任務清單
   （0x00a9/0x00aa）、傳送點清單（0x0092/0x0093）；頁面
   含背包/裝備/技能欄/組隊 UI 字串。
4. 白名單外 wsproxy 目標回 403（不是 open proxy）。
用法：python3 tools/www_e2e.py [neolith-sharp.dll]
"""
import base64, os, shutil, socket, struct, subprocess, sys, time

LOGIN, CHAR, MAP, WWW, WS = 16900, 16121, 15121, 18080, 5999
LCG_SEED, LCG_MUL, LCG_INC = 305419896, 1103515245, 12345

class Lcg:
    def __init__(self):
        self.state = LCG_SEED
        self.advance(); self.advance()
    def advance(self):
        self.state = (self.state * LCG_MUL + LCG_INC) & 0xFFFFFFFF
    def apply(self, cmd):
        wire = cmd ^ ((self.state >> 16) & 0x7FFF); self.advance(); return wire

def frame(cmd, payload=b""):
    return struct.pack("<HH", cmd, 4 + len(payload)) + payload
def s_fixed(t, n):
    b = t.encode(); return b[:n].ljust(n, b"\0")
def read_fixed(buf, off, n):
    return buf[off:off+n].split(b"\0")[0].decode()

class Ws:
    def __init__(self, target, obfuscate=False):
        self.sock = socket.create_connection(("127.0.0.1", WS), timeout=5)
        key = base64.b64encode(os.urandom(16)).decode()
        req = (f"GET /{target} HTTP/1.1\r\nHost: 127.0.0.1:{WS}\r\n"
               "Upgrade: websocket\r\nConnection: Upgrade\r\n"
               f"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n")
        self.sock.sendall(req.encode())
        self.buf = b""
        while b"\r\n\r\n" not in self.buf:
            chunk = self.sock.recv(65536)
            assert chunk, "ws handshake closed"
            self.buf += chunk
        head, self.buf = self.buf.split(b"\r\n\r\n", 1)
        self.status = head.split(b"\r\n")[0].decode()
        assert "101" in self.status, self.status
        self.stream = b""
        self.out_lcg = Lcg() if obfuscate else None
        self.in_lcg = Lcg() if obfuscate else None
    def send_raw(self, data):
        mask = os.urandom(4)
        head = bytearray([0x82])
        n = len(data)
        if n < 126: head.append(0x80 | n)
        elif n <= 0xFFFF: head += bytes([0x80 | 126]) + struct.pack(">H", n)
        else: head += bytes([0x80 | 127]) + struct.pack(">Q", n)
        masked = bytes(b ^ mask[i & 3] for i, b in enumerate(data))
        self.sock.sendall(bytes(head) + mask + masked)
    def send(self, cmd, payload=b""):
        wire = self.out_lcg.apply(cmd) if self.out_lcg else cmd
        self.send_raw(frame(wire, payload))
    def _fill(self):
        while True:
            if len(self.buf) >= 2:
                b0, b1 = self.buf[0], self.buf[1]
                n, off = b1 & 0x7F, 2
                if n == 126:
                    if len(self.buf) < 4: pass
                    else: n, off = struct.unpack_from(">H", self.buf, 2)[0], 4
                elif n == 127:
                    if len(self.buf) < 10: pass
                    else: n, off = struct.unpack_from(">Q", self.buf, 2)[0], 10
                if len(self.buf) >= off + n and n < 126 or \
                   (n >= 126 and len(self.buf) >= off + n):
                    payload = self.buf[off:off+n]
                    self.buf = self.buf[off+n:]
                    if (b0 & 0x0F) == 0x2:
                        self.stream += payload; return
                    continue
            chunk = self.sock.recv(65536)
            assert chunk, "ws closed"
            self.buf += chunk
    def recv_packet(self):
        while len(self.stream) < 4: self._fill()
        cmd, total = struct.unpack_from("<HH", self.stream, 0)
        while len(self.stream) < total: self._fill()
        raw, self.stream = self.stream[:total], self.stream[total:]
        if self.in_lcg: cmd = self.in_lcg.apply(cmd)
        print(f"    <- ws cmd 0x{cmd:04x} len {total}")
        return cmd, raw[4:]
    def expect(self, want):
        deadline = time.time() + 15
        while time.time() < deadline:
            cmd, payload = self.recv_packet()
            if cmd == want: return payload
            if cmd in (0x0078, 0x0086, 0x0080, 0x00A8, 0x00D4, 0x009E,
                       0x00A1, 0x00A2, 0x008B, 0x00AB, 0x00BD):
                continue  # 對話狀態/地面物品/獎勵/任務更新交錯
            if cmd == 0x008D: continue  # 公告/聊天交錯
            raise AssertionError(f"expected 0x{want:04x} got 0x{cmd:04x}")
        raise AssertionError(f"timeout 0x{want:04x}")
    def close(self): self.sock.close()

def talk_guide(c):
    """NPC 對話：0x0099 Guide，收 0x009a mes / 0x009b prompt 並回應
    至 0x009d 結束。prompt kind 1 繼續、2 關閉回 0x009c choice 0；
    kind 3 選單選最後一項（「再見」，不領藥水/不傳送，可重跑）；
    kind 4 輸入回 0x009f text p2。"""
    c.send(0x0099, s_fixed("Guide", 24))
    mes = prompts = 0
    deadline = time.time() + 15
    while True:
        assert time.time() < deadline, "dialogue timeout"
        cmd, p = c.recv_packet()
        if cmd in (0x0078, 0x0086, 0x0080, 0x008D, 0x00A8, 0x00D4,
                   0x009E, 0x00A1, 0x00A2, 0x008B, 0x00AB):
            continue  # AOI/公告/狀態/地面物品交錯
        if cmd == 0x009A:  # npc s24 + text p2
            npc = read_fixed(p, 0, 24)
            tlen = struct.unpack_from("<H", p, 24)[0]
            print(f"    mes [{npc}] {p[26:26+tlen].decode()}")
            mes += 1
        elif cmd == 0x009B:  # kind B/count B/options s48×count
            kind, count = p[0], p[1]
            options = [read_fixed(p, 2 + 48 * i, 48) for i in range(count)]
            print(f"    prompt kind={kind} options={options}")
            prompts += 1
            if kind == 3:
                assert options, "menu without options"
                c.send(0x009C, struct.pack("<B", len(options)))
            elif kind == 4:
                text = "頁遊".encode()
                c.send(0x009F, struct.pack("<H", len(text)) + text)
            else:  # 1 next / 2 close
                c.send(0x009C, struct.pack("<B", 0))
        elif cmd == 0x009D:  # code B：0 結束、1 錯誤/無此 NPC
            assert p[0] == 0, f"dialogue end code {p[0]}"
            break
        else:
            raise AssertionError(f"dialogue got 0x{cmd:04x}")
    assert mes >= 1 and prompts >= 1, (mes, prompts)
    print(f"[ws map] npc dialogue ok mes={mes} prompts={prompts}")

def http_get(path):
    s = socket.create_connection(("127.0.0.1", WWW), timeout=5)
    s.sendall(f"GET {path} HTTP/1.1\r\nHost: x\r\nConnection: close\r\n\r\n".encode())
    data = b""
    while True:
        chunk = s.recv(65536)
        if not chunk: break
        data += chunk
    s.close(); return data

def main():
    dll = sys.argv[1] if len(sys.argv) > 1 else \
        "/home/hatch/workspace/.tools/neolith-sharp.dll"
    backups = {}
    for path in ["mudlib/data/accounts.o", "mudlib/data/accounts.journal",
                 "mudlib/data/accounts.snapshot",
                 "mudlib/data/social.o", "mudlib/data/script_d.o"]:
        if os.path.exists(path):
            backups[path] = path + ".www-e2e-backup"
            shutil.move(path, backups[path])
    native = os.environ.get("NEOLITH_BIN")
    cmd = [native] if native else ["/home/hatch/workspace/.dotnet/dotnet", dll]
    proc = subprocess.Popen(cmd + ["-f", "mudlib/config.mmorpg"],
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    try:
        deadline = time.time() + 15
        while True:
            assert proc.poll() is None, "driver exited early"
            try:
                socket.create_connection(("127.0.0.1", WWW), timeout=1).close(); break
            except OSError:
                assert time.time() < deadline, "www not listening"
                time.sleep(0.2)
        page = http_get("/")
        assert b"200 OK" in page and "NeolithSharp 頁遊".encode() in page, page[:200]
        for ui in ("NPC 對話", "商店", "技能", "Tool Dealer", "Guide",
                   "技能欄", "背包", "裝備", "組隊", "任務", "傳送點",
                   "hotbar", "partyCreateBtn", "bagBtn", "equipList",
                   "respawnBtn", "放技能欄",
                   "倉庫", "公會", "交易", "郵件", "拍賣",
                   "storageOpenBtn", "guildChatBtn", "tradeInviteBtn",
                   "mailInboxBtn", "auctionListBtn"):
            assert ui.encode() in page, ui
        # SPR/ACT 實體渲染接線：選檔/套用範圍/縮放/狀態 + 繪製呼叫
        for ui in ("sprFile", "actFile", "sprAll", "sprScale",
                   "sprStatus", "drawEntitySprite", "dirFromDelta",
                   "實體以 sprite 繪製", "本機讀取不上傳"):
            assert ui.encode() in page, ui
        print("[http] GET / ok", len(page), "bytes")
        spr_js = http_get("/spr.js")
        assert b"200 OK" in spr_js, spr_js[:200]
        for fn in (b"drawEntitySprite", b"dirFromDelta",
                   b"actionIndex", b"frameAt", b"parseSpr",
                   b"parseAct"):
            assert fn in spr_js, fn
        print("[http] GET /spr.js ok", len(spr_js), "bytes")
        assert b"404" in http_get("/../config.mmorpg")
        print("[http] path traversal 404 ok")
        # 白名單外目標 403
        s = socket.create_connection(("127.0.0.1", WS), timeout=5)
        key = base64.b64encode(os.urandom(16)).decode()
        s.sendall((f"GET /10.0.0.9:6900 HTTP/1.1\r\nHost: x\r\nUpgrade: websocket\r\n"
                   f"Connection: Upgrade\r\nSec-WebSocket-Key: {key}\r\n"
                   "Sec-WebSocket-Version: 13\r\n\r\n").encode())
        resp = s.recv(4096); s.close()
        assert b"403" in resp, resp
        print("[wsproxy] forbidden target 403 ok")
        # login
        c = Ws(f"127.0.0.1:{LOGIN}")
        c.send(0x0064, struct.pack("<I", 20240001) + s_fixed("hero", 24)
               + s_fixed("secret", 24))
        p = c.expect(0x0069)
        auth, account_id, login2, char_port, sex = struct.unpack("<IIIHB", p)
        c.close(); print("[ws login] ok account", account_id)
        # char
        c = Ws(f"127.0.0.1:{CHAR}")
        c.send(0x0065, struct.pack("<IIIB", account_id, auth, login2, sex))
        p = c.expect(0x006B)
        assert p[0] >= 1 and read_fixed(p, 6, 24) == "Hero", p.hex()
        c.send(0x0066, struct.pack("<B", 0))
        p = c.expect(0x0071)
        char_id = struct.unpack_from("<I", p, 0)[0]
        x, y = struct.unpack_from("<HH", p, 20)[1], struct.unpack_from("<H", p, 24)[0]
        token = read_fixed(p, 26, 32)
        c.close(); print("[ws char] Hero ->", read_fixed(p, 4, 16), x, y)
        # map
        c = Ws(f"127.0.0.1:{MAP}", obfuscate=True)
        c.send(0x0072, struct.pack("<IIIIB32s", account_id, char_id, auth,
                                   12345, sex, token.encode()))
        p = c.expect(0x0073)
        tick, mx, my, _ = struct.unpack("<IHHB", p)
        print("[ws map] enter", mx, my)
        c.send(0x0085, struct.pack("<HH", mx + 2, my))
        # expect 移動廣播（自身）
        deadline = time.time() + 10
        while True:
            assert time.time() < deadline
            cmd, payload = c.recv_packet()
            if cmd == 0x0086:
                eid, nx, ny = struct.unpack("<IHH", payload)
                if eid == char_id:
                    assert (nx, ny) == (mx + 2, my), (nx, ny); break
        print("[ws map] move ok")
        text = "頁遊你好".encode()
        c.send(0x008C, struct.pack("<H", len(text)) + text)
        deadline = time.time() + 10
        while True:
            assert time.time() < deadline
            cmd, payload = c.recv_packet()
            if cmd == 0x008D:
                tlen = struct.unpack_from("<H", payload, 4)[0]
                if payload[6:6+tlen] == text: break
        print("[ws map] chat ok")
        # NPC 對話：Guide mes/next/menu（選再見）/close 至結束
        talk_guide(c)
        # 商店：0x0090 查 Tool Dealer（npc_sample 商店名，含空格），
        # 0x0091 清單含紅色藥水 501，0x0096 買 1 瓶驗 0x0098
        c.send(0x0090, s_fixed("Tool Dealer", 24))
        p = c.expect(0x0091)
        items = {}
        off = 1
        for _ in range(p[0]):
            item_id, price = struct.unpack_from("<II", p, off)
            items[item_id] = (price, read_fixed(p, off + 8, 24))
            off += 32
        print("[ws map] shop items", items)
        assert items.get(501) == (10, "紅色藥水"), items
        c.send(0x0096, s_fixed("Tool Dealer", 24)
               + struct.pack("<IH", 501, 1))
        p = c.expect(0x0098)
        ok, code, iid, bag, zeny = struct.unpack_from("<BBIHI", p, 0)
        uid = struct.unpack_from("<I", p, 12)[0] if len(p) >= 16 else 0
        print(f"[ws map] buy 501 -> ok={ok} code={code} bag={bag} "
              f"zeny={zeny} uid={uid}")
        assert (ok, code, iid) == (1, 0, 501) and bag >= 1
        # 技能：0x00a4 清單含預設 SM_BASH(5)/AL_HEAL(28)，
        # 0x00a6 施放 AL_HEAL 治自己（target 0，座標自己位置）驗 0x00a7
        c.send(0x00A4)
        p = c.expect(0x00A5)
        skills = {}
        off = 1
        for _ in range(p[0]):
            skill_id, level, sp_cost, rng = struct.unpack_from(
                "<IHHH", p, off)
            cast_ms, cooldown_ms = struct.unpack_from("<II", p, off + 10)
            skills[skill_id] = dict(
                level=level, sp_cost=sp_cost, range=rng, cast_ms=cast_ms,
                cooldown_ms=cooldown_ms, target_type=p[off + 18],
                name=read_fixed(p, off + 19, 24))
            off += 43
        print("[ws map] skills", skills)
        assert skills[5]["level"] >= 1 and skills[5]["sp_cost"] == 8
        assert skills[28]["level"] >= 1 and skills[28]["sp_cost"] == 13
        c.send(0x00A6, struct.pack("<IHIHH", 28, skills[28]["level"], 0,
                                   mx + 2, my))
        p = c.expect(0x00A7)
        ok, code, skill_id, target_id, amount = struct.unpack_from(
            "<BBIIi", p, 0)
        target_hp, hp, max_hp, sp, max_sp = struct.unpack_from(
            "<HHHHH", p, 14)
        cooldown_ms = struct.unpack_from("<I", p, 24)[0]
        print(f"[ws map] cast AL_HEAL -> ok={ok} code={code} "
              f"amount={amount} hp={hp}/{max_hp} sp={sp}/{max_sp} "
              f"cd={cooldown_ms}")
        assert (ok, code, skill_id) == (1, 0, 28) and sp < max_sp
        # 使用物品：0x00ac 紅色藥水 501（剛購買）-> 0x00ad ok
        c.send(0x00AC, struct.pack("<I", 501))
        p = c.expect(0x00AD)
        ok, code, iid, bag = struct.unpack_from("<BBIH", p, 0)
        print(f"[ws map] use 501 -> ok={ok} code={code} bag={bag}")
        assert (ok, code, iid) == (1, 0, 501)
        # 背包裝備實例：0x00c5 -> 0x00c6（42B/項）
        def instances():
            c.send(0x00C5)
            p = c.expect(0x00C6)
            out = []
            for i in range(p[0]):
                o = 1 + i * 42
                uid, item_id = struct.unpack_from("<II", p, o)
                out.append(dict(uid=uid, item_id=item_id,
                                refine=p[o + 8], equipped=p[o + 17],
                                name=read_fixed(p, o + 18, 24)))
            return out
        print("[ws map] instances", instances())
        # 買武器 1101（Tool Dealer 庫存）-> 實例清單出現 -> 穿上/卸下
        c.send(0x0096, s_fixed("Tool Dealer", 24)
               + struct.pack("<IH", 1101, 1))
        p = c.expect(0x0098)
        ok, code, iid = struct.unpack_from("<BBI", p, 0)
        print(f"[ws map] buy 1101 -> ok={ok} code={code}")
        assert (ok, code, iid) == (1, 0, 1101)
        weapon = [i for i in instances() if i["item_id"] == 1101]
        assert weapon, "1101 instance not in bag list"
        uid = weapon[0]["uid"]
        print("[ws map] weapon instance", weapon[0])
        for equip in (1, 0):
            c.send(0x00AE, struct.pack("<IBI", 1101, equip, uid))
            p = c.expect(0x00AF)
            ok, code, iid = struct.unpack_from("<BBI", p, 0)
            attack = struct.unpack_from("<h", p, 6)[0]
            print(f"[ws map] equip={equip} -> ok={ok} code={code} "
                  f"attack_bonus={attack}")
            assert (ok, code, iid) == (1, 0, 1101)
        # 組隊：建立 op1 -> 0x00bc + 0x00bd 隊員含 Hero；列表 op7；離開 op5
        def party(op, name="", target=""):
            c.send(0x00BB, struct.pack("<B", op) + s_fixed(name, 24)
                   + s_fixed(target, 24))
            return c.expect(0x00BC)
        p = party(1, "頁遊隊")
        ok, code, op, party_id = struct.unpack_from("<BBBI", p, 0)
        print(f"[ws map] party create ok={ok} code={code} id={party_id}")
        assert ok == 1 and party_id > 0
        p = c.expect(0x00BD)
        pid, = struct.unpack_from("<I", p, 0)
        pname = read_fixed(p, 4, 24)
        count = p[53]
        members = [read_fixed(p, 54 + i * 47 + 4, 24)
                   for i in range(count)]
        print(f"[ws map] party list {pname} members={members}")
        assert pid == party_id and pname == "頁遊隊" and "Hero" in members
        p = party(7)
        assert struct.unpack_from("<BBBI", p, 0)[0] == 1
        c.expect(0x00BD)
        p = party(5)
        ok, code, op, party_id = struct.unpack_from("<BBBI", p, 0)
        print(f"[ws map] party leave ok={ok} code={code}")
        assert ok == 1
        p = c.expect(0x00BD)
        assert struct.unpack_from("<I", p, 0)[0] == 0
        # 任務清單 0x00a9 -> 0x00aa；傳送點 0x0092 -> 0x0093
        c.send(0x00A9)
        p = c.expect(0x00AA)
        print(f"[ws map] quests count={p[0]}")
        assert len(p) == 1 + p[0] * 73
        c.send(0x0092)
        p = c.expect(0x0093)
        warps = [read_fixed(p, 1 + i * 48, 24) for i in range(p[0])]
        print(f"[ws map] warps {warps}")
        assert len(p) == 1 + p[0] * 48
        # 段C www 完整化：倉庫存/領、公會列表/聊天閘門、
        # 交易狀態、郵件收件匣、拍賣列表（demo 封包）
        c.send(0x0096, s_fixed("Tool Dealer", 24)
               + struct.pack("<IH", 501, 1))
        assert c.expect(0x0098)[0] == 1
        def storage(op, item_id=0, count=0, uid=0):
            c.send(0x00C1, struct.pack("<BIHI", op, item_id, count, uid))
            return c.expect(0x00C3)
        p = storage(1)  # 開倉
        assert p[0] == 1, p.hex()
        p = c.expect(0x00C2); c.expect(0x00C4)
        p = storage(2, 501, 1)  # 存入紅色藥水
        ok, code, op, iid, bag, stored = struct.unpack_from(
            "<BBBIHH", p, 0)
        print(f"[ws map] storage deposit ok={ok} stored={stored}")
        assert ok == 1 and stored >= 1
        p = c.expect(0x00C2)
        sitems = {struct.unpack_from("<I", p, 3 + i * 30)[0]:
                  struct.unpack_from("<H", p, 7 + i * 30)[0]
                  for i in range(p[2])}
        c.expect(0x00C4)
        assert sitems.get(501, 0) >= 1, sitems
        p = storage(3, 501, 1)  # 領出
        assert p[0] == 1, p.hex()
        c.expect(0x00C2); c.expect(0x00C4)
        assert storage(4)[0] == 1  # 關倉
        def guild(op, name="", target=""):
            c.send(0x00BE, struct.pack("<B", op) + s_fixed(name, 24)
                   + s_fixed(target, 24))
            return c.expect(0x00BF)
        p = guild(7)  # 列表（Hero 無公會 -> ok 0，不送 0x00c0）
        print(f"[ws map] guild list ok={p[0]} code={p[1]}")
        p = guild(18, "大家好")  # 公會聊天（無公會 code 4）
        assert p[0] == 0 and p[1] == 4, p.hex()
        print("[ws map] guild chat gate ok")
        c.send(0x00C7, struct.pack("<B", 9) + s_fixed("", 24)
               + struct.pack("<IHII", 0, 0, 0, 0))
        p = c.expect(0x00C8)
        p = c.expect(0x00C9)
        assert read_fixed(p, 0, 24) == "", p.hex()
        print("[ws map] trade state (none) ok")
        c.send(0x00CE, struct.pack("<BI", 2, 0) + s_fixed("", 24)
               + s_fixed("", 32) + s_fixed("", 64)
               + struct.pack("<IHII", 0, 0, 0, 0))
        p = c.expect(0x00CF)
        assert p[0] == 1, p.hex()
        p = c.expect(0x00D0)
        assert len(p) == 1 + p[0] * 74
        print(f"[ws map] mail inbox count={p[0]}")
        c.send(0x00D8, struct.pack("<BIIHIII", 5, 0, 0, 0, 0, 0, 0))
        p = c.expect(0x00D9)
        assert p[0] == 1, p.hex()
        p = c.expect(0x00DA)
        assert len(p) == 1 + p[0] * 82
        print(f"[ws map] auction list count={p[0]}")
        c.close()
        print("www e2e PASS")
    finally:
        proc.terminate()
        try: out, _ = proc.communicate(timeout=5)
        except subprocess.TimeoutExpired:
            proc.kill(); out, _ = proc.communicate()
        print("--- driver output ---"); print(out)
        for path, bak in backups.items():
            if os.path.exists(path): os.remove(path)
            shutil.move(bak, path)

if __name__ == "__main__":
    main()
