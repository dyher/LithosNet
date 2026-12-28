#!/usr/bin/env python3
"""Windows CI smoke：真 Windows runner 上驗 driver 可跑。

最小 fixture lib（暫存目錄，不進 repo 素材）：
- master connect(int port) 依 port 綁表現模式（8888=marker、5555=text），
  驗證 connect(port) 修復：lib 連線時分得出 WS／telnet。
- telnet 5555：登入問名 → 回 hello，全程零標記幀。
- WebSocket 8888：不送任何指令，進世界即收到 $7900$ 標記幀（ESC 結尾）。

用法：python tools/windows_smoke.py <neolith-sharp.exe 路徑>
"""
import base64
import os
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import time

WS_PORT, TELNET_PORT = 8888, 5555
ESC = b"\x1b"

MASTER_LPC = r'''
object connect(int port) {
    object ob = clone_object("/clone/user");
    ob->set_present_port(port);
    return ob;
}
string *epilog(int load_empty) { return ({}); }
void preload(string file) {}
'''

USER_LPC = r'''
int present_port;
void set_present_port(int p) { present_port = p; }
void logon() {
    if (present_port == 8888) {
        // 標記模式：照人在江湖原版 $7900$ 全狀態幀形狀（32 整數逗號串）
        write("$7900$ 1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,"
              "17,18,19,20,21,22,23,24,25,26,27,28,29,30,31,32,smoke"
              + "\u001b");
    } else {
        write("welcome text mode\nname:");
        input_to("get_name", 0);
    }
}
void get_name(string n) { write("hello:" + n + "\n"); }
void net_dead() { destruct(this_object()); }
'''


def build_lib(root):
    for d in ("adm/obj", "clone", "log", "include", "www"):
        os.makedirs(os.path.join(root, d), exist_ok=True)
    with open(os.path.join(root, "config.smoke"), "w", encoding="utf-8") as f:
        f.write(f"""name : WindowsSmoke
mud ip : 127.0.0.1
external_port_1 : websocket {WS_PORT}
external_port_2 : telnet {TELNET_PORT}
websocket http dir : www
mudlib directory : .
master file : /adm/obj/master
log directory : /log
include directories : /include
maximum evaluation cost : 3000000
heartbeat interval : 2
""")
    with open(os.path.join(root, "adm/obj/master.lpc"), "w", encoding="utf-8") as f:
        f.write(MASTER_LPC)
    with open(os.path.join(root, "clone/user.lpc"), "w", encoding="utf-8") as f:
        f.write(USER_LPC)
    with open(os.path.join(root, "www/index.html"), "w", encoding="utf-8") as f:
        f.write("<html><body>smoke</body></html>")


def wait_port(port, proc, timeout=30):
    deadline = time.time() + timeout
    while time.time() < deadline:
        if proc.poll() is not None:
            raise AssertionError(f"driver exited early rc={proc.returncode}")
        try:
            s = socket.create_connection(("127.0.0.1", port), timeout=2)
            return s
        except OSError:
            time.sleep(0.3)
    raise AssertionError(f"port {port} not open in {timeout}s")


def recv_until(sock, needle, timeout=10):
    buf = b""
    deadline = time.time() + timeout
    sock.settimeout(2)
    while needle not in buf:
        if time.time() > deadline:
            raise AssertionError(f"timeout waiting {needle!r}, got {buf!r}")
        try:
            chunk = sock.recv(65536)
        except socket.timeout:
            continue
        if not chunk:
            raise AssertionError(f"closed waiting {needle!r}, got {buf!r}")
        buf += chunk
    return buf


def telnet_check(proc):
    s = wait_port(TELNET_PORT, proc)
    try:
        buf = recv_until(s, b"name:")
        assert b"welcome text mode" in buf, buf
        assert b"$7900$" not in buf, f"telnet 不應有標記幀: {buf!r}"
        s.sendall(b"smokeuser\r\n")
        buf = recv_until(s, b"hello:smokeuser")
        assert b"$7900$" not in buf, f"telnet 不應有標記幀: {buf!r}"
        print("telnet 5555 登入 OK（零標記幀）")
    finally:
        s.close()


def ws_check(proc):
    s = wait_port(WS_PORT, proc)
    try:
        key = base64.b64encode(os.urandom(16)).decode()
        req = (f"GET / HTTP/1.1\r\nHost: 127.0.0.1:{WS_PORT}\r\n"
               "Upgrade: websocket\r\nConnection: Upgrade\r\n"
               f"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n")
        s.sendall(req.encode())
        buf = recv_until(s, b"\r\n\r\n")
        head, _, rest = buf.partition(b"\r\n\r\n")
        assert b"101" in head.split(b"\r\n")[0], head
        # 收 WS 幀直到看到 $7900$ ... ESC
        data = rest
        deadline = time.time() + 10
        s.settimeout(2)
        while b"$7900$" not in data or ESC not in data.split(b"$7900$", 1)[1]:
            if time.time() > deadline:
                raise AssertionError(f"WS 未收到標記幀，got {data!r}")
            try:
                chunk = s.recv(65536)
            except socket.timeout:
                continue
            if not chunk:
                raise AssertionError(f"WS closed, got {data!r}")
            data += chunk
        print("websocket 8888 標記幀 $7900$ OK（connect(port) 分派生效）")
    finally:
        s.close()


def main():
    # Windows 主控台預設 cp1252，印中文斷言訊息會炸；強制 utf-8。
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
    if len(sys.argv) < 2:
        print("usage: windows_smoke.py <neolith-sharp exe/dll 路徑>")
        return 2
    exe = os.path.abspath(sys.argv[1])
    root = tempfile.mkdtemp(prefix="win-smoke-")
    build_lib(root)
    cmd = [exe, "-f", os.path.join(root, "config.smoke")]
    if exe.endswith(".dll"):
        cmd = ["dotnet", exe, "-f", os.path.join(root, "config.smoke")]
    proc = subprocess.Popen(cmd, cwd=root, stdout=subprocess.PIPE,
                            stderr=subprocess.STDOUT)
    try:
        telnet_check(proc)
        ws_check(proc)
        print("WINDOWS SMOKE PASSED")
        return 0
    finally:
        proc.kill()
        try:
            out = proc.communicate(timeout=5)[0].decode(errors="replace")
            print("--- driver output tail ---")
            print(out[-2000:])
        except Exception:
            pass
        shutil.rmtree(root, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
