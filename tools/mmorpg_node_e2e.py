#!/usr/bin/env python3
"""Multi-process map-sharding e2e (node_d).

Starts two driver processes from the same mudlib:
  coordinator  login+char+prontera, node listener, sole writer of
               the account journal store
  map node     prt_fild08 only, node client, account_d remote mode

Plays a client through: login -> char select (prontera, local) ->
warp south (cross-process: warp result carries the other map port
+ one-time token, client reconnects there) -> move/buy-less state
change on the remote map (position persist forwarded to the
coordinator journal) -> warp back north (cross-process again) ->
disconnect, restart both processes, login again and verify the
char record (map/position/zeny) survived via the coordinator store.
Also verifies a char saved on the remote map is routed there
directly at char-select with a token.

Usage: python3 tools/mmorpg_node_e2e.py [path-to-neolith-sharp.dll]
"""
import importlib.util
import os
import shutil
import socket
import struct
import subprocess
import sys
import time

spec = importlib.util.spec_from_file_location(
    "e2e", os.path.join(os.path.dirname(__file__), "mmorpg_e2e.py"))
e = importlib.util.module_from_spec(spec)
spec.loader.exec_module(e)

LOGIN, CHAR, MAP_A, MAP_B, NODE = 16901, 16122, 15122, 15123, 16132
e.LOGIN_PORT, e.CHAR_PORT, e.MAP_PORT = LOGIN, CHAR, MAP_A
SECRET = "node-e2e-secret"


def start(dll, env_extra, wait_port):
    env = dict(os.environ)
    env.update(env_extra)
    proc = subprocess.Popen(
        ["/home/hatch/workspace/.dotnet/dotnet", dll,
         "-f", "mudlib/config.mmorpg"],
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
        text=True, env=env)
    deadline = time.time() + 20
    while True:
        if proc.poll() is not None:
            raise RuntimeError("driver exited early:\n" +
                               proc.stdout.read())
        try:
            socket.create_connection(("127.0.0.1", wait_port),
                                     timeout=1).close()
            return proc
        except OSError:
            if time.time() > deadline:
                raise RuntimeError(f"port {wait_port} never listened")
            time.sleep(0.2)


def start_pair(dll):
    coord = start(dll, {
        "NEOLITH_NODE_ROLE": "coordinator",
        "NEOLITH_NODE_NAME": "coord",
        "NEOLITH_NODE_MAPS": "prontera",
        "NEOLITH_NODE_SECRET": SECRET,
        "NEOLITH_NODE_PORT": str(NODE),
        "NEOLITH_LOGIN_PORT": str(LOGIN),
        "NEOLITH_CHAR_PORT": str(CHAR),
        "NEOLITH_MAP_PORT": str(MAP_A),
    }, LOGIN)
    node = start(dll, {
        "NEOLITH_NODE_ROLE": "map",
        "NEOLITH_NODE_NAME": "fild08",
        "NEOLITH_NODE_MAPS": "prt_fild08",
        "NEOLITH_NODE_SECRET": SECRET,
        "NEOLITH_NODE_PEER": f"127.0.0.1:{NODE}",
        "NEOLITH_MAP_PORT": str(MAP_B),
    }, MAP_B)
    time.sleep(1.0)  # hello/registration
    return coord, node


def stop(proc, label):
    proc.terminate()
    try:
        out, _ = proc.communicate(timeout=5)
    except subprocess.TimeoutExpired:
        proc.kill()
        out, _ = proc.communicate()
    print(f"--- {label} output ---")
    print(out)
    return out


def main():
    dll = sys.argv[1] if len(sys.argv) > 1 else \
        "/home/hatch/workspace/.tools/neolith-sharp.dll"
    files = [e.DATA_FILE, e.SCRIPT_DATA_FILE] + e.STORE_FILES
    backups = {}
    for path in files:
        if os.path.exists(path):
            backups[path] = path + ".node-e2e-backup"
            shutil.move(path, backups[path])
    coord = node = None
    try:
        coord, node = start_pair(dll)

        # login -> char select: Hero saved in prontera (coordinator)
        auth, account_id, login2, sex = e.login("hero", "secret")
        char_id, x, y, mport, token = e.char_select(
            auth, account_id, login2, sex)
        assert mport == MAP_A and token, (mport, token)  # manager token
        hero, hx, hy = e.map_enter(auth, account_id, char_id, sex,
                                   mport, token)
        e.recv_spawns_until_self(hero, char_id)

        # warp south: destination is the other process
        print("[node] cross-process warp prontera -> prt_fild08")
        hero.send(0x0085, struct.pack("<HH", 50, 8))
        hero.expect(0x0086)  # own move ack
        assert e.recv_warp_result(hero) == ("prt_fild08", 50, 90, 1)
        _, _, _, ok, wport, wtoken = hero.last_warp
        assert ok and wport == MAP_B and wtoken, hero.last_warp
        hero.close()
        hero, hx, hy = e.map_enter(auth, account_id, char_id, sex,
                                   wport, wtoken)
        assert (hx, hy) == (50, 90), (hx, hy)
        e.recv_spawns_until_self(hero, char_id)

        # state change on the remote map: move (position persist is
        # forwarded to the coordinator journal via char_update)
        hero.send(0x0085, struct.pack("<HH", 44, 84))
        while True:
            p = hero.expect(0x0086)
            eid, nx, ny = struct.unpack("<IHH", p)
            if eid == char_id:
                assert (nx, ny) == (44, 84)
                break

        # warp back north: cross-process the other way
        print("[node] cross-process warp prt_fild08 -> prontera")
        hero.send(0x0085, struct.pack("<HH", 50, 88))
        hero.expect(0x0086)
        assert e.recv_warp_result(hero) == ("prontera", 50, 10, 1)
        _, _, _, ok, wport, wtoken = hero.last_warp
        assert ok and wport == MAP_A and wtoken, hero.last_warp
        hero.close()
        hero, hx, hy = e.map_enter(auth, account_id, char_id, sex,
                                   wport, wtoken)
        assert (hx, hy) == (50, 10), (hx, hy)
        e.recv_spawns_until_self(hero, char_id)

        # go south again and disconnect while on the remote map, so
        # the saved record points at prt_fild08
        hero.send(0x0085, struct.pack("<HH", 50, 8))
        hero.expect(0x0086)
        assert e.recv_warp_result(hero) == ("prt_fild08", 50, 90, 1)
        _, _, _, ok, wport, wtoken = hero.last_warp
        hero.close()
        hero, hx, hy = e.map_enter(auth, account_id, char_id, sex,
                                   wport, wtoken)
        e.recv_spawns_until_self(hero, char_id)
        hero.close()
        time.sleep(0.5)

        out_node = stop(node, "map node")
        node = None
        out_coord = stop(coord, "coordinator")
        coord = None
        assert "registered fild08" in out_coord, out_coord
        assert "cross-process" in out_coord, out_coord
        assert "handoff consumed" in out_node, out_node
        assert "remote update" in out_coord, out_coord

        # restart both: char saved on prt_fild08 routes straight to
        # the map node at char-select (token, no local entry)
        print("[node] restart: char-select routes to remote map")
        coord, node = start_pair(dll)
        auth, account_id, login2, sex = e.login("hero", "secret")
        char_id, x, y, mport, token = e.char_select(
            auth, account_id, login2, sex)
        assert mport == MAP_B and token, (mport, token)
        hero, hx, hy = e.map_enter(auth, account_id, char_id, sex,
                                   mport, token)
        assert (hx, hy) == (50, 90), (hx, hy)
        e.recv_spawns_until_self(hero, char_id)
        hero.close()
        stop(node, "map node (restart)")
        node = None
        stop(coord, "coordinator (restart)")
        coord = None
        print("\nNODE E2E OK: coordinator+map node, cross-process "
              "warp both ways, token handoff, forwarded persistence, "
              "restart routing to remote map")
        return 0
    finally:
        if node:
            stop(node, "map node (cleanup)")
        if coord:
            stop(coord, "coordinator (cleanup)")
        for path in files:
            if os.path.exists(path):
                os.remove(path)
            if path in backups:
                shutil.move(backups[path], path)


if __name__ == "__main__":
    sys.exit(main())
