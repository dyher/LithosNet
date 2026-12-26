#!/usr/bin/env python3
"""Hercules .conf 全量匯入量化檢查（雙相容第二輸入）。

把 LPC resource daemon（item_d/mob_d/skill_d/quest_d 經
resource_d）指向使用者自己的 Hercules 樹：先逐檔解析
db/*.conf 與 db/<mode>/*.conf 全部檔案（計時、筆數、
failures 明列），再以 load_conf 載入 item_db/mob_db/
skill_db/skill_tree/job_db（parse）/quest_db/castle_db
（parse）並抽查欄位（item 名稱/價格、mob HP、skill
名稱/SP、技能樹前置、quest 目標等；Hercules 值與
rAthena 不同處如 Red Potion Buy 50、Poring Hp 60 正是
雙相容證據）。不複製任何內容進 repo：暫時 overlay
mudlib 以 symlink 掛載本 repo mudlib 與 Hercules 樹於
/hercules，與使用者自行接線方式相同
(resource_d->set_root("/hercules") + set_path(..._conf))。

Usage:
    python3 tools/hercules_import.py [--hercules DIR] [--mode re]
                                     [--dll PATH] [--dotnet PATH]

--hercules 預設 $HERCULES_DIR，否則 repo 旁的 reference
checkout（../../reference/Hercules）。--mode 為 db 子目錄
（re / pre-re）。Exit code 0 iff 全部檔案解析成功且抽查
全過。每檔/每 db 牆鐘時間由 driver 的 "[hercules]" 標記行量測。
"""
import argparse
import os
import subprocess
import sys
import tempfile
import time

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def default_hercules():
    env = os.environ.get("HERCULES_DIR")
    if env:
        return env
    return os.path.normpath(os.path.join(
        REPO, "..", "..", "reference", "Hercules"))


def conf_files(hercules, mode):
    """db/*.conf + db/<mode>/*.conf，相對樹根排序清單。"""
    rels = []
    for sub in ("db", os.path.join("db", mode)):
        folder = os.path.join(hercules, sub)
        if not os.path.isdir(folder):
            continue
        for name in sorted(os.listdir(folder)):
            if name.endswith(".conf"):
                rels.append(os.path.join(sub, name))
    return rels


def build_overlay(hercules, mode):
    """Temp mudlib: symlinks to repo mudlib + Hercules at /hercules."""
    overlay = tempfile.mkdtemp(prefix="neolith-hercules-")
    mudlib = os.path.join(REPO, "mudlib")
    for entry in os.listdir(mudlib):
        os.symlink(os.path.join(mudlib, entry),
                   os.path.join(overlay, entry))
    os.symlink(os.path.abspath(hercules),
               os.path.join(overlay, "hercules"))
    with open(os.path.join(overlay, "hercules_manifest.txt"), "w") as f:
        f.write("\n".join(conf_files(hercules, mode)) + "\n")
    with open(os.path.join(overlay, "import_master.lpc"), "w") as f:
        f.write('inherit "/adm/obj/master_demo";\n'
                'void epilog(int load_empty) {\n'
                '    if (load_empty) return;\n'
                '    load_object("/adm/hercules_import_check")'
                '->run("/hercules", "%s");\n'
                '}\n' % mode)
    config = os.path.join(overlay, "config.import")
    with open(config, "w") as f:
        f.write("name : NeolithSharp-HerculesImportCheck\n"
                "mud ip : 0.0.0.0\n"
                "port number : 0\n"
                "mudlib directory : .\n"
                "master file : /import_master\n"
                "simulated efun file : /adm/simul_efun\n"
                "log directory : /log\n"
                "include directories : /include\n"
                "global include file : <globals.h>\n"
                "default fail message : What?\n"
                "maximum evaluation cost : 100000000\n"
                "maximum call depth : 100\n"
                "heartbeat interval : 1\n")
    return overlay, config


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--hercules", default=default_hercules(),
                    help="Hercules checkout directory")
    ap.add_argument("--mode", default="re",
                    help="db subdirectory (re / pre-re)")
    ap.add_argument("--dll", default="/home/hatch/workspace/.tools/"
                                     "neolith-sharp.dll")
    ap.add_argument("--dotnet", default="/home/hatch/workspace/.dotnet/"
                                        "dotnet")
    args = ap.parse_args()

    probe = os.path.join(args.hercules, "db", args.mode, "item_db.conf")
    if not os.path.isfile(probe):
        print(f"hercules tree not found at {args.hercules} "
              f"(pass --hercules DIR)", file=sys.stderr)
        return 2
    files = conf_files(args.hercules, args.mode)
    print(f"[hercules] tree={args.hercules} mode={args.mode} "
          f"conf_files={len(files)}")

    overlay, config = build_overlay(args.hercules, args.mode)
    proc = subprocess.Popen(
        [args.dotnet, args.dll, "-f", config],
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    marks = {}
    durations = {}
    failures = 0
    t0 = time.time()
    try:
        for line in proc.stdout:
            now = time.time()
            line = line.rstrip("\n")
            print(f"[{now - t0:6.2f}s] {line}")
            parts = line.split()
            if line.startswith("[hercules] ") and \
                    line.endswith(" start"):
                # file 行: [hercules] file <rel> start
                # db 行:   [hercules] <db> start
                key = ("file " + parts[2]) if parts[1] == "file" \
                    else parts[1]
                marks[key] = now
            elif line.startswith("[hercules] ") and " rows=" in line:
                key = ("file " + parts[2]) if parts[1] == "file" \
                    else parts[1]
                if key in marks:
                    durations[key] = now - marks[key]
            elif " FAIL " in line:
                failures += 1
        proc.wait(timeout=180)
    except subprocess.TimeoutExpired:
        proc.kill()
        print("[hercules] driver timed out", file=sys.stderr)
        return 1
    finally:
        for entry in os.listdir(overlay):
            os.unlink(os.path.join(overlay, entry))
        os.rmdir(overlay)

    print("[hercules] ---- load times ----")
    for name, secs in durations.items():
        print(f"[hercules] {name} {secs:.2f}s")
    print(f"[hercules] total wall {time.time() - t0:.2f}s "
          f"driver exit={proc.returncode} failures={failures}")
    return 0 if proc.returncode == 0 and failures == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
