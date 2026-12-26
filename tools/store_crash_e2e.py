#!/usr/bin/env python3
"""Crash-recovery e2e for the journal+snapshot account store.

Start the MMORPG skeleton, create a character (journal append), kill -9
the driver, append garbage to the journal tail (torn write), restart:
the character must survive and the torn tail must be reported/dropped.
Existing account data files are backed up and restored."""
import os
import shutil
import struct
import sys

sys.path.insert(0, os.path.dirname(__file__))
import mmorpg_e2e as e2e

FILES = [e2e.DATA_FILE, e2e.SCRIPT_DATA_FILE] + e2e.STORE_FILES
JOURNAL = "mudlib/data/accounts.journal"


def main():
    dll = sys.argv[1] if len(sys.argv) > 1 else \
        "/home/hatch/workspace/.tools/neolith-sharp.dll"
    backups = {}
    for path in FILES:
        if os.path.exists(path):
            backups[path] = path + ".crash-e2e-backup"
            shutil.move(path, backups[path])
    proc = None
    try:
        proc = e2e.start_driver(dll)
        auth, account_id, login2, sex = e2e.login("hero", "secret")
        c, chars = e2e.char_enter(auth, account_id, login2, sex)
        assert [ch["name"] for ch in chars] == ["Hero", "Knight"], chars
        c.send(0x0067, e2e.s_fixed("Survivor", 24) + struct.pack("<HB", 1, 2))
        chars = e2e.parse_char_list(c.expect(0x006B))
        assert [ch["name"] for ch in chars] == ["Hero", "Knight", "Survivor"]
        c.close()
        print("[crash] created Survivor, kill -9 driver")
        proc.kill()
        proc.wait()
        proc = None
        assert os.path.exists(JOURNAL), "journal missing after kill"
        with open(JOURNAL, "ab") as f:
            f.write(b"\x40\x00\x00\x00TORN-TAIL-GARBAGE")
        print("[crash] appended torn tail, restarting")
        proc = e2e.start_driver(dll)
        auth, account_id, login2, sex = e2e.login("hero", "secret")
        c, chars = e2e.char_enter(auth, account_id, login2, sex)
        names = [ch["name"] for ch in chars]
        assert names == ["Hero", "Knight", "Survivor"], names
        c.close()
        out = e2e.stop_driver(proc)
        proc = None
        assert "restored 6 accounts from journal store" in out, out[-2000:]  # hero/mage/rune/dragon 種子
        assert "dropped_tail=" in out and "dropped_tail=0" not in \
            out.split("dropped_tail=")[1][:4], out[-2000:]
        print("CRASH E2E OK: kill -9 + torn journal tail -> "
              "Survivor recovered, tail dropped")
        return 0
    finally:
        if proc is not None:
            proc.kill()
            proc.wait()
        for path in FILES:
            if os.path.exists(path):
                os.remove(path)
            if path in backups and os.path.exists(backups[path]):
                shutil.move(backups[path], path)


if __name__ == "__main__":
    sys.exit(main())
