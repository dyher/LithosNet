#!/usr/bin/env python3
"""Full rAthena database import check for the MMORPG resource layer.

Points the LPC resource daemons (item_d/mob_d/skill_d via resource_d)
at a real rAthena checkout and loads db/item_db.yml, db/mob_db.yml,
db/skill_db.yml, db/skill_tree.yml and db/quest_db.yml through
their Footer Imports chains
(db/item_db.yml -> db/re/item_db.yml -> item_db_usable/equip/etc.yml,
Mode-filtered), then spot-checks well-known rows (PORING Hp 55 /
8 drops, Red_Potion Buy 10, NV_BASIC/SM_BASH, Swordman
skill tree SM_MAGNUM requires SM_BASH 5, NV_TRICKDEAD Exclude). Nothing is copied
into the repo: a throwaway overlay mudlib in a temp directory
symlinks this repo's mudlib and mounts the rAthena tree at /rathena,
which is exactly how a user would wire their own tree in
(resource_d->set_root("/rathena") + set_path(...)).

Usage:
    python3 tools/rathena_import.py [--rathena DIR] [--mode Renewal]
                                    [--dll PATH] [--dotnet PATH]

--rathena defaults to $RATHENA_DIR, else the reference checkout next
to this repo (../../original/default-workspace/reference/rathena).
Exit code 0 iff every spot check passes. Per-database wall time is
measured from the driver's "[import]" marker lines.
"""
import argparse
import os
import subprocess
import sys
import tempfile
import time

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def default_rathena():
    env = os.environ.get("RATHENA_DIR")
    if env:
        return env
    cand = os.path.normpath(os.path.join(
        REPO, "..", "..", "original", "default-workspace",
        "reference", "rathena"))
    return cand


def build_overlay(rathena, mode):
    """Temp mudlib: symlinks to repo mudlib + rAthena at /rathena."""
    overlay = tempfile.mkdtemp(prefix="neolith-import-")
    mudlib = os.path.join(REPO, "mudlib")
    for entry in os.listdir(mudlib):
        os.symlink(os.path.join(mudlib, entry), os.path.join(overlay, entry))
    os.symlink(os.path.abspath(rathena), os.path.join(overlay, "rathena"))
    # Master whose epilog runs the import check and shuts down.
    with open(os.path.join(overlay, "import_master.lpc"), "w") as f:
        f.write('inherit "/adm/obj/master_demo";\n'
                'void epilog(int load_empty) {\n'
                '    if (load_empty) return;\n'
                '    load_object("/adm/import_check")'
                '->run("/rathena", "%s");\n'
                '}\n' % mode)
    config = os.path.join(overlay, "config.import")
    with open(config, "w") as f:
        f.write("name : NeolithSharp-ImportCheck\n"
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
    ap.add_argument("--rathena", default=default_rathena(),
                    help="rAthena checkout directory")
    ap.add_argument("--mode", default="Renewal",
                    help="import Mode filter (Renewal/Prerenewal)")
    ap.add_argument("--dll", default="/home/hatch/workspace/.tools/"
                                     "neolith-sharp.dll")
    ap.add_argument("--dotnet", default="/home/hatch/workspace/.dotnet/"
                                        "dotnet")
    args = ap.parse_args()

    if not os.path.isfile(os.path.join(args.rathena, "db", "item_db.yml")):
        print(f"rathena tree not found at {args.rathena} "
              f"(pass --rathena DIR)", file=sys.stderr)
        return 2
    print(f"[import] rathena={args.rathena} mode={args.mode}")

    overlay, config = build_overlay(args.rathena, args.mode)
    proc = subprocess.Popen(
        [args.dotnet, args.dll, "-f", config],
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    marks = {}          # db name -> start timestamp
    durations = {}
    failures = 0
    t0 = time.time()
    try:
        for line in proc.stdout:
            now = time.time()
            line = line.rstrip("\n")
            print(f"[{now - t0:6.2f}s] {line}")
            if line.startswith("[import] ") and line.endswith(" start"):
                marks[line.split()[1]] = now
            elif line.startswith("[import] ") and " rows=" in line:
                db = line.split()[1]
                if db in marks:
                    durations[db] = now - marks[db]
            elif " FAIL " in line:
                failures += 1
        proc.wait(timeout=120)
    except subprocess.TimeoutExpired:
        proc.kill()
        print("[import] driver timed out", file=sys.stderr)
        return 1
    finally:
        # overlay holds only symlinks + two generated files
        for entry in os.listdir(overlay):
            os.unlink(os.path.join(overlay, entry))
        os.rmdir(overlay)

    for db, secs in durations.items():
        print(f"[import] {db} load time {secs:.2f}s")
    print(f"[import] total wall {time.time() - t0:.2f}s "
          f"driver exit={proc.returncode} failures={failures}")
    return 0 if proc.returncode == 0 and failures == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
