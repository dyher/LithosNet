#!/usr/bin/env python3
# 神劍模擬 client e2e：照封包表框架公式獨立加解密。
# 登入11042 -> 列表 -> Game2011 -> 角色 -> 選角210 -> 211 ->
# 分頁 -> cmd44 AOI -> 聊天/移動/攻擊。真 client 未實測。
import socket, struct, sys, random
LOGIN_PORT=int(sys.argv[1]) if len(sys.argv)>1 else 11042
GAME_PORT=int(sys.argv[2]) if len(sys.argv)>2 else 2011
def enc(key, plain, marker):
    r=random.randrange(256)
    body=bytes(((~b)+key[i%len(key)]+r)&0xff for i,b in enumerate(plain))
    return struct.pack('<HBB', (~len(plain))&0xffff, (~r)&0xff, marker)+body
class Conn:
    def __init__(self,port,key,marker):
        self.s=socket.create_connection(('127.0.0.1',port),timeout=5)
        self.key=key; self.marker=marker; self.buf=b''
    def send(self,cmd,payload=b''):
        self.s.sendall(enc(self.key,struct.pack('<I',cmd)+payload,self.marker))
    def recv(self):
        while len(self.buf)<4:
            d=self.s.recv(65536)
            if not d: raise EOFError('closed')
            self.buf+=d
        ln=(~struct.unpack('<H',self.buf[:2])[0])&0xffff
        while len(self.buf)<4+ln:
            d=self.s.recv(65536)
            if not d: raise EOFError('closed')
            self.buf+=d
        frame,self.buf=self.buf[:4+ln],self.buf[4+ln:]
        r=(~frame[2])&0xff
        plain=bytes((~((b-self.key[i%len(self.key)]-r)&0xff))&0xff
                    for i,b in enumerate(frame[4:]))
        return struct.unpack('<I',plain[:4])[0],plain[4:]
    def expect(self,cmd):
        c,p=self.recv(); assert c==cmd,(c,cmd,p); return p
def fixed(s,n): b=s.encode(); return b[:n].ljust(n,b'\0')
# Login
c=Conn(LOGIN_PORT,b'LOGIN',0xff)
p=c.expect(5); assert b'GodSword Login Server' in p,p
c.send(5,b'GodSword Player'+bytes([3,0,8]))
assert c.expect(6)==b'KIWI'
c.send(7,fixed('hero',20)+fixed('secret',20))
p=c.expect(16); assert p[0]==1 and len(p)==73,len(p)
name=p[1:33].split(b'\0')[0]; ip=p[33:49].split(b'\0')[0]
port=struct.unpack('<I',p[49:53])[0]
print('server list',name,ip,port); assert port==GAME_PORT
c.s.close()
# Game
g=Conn(GAME_PORT,b'GODSWORD',0x00)
assert b'GodSword Game Server' in g.expect(5)
g.send(5,b'GodSword Player'+bytes([3,0,8])); assert g.expect(6)==b'KIWI'
g.send(7,fixed('hero',20)+fixed('secret',20))
g.send(33); p=g.expect(30); assert len(p)==64,len(p)
slot0=p[:32]; print('char slot0',slot0[:12])
assert slot0[:4]==b'Hero'
# 選角 cmd32: 32B角色+slot byte
g.send(32,slot0+bytes([0])); assert g.expect(21)[0]==1
p=g.expect(51); op=struct.unpack('<I',p[:4])[0]
assert op==210 and len(p)==4+356,(op,len(p))
char_num=struct.unpack('<H',p[4:6])[0]; print('210 char_num',char_num)
g.send(43); p=g.expect(51)
assert struct.unpack('<I',p[:4])[0]==211 and len(p)==4+252
for page,exp in [(2,246),(3,265),(4,266)]:
    g.send(42,bytes([page])); p=g.expect(51)
    assert struct.unpack('<I',p[:4])[0]==exp
g.send(44); p=g.expect(51)
ops=[]; off=0
sizes={212:84,213:24,214:52}
while off<len(p):
    op=struct.unpack('<I',p[off:off+4])[0]; ops.append(op)
    off+=4+sizes[op]
print('AOI ops',ops); assert ops.count(213)==4 and ops.count(214)==2
# 聊天 op100 / 移動101 / 攻擊102
text='hello'.encode()
inner=struct.pack('<IHH',100,char_num,len(text))+text
g.send(50,inner); p=g.expect(51)
assert struct.unpack('<I',p[:4])[0]==220 and text in p
g.send(50,struct.pack('<IHHHH',101,char_num,101,102,0))
p=g.expect(51); assert struct.unpack('<I',p[:4])[0]==221
# 內容接線：算命->學技能裝格->打怪掉落拾取->商店買賣->陣營
import re
def chat_cmd(text):
    b=text.encode()
    g.send(50,struct.pack('<IHH',100,char_num,len(b))+b)
def expect_text(sub, tries=30):
    for _ in range(tries):
        c,p=g.recv()
        if sub.encode() in p: return p
    raise AssertionError('not found '+sub)
chat_cmd('/fortune'); expect_text('天命已揭露'); print('fortune ok')
chat_cmd('/learn 1'); expect_text('學會技能')
chat_cmd('/equipskill 1'); expect_text('技能格 5/25'); print('skill slots ok')
gid=None
for i in range(10):
    g.send(50,struct.pack('<IHH',102,char_num,3001))
    for _ in range(10):
        c,p=g.recv()
        m=re.search(rb'gid=(\d+)',p)
        if m: gid=int(m.group(1)); break
        if 'HP'.encode() in p: break
    if gid: break
assert gid, 'no drop'
print('drop gid',gid)
chat_cmd(f'/pickup {gid}'); expect_text('拾取')
chat_cmd('/shop'); expect_text('武器店老闆娘')
chat_cmd('/buy 0'); expect_text('買下')
chat_cmd('/sell 2'); expect_text('賣出')
chat_cmd('/faction blue'); expect_text('已加入陣營')
chat_cmd('/status'); p=expect_text('官階'); print('status ok')
g.send(0)
for _ in range(20):
    c,p=g.recv()
    if c==1: break
print('SJ CLIENT E2E PASSED')
