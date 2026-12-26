#!/usr/bin/env python3
"""Run the NeolithSharp benchmarks (mudlib/bench/bench.lpc) and print a
table. With --write, also updates tools/bench/BENCH.md.

Usage: python3 tools/bench/run_bench.py [path-to-neolith-sharp.dll] [--write]
Numbers are single-run wall times on whatever machine runs this; treat
them as order-of-magnitude, not as a comparison against any other server
(no rAthena binary was measured here). With --write, the previous
BENCH.md table's ns/op is carried into a comparison column so each
rerun shows the delta against the last recorded run (same-machine
load variance included; small deltas are noise)."""
import datetime
import os
import platform
import re
import subprocess
import sys

ROOT = os.path.join(os.path.dirname(__file__), "..", "..")
BENCH_MD = os.path.join(os.path.dirname(__file__), "BENCH.md")


def previous_ns_per_op():
    """Parse the existing BENCH.md table: name -> ns/op (float)."""
    prev = {}
    try:
        with open(BENCH_MD) as f:
            for line in f:
                m = re.match(
                    r"\| (\w+) \| [\d,]+ \| [\d.]+ \| ([\d,]+) \|", line)
                if m:
                    prev[m.group(1)] = float(m.group(2).replace(",", ""))
    except OSError:
        pass
    return prev


def main():
    args = [a for a in sys.argv[1:] if a != "--write"]
    write = "--write" in sys.argv
    dll = args[0] if args else "/home/hatch/workspace/.tools/neolith-sharp.dll"
    dotnet = os.environ.get("DOTNET", "/home/hatch/workspace/.dotnet/dotnet")
    proc = subprocess.run(
        [dotnet, dll, "--test", "bench"],
        cwd=ROOT, capture_output=True, text=True, timeout=300)
    rows = []
    for line in proc.stdout.splitlines():
        if line.startswith("BENCH|"):
            _, name, iters, ns, note = line.split("|", 4)
            rows.append((name, int(iters), int(ns), note))
    if proc.returncode != 0 or not rows:
        print(proc.stdout)
        print(proc.stderr, file=sys.stderr)
        raise SystemExit("bench run failed")
    prev = previous_ns_per_op()
    lines = [
        "| benchmark | iterations | total ms | ns/op | ops/sec |"
        " prev ns/op | delta | note |",
        "|---|---:|---:|---:|---:|---:|---:|---|",
    ]
    for name, iters, ns, note in rows:
        cur = ns / iters
        old = prev.get(name)
        if old:
            delta = f"{(cur - old) / old * 100:+.1f}%"
            old_s = f"{old:,.0f}"
        else:
            delta, old_s = "-", "-"
        lines.append(
            f"| {name} | {iters:,} | {ns/1e6:.1f} | {cur:,.0f} | "
            f"{iters/(ns/1e9):,.0f} | {old_s} | {delta} | {note} |")
    table = "\n".join(lines)
    print(table)
    if write:
        header = (
            "# NeolithSharp benchmarks\n\n"
            f"Run {datetime.date.today().isoformat()} on "
            f"{platform.machine()} / {platform.system()} "
            f"({os.cpu_count()} cpus visible), .NET managed build, "
            "single run, JIT warmed inside the bench where noted.\n"
            "Reproduce: `python3 tools/bench/run_bench.py --write` "
            "(bench source: `mudlib/bench/bench.lpc`).\n"
            "These are order-of-magnitude figures for this driver only; "
            "no rAthena binary was measured on this machine.\n"
            "`prev ns/op` / `delta` compare against the previous "
            "recorded run in this file (single-run, machine load "
            "variance included; small deltas are noise).\n\n")
        with open(BENCH_MD, "w") as f:
            f.write(header + table + "\n")
        print("\nwrote tools/bench/BENCH.md")


if __name__ == "__main__":
    main()
