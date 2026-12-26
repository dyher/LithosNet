#!/usr/bin/env python3
"""telnet IAC/no-echo e2e：模擬 telnet 客戶端驗證 driver 協商層。

迷你 mudlib（暫存目錄）：logon 問名字 → input_to(...,1) 問密碼
（no-echo）→ get_char 讀一個字元 → process_input 收指令。
驗證：開場 WILL SGA / DO TTYPE / DO NAWS、TTYPE SEND、NAWS 子協商
（含 0xFF 跳脫）、未知選項 DONT/WONT、GMCP 子協商跳過、
DO ECHO 平時回 WONT、密碼期 WILL ECHO→結束 WONT ECHO、
中文 UTF-8 行組裝、退格修正、get_char 中文字元。
用法：python3 tools/telnet_e2e.py [neolith-sharp.dll]
"""
import os, shutil, socket, subprocess, sys, tempfile, time

IAC, DONT, DO, WONT, WILL, SB, SE = 255, 254, 253, 252, 251, 250, 240
ECHO, SGA, TTYPE, NAWS = 1, 3, 24, 31

USER_LPC = r'''
string name;
void logon() {
    write("name:");
    input_to("get_name", 0);
}
void get_name(string n) {
    name = n;
    write("pass:");
    input_to("get_pass", 1, n);
}
void get_pass(string p, string n) {
    write("got:" + n + ":" + p + "\n");
    write("key:");
    get_char("get_key", 0);
}
void get_key(string k) {
    write("key=" + k + "\n");
}
void process_input(string line) {
    write("cmd:" + line + "\n");
}
void net_dead() { destruct(this_object()); }
'''

MASTER_LPC = r'''
object connect() { return clone_object("/clone/user"); }
string *epilog(int load_empty) { return ({}); }
void preload(string file) {}
'''

def build_lib(root, port):
    os.makedirs(os.path.join(root, "adm/obj"))
    os.makedirs(os.path.join(root, "clone"))
    os.makedirs(os.path.join(root, "log"))
    os.makedirs(os.path.join(root, "include"))
    with open(os.path.join(root, "config.telnet"), "w") as f:
        f.write(f"""name : TelnetE2E
mud ip : 127.0.0.1
port number : {port}
mudlib directory : .
master file : /adm/obj/master
log directory : /log
include directories : /include
maximum evaluation cost : 3000000
heartbeat interval : 2
""")
    with open(os.path.join(root, "adm/obj/master.lpc"), "w") as f:
        f.write(MASTER_LPC)
    with open(os.path.join(root, "clone/user.lpc"), "w") as f:
        f.write(USER_LPC)

class Client:
    def __init__(self, port):
        self.sock = socket.create_connection(("127.0.0.1", port), timeout=5)
        self.buf = b""
    def send(self, data):
        if isinstance(data, str): data = data.encode()
        self.sock.sendall(data)
    def expect(self, needle, what):
        if isinstance(needle, str): needle = needle.encode()
        deadline = time.time() + 5
        while needle not in self.buf:
            if time.time() > deadline:
                raise AssertionError(f"timeout waiting {what}: {needle!r} not in {self.buf!r}")
            chunk = self.sock.recv(4096)
            if not chunk:
                raise AssertionError(f"closed waiting {what}, buf={self.buf!r}")
            self.buf += chunk
        idx = self.buf.index(needle) + len(needle)
        seen, self.buf = self.buf[:idx], self.buf[idx:]
        return seen

def main():
    args = [a for a in sys.argv[1:] if not a.startswith("--")]
    dll = args[0] if args else os.path.expanduser(
        "~/workspace/.tools/neolith-sharp.dll")
    dotnet = os.path.expanduser("~/workspace/.dotnet/dotnet")
    port = 14401
    root = tempfile.mkdtemp(prefix="telnet-e2e-", dir=os.path.expanduser("~/workspace/.tools"))
    build_lib(root, port)
    proc = subprocess.Popen(
        [dotnet, dll, "-f", os.path.join(root, "config.telnet")],
        cwd=root, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    try:
        # 等 port 開
        deadline = time.time() + 15
        while True:
            try:
                c = Client(port); break
            except OSError:
                if time.time() > deadline: raise
                time.sleep(0.2)
        # 開場協商
        c.expect(bytes([IAC, WILL, SGA]), "WILL SGA")
        c.expect(bytes([IAC, DO, TTYPE]), "DO TTYPE")
        c.expect(bytes([IAC, DO, NAWS]), "DO NAWS")
        c.expect("name:", "name prompt")
        # 客戶端回應：TTYPE/NAWS 願意、未知選項、GMCP 子協商、NOP
        c.send(bytes([IAC, WILL, TTYPE, IAC, WILL, NAWS]))
        c.expect(bytes([IAC, SB, TTYPE, 1, IAC, SE]), "TTYPE SEND")
        # NAWS 寬 255（0x00FF，FF 雙寫跳脫）高 24
        c.send(bytes([IAC, SB, NAWS, 0, IAC, IAC, 0, 24, IAC, SE]))
        c.send(bytes([IAC, SB, TTYPE, 0]) + b"xterm-256color" + bytes([IAC, SE]))
        c.send(bytes([IAC, WILL, 99]))          # 未知選項 → DONT
        c.expect(bytes([IAC, DONT, 99]), "DONT unknown")
        c.send(bytes([IAC, DO, 99]))            # 未知選項 → WONT
        c.expect(bytes([IAC, WONT, 99]), "WONT unknown")
        c.send(bytes([IAC, DO, ECHO]))          # 平時 DO ECHO → WONT（本地回顯）
        c.expect(bytes([IAC, WONT, ECHO]), "WONT ECHO idle")
        c.send(bytes([IAC, SB, 201]) + b"Core.Hello {}" + bytes([IAC, SE, IAC, 241]))
        # 中文名字（UTF-8 行組裝）→ 密碼期 WILL ECHO 關回顯
        c.send("王小明\r\n")
        c.expect("pass:", "pass prompt")
        c.expect(bytes([IAC, WILL, ECHO]), "WILL ECHO password")
        # 密碼含退格修正：s3creX<DEL>t → s3cret；結束恢復 WONT ECHO
        c.send(b"s3creX\x7ft\r\n")
        c.expect(bytes([IAC, WONT, ECHO]), "WONT ECHO restore")
        c.expect("got:王小明:s3cret", "name+pass assembled")
        c.expect("key:", "key prompt")
        c.send("中")                            # get_char 中文字元組裝
        c.expect("key=中", "get_char utf8")
        c.send("say 你好世界\r\n")              # 一般指令中文行
        c.expect("cmd:say 你好世界", "chinese command line")
        print("TELNET E2E PASSED")
    finally:
        proc.kill()
        try:
            out = proc.communicate(timeout=5)[0].decode(errors="replace")
        except Exception:
            out = ""
        shutil.rmtree(root, ignore_errors=True)
        if "--verbose" in sys.argv:
            print(out[-2000:])

if __name__ == "__main__":
    main()
