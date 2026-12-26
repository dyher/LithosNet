#!/usr/bin/env python3
"""Measure npc script parse rate + unsupported commands.

Extracts script/function bodies from rAthena-shape npc files
(tab-separated header lines), then asks the driver's generic script
engine (mmorpg_script_parse) to parse each body and cross-checks the
commands used against script_d's implemented handler subset.

Usage:
    python3 tools/npc_script_parse.py [PATH ...] [--dll PATH]

PATH may be npc files or directories (searched recursively for
*.txt). With no PATH it measures the hand-written samples in
mudlib/data/script_samples/ plus the Guide in npc_sample.txt.
Point it at a real rAthena npc/ tree to measure that: nothing is
copied into the repo, bodies go to a throwaway overlay mudlib.

Exit code 0 iff every extracted body parses (unsupported *commands*
are reported but do not fail the parse rate).
"""
import argparse
import os
import shutil
import subprocess
import sys
import tempfile

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def extract_bodies(path):
    """Yield (name, body) for script/function NPCs in one npc file."""
    with open(path, encoding="utf-8", errors="replace") as f:
        lines = f.read().split("\n")
    i = 0
    in_block_comment = False
    while i < len(lines):
        line = lines[i]
        i += 1
        t = line.strip()
        if in_block_comment:
            if "*/" in line:
                in_block_comment = False
            continue
        if t.startswith("/*"):
            if "*/" not in t[2:]:
                in_block_comment = True
            continue
        if not t or t.startswith("//"):
            continue
        fields = line.split("\t")
        if len(fields) < 4:
            continue
        typ, name, rest = fields[1].strip(), fields[2].strip(), fields[3]
        if typ not in ("script", "function") or "{" not in rest:
            continue
        # body may start (and end) on the header line itself:
        #   ... \t973,{ end; }        (one-line body)
        #   ... \t973,{ mes "x";      (opens and continues)
        after = rest.split("{", 1)[1]
        depth = 1
        body = []
        # scan the remainder of the header line for brace balance
        in_str = False
        j = 0
        while j < len(after) and depth > 0:
            ch = after[j]
            if in_str:
                if ch == "\\":
                    j += 1
                elif ch == '"':
                    in_str = False
            elif ch == '"':
                in_str = True
            elif ch == "/" and j + 1 < len(after) and after[j + 1] == "/":
                break
            elif ch == "{":
                depth += 1
            elif ch == "}":
                depth -= 1
                if depth == 0:
                    body.append(after[:j])
            j += 1
        if depth == 0:
            yield name, "\n".join(body) + "\n"
            continue
        if after.strip():
            body.append(after)
        while i < len(lines) and depth > 0:
            bl = lines[i]
            i += 1
            in_str = False
            j = 0
            while j < len(bl):
                ch = bl[j]
                if in_str:
                    if ch == "\\":
                        j += 1
                    elif ch == '"':
                        in_str = False
                elif ch == '"':
                    in_str = True
                elif ch == "/" and j + 1 < len(bl) and bl[j + 1] == "/":
                    break
                elif ch == "{":
                    depth += 1
                elif ch == "}":
                    depth -= 1
                j += 1
            if depth > 0:
                body.append(bl)
        yield name, "\n".join(body) + "\n"


def collect(paths):
    bodies = []
    for p in paths:
        if os.path.isdir(p):
            files = []
            for root, _dirs, names in os.walk(p):
                files += [os.path.join(root, n) for n in sorted(names)
                          if n.endswith(".txt")]
        else:
            files = [p]
        for f in files:
            for name, body in extract_bodies(f):
                bodies.append((f"{os.path.basename(f)}:{name}", body))
    return bodies


CHECKER = r'''
void run() {
    object script_d = load_object("/adm/daemons/script_d");
    mapping known = script_d->known_commands();
    string manifest = read_file("/parse_bodies/manifest.txt");
    int total = 0, ok = 0;
    foreach (mixed line in explode(manifest, "\n")) {
        if (line == "") continue;
        string *parts = explode(line, "\t");
        string body = read_file("/parse_bodies/" + parts[1]);
        mapping info = mmorpg_script_parse(body);
        total++;
        if (info["ok"]) {
            ok++;
            mixed *unknown = ({});
            foreach (mixed cmd in info["commands"])
                if (!known[cmd]) unknown += ({ cmd });
            write("[parse] " + parts[0] + " ok instr=" +
                  info["instructions"] + " commands=" +
                  implode(info["commands"], ",") +
                  (sizeof(unknown)
                      ? " unsupported=" + implode(unknown, ",") : "") +
                  "\n");
        } else {
            write("[parse] " + parts[0] + " FAIL line=" + info["line"] +
                  " " + info["error"] + "\n");
        }
    }
    write("[parse] total=" + total + " ok=" + ok + "\n");
    shutdown(ok == total ? 0 : 1);
}
'''


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("paths", nargs="*", help="npc files or directories")
    ap.add_argument("--dll", default="/home/hatch/workspace/.tools/"
                                     "neolith-sharp.dll")
    ap.add_argument("--dotnet", default="/home/hatch/workspace/.dotnet/"
                                        "dotnet")
    args = ap.parse_args()
    paths = args.paths or [
        os.path.join(REPO, "mudlib/data/script_samples"),
        os.path.join(REPO, "mudlib/data/npc_sample.txt"),
    ]
    bodies = collect(paths)
    if not bodies:
        print("no script bodies found", file=sys.stderr)
        return 2
    print(f"[parse] {len(bodies)} script bodies from {paths}")

    overlay = tempfile.mkdtemp(prefix="neolith-parse-")
    try:
        mudlib = os.path.join(REPO, "mudlib")
        for entry in os.listdir(mudlib):
            os.symlink(os.path.join(mudlib, entry),
                       os.path.join(overlay, entry))
        bodies_dir = os.path.join(overlay, "parse_bodies")
        os.mkdir(bodies_dir)
        with open(os.path.join(bodies_dir, "manifest.txt"), "w") as mf:
            for idx, (name, body) in enumerate(bodies):
                fname = f"body_{idx}.txt"
                with open(os.path.join(bodies_dir, fname), "w") as bf:
                    bf.write(body)
                mf.write(f"{name}\t{fname}\n")
        with open(os.path.join(overlay, "parse_check.lpc"), "w") as f:
            f.write(CHECKER)
        with open(os.path.join(overlay, "parse_master.lpc"), "w") as f:
            f.write('inherit "/adm/obj/master_demo";\n'
                    'void epilog(int load_empty) {\n'
                    '    if (load_empty) return;\n'
                    '    load_object("/parse_check")->run();\n'
                    '}\n')
        config = os.path.join(overlay, "config.parse")
        with open(config, "w") as f:
            f.write("name : NeolithSharp-ParseCheck\n"
                    "mud ip : 0.0.0.0\n"
                    "port number : 0\n"
                    "mudlib directory : .\n"
                    "master file : /parse_master\n"
                    "simulated efun file : /adm/simul_efun\n"
                    "log directory : /log\n"
                    "include directories : /include\n"
                    "global include file : <globals.h>\n"
                    "default fail message : What?\n"
                    "maximum evaluation cost : 100000000\n"
                    "maximum call depth : 100\n"
                    "heartbeat interval : 1\n")
        proc = subprocess.run([args.dotnet, args.dll, "-f", config],
                              capture_output=True, text=True, timeout=600)
        total = ok = 0
        unsupported = set()
        import collections
        import re
        cmd_bodies = collections.Counter()
        fail_kinds = collections.Counter()
        for line in proc.stdout.splitlines():
            if line.startswith("[parse] "):
                print(line)
                if " total=" in line:
                    kv = dict(p.split("=") for p in line.split()[1:])
                    total, ok = int(kv["total"]), int(kv["ok"])
                if " unsupported=" in line:
                    unsupported.update(
                        line.split(" unsupported=")[1].split(","))
                m = re.search(r"commands=([^\s]*)", line)
                if m:
                    for c in m.group(1).split(","):
                        if c:
                            cmd_bodies[c] += 1
                m = re.search(r" FAIL line=\d+ (.*)", line)
                if m:
                    e = re.sub(r"'[^']*'", "'X'", m.group(1))
                    fail_kinds[re.sub(r"\d+", "N", e)] += 1
        if total:
            print(f"[parse] parse rate {ok}/{total} "
                  f"({100.0 * ok / total:.1f}%)")
        if fail_kinds:
            print("[parse] failure kinds:")
            for e, c in fail_kinds.most_common():
                print(f"[parse]   {c} {e}")
        if unsupported:
            print("[parse] unsupported commands: " +
                  ", ".join(sorted(unsupported)))
            print("[parse] unsupported by body frequency:")
            for c, n in cmd_bodies.most_common():
                if c in unsupported:
                    print(f"[parse]   {n} {c}")
        return 0 if proc.returncode == 0 and ok == total else 1
    finally:
        shutil.rmtree(overlay, ignore_errors=True)


if __name__ == "__main__":
    sys.exit(main())
