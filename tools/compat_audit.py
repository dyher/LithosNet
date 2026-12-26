#!/usr/bin/env python3
"""rAthena 全對齊審計：以真樹/真表為分母量測覆蓋率（可重跑）。

分母一律來自 reference rAthena checkout（預設
~/workspace/projects/neolith-rescue/reference/rathena-official，
可用 --ref 或 $RATHENA_DIR 覆寫），分子來自本 repo mudlib 現況；
平行段補齊後重跑本工具即可更新數字，不需改工具。

量測項目：
  1. npc script 解析率與未知指令 distinct/頻率
     （script/function body 抽取同 npc_script_parse.py，解析走
     driver 的 mmorpg_script_parse；頻率 = 含該指令的 body 數，
     引擎回傳的是 body 內 distinct 指令清單）。指令解析分
     四類：known_commands（handler）、本地自訂函式（同 body
     內 function NAME 定義，引擎 parse info 回報）、全域自訂
     函式（頂層 function script NAME，整樹 compile_all 註冊
     後跨檔直接呼叫/callfunc 解析）、其餘未知。未知再分：
     樹內有定義但既非全域亦非同 body 本地者為「自訂函式
     未解析」（如呼叫其他 body 的本地 function，rAthena 亦
     不可見），對不到定義者為「系統指令嫌疑」；另出含自訂
     函式的已解析覆蓋與排除自訂函式後的系統指令覆蓋。
     定義掃描剝除 /* */ 與整行 // 註解，名稱不分大小寫。
  2. item_db bonus 名稱覆蓋：db/re/item_db_{equip,usable,etc}.yml
     的 Script/EquipScript/UnEquipScript 內 bonus..bonus5 第一參數，
     distinct 與出現次數加權各一份；「認識」= script_d
     bonus_table 有登錄（未知名稱執行期明確 error），「結算
     proxy」= 名稱出現在 item_d.lpc（聚合/結算路徑提及；
     grep proxy，不保證每個提及都真結算，見 COMPAT 文件）。
  3. SC 名稱覆蓋：npc/ 整樹 + db/re/*.{yml,txt} 出現的 SC_*，
     對 script_d sc_table；另分 flat 結算（stat 為數值池）、
     閘門結算（stat 為 GATE_STATS 行動/標記閘門池，map_d
     行動閘門消費，非 flat 加成）、真結算合計（flat+閘門）
     與只記錄（stat == "none"）。npc 掃描剝除 /* */ 與
     整行 // 註解；字串內出現仍計入。注意分母含 Shadow
     Chaser 技能名假陽性（SC_FATALMENACE 等出現在 item_db
     bSkillAtk 而非 status.yml），其只記錄為誠實上限。
  4. db yaml 欄位覆蓋：item/mob/skill Body 頂層欄位 distinct 與
     列出現次數加權，對 mudlib（tests/bench 除外）引號欄位名
     grep（不分大小寫；提及 != 真結算，同為 proxy）。
  5. known_commands 數量（靜態解析 script_d.lpc 與 driver
     實查 sizeof 交叉核對；--skip-parse 時只有靜態值）。

Usage:
    python3 tools/compat_audit.py [--ref DIR] [--skip-parse]
                                  [--top N] [--json PATH]
                                  [--dll PATH] [--dotnet PATH]

Exit code 0 = 審計跑完（覆蓋率低不是工具失敗）；2 = 分母缺失。
"""
import argparse
import collections
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(REPO, "tools"))
from npc_script_parse import extract_bodies  # noqa: E402
from npc_tree_load import (scan_function_defs,  # noqa: E402
                           scan_global_functions)

DEFAULT_REF = os.path.expanduser(
    "~/workspace/projects/neolith-rescue/reference/rathena-official")


def pct(num, den):
    return 100.0 * num / den if den else 0.0


# ---- mudlib 靜態表 -------------------------------------------------

def function_body(text, signature):
    """LPC 函數本體（signature 之後第一個 { 起算的配對大括號）。"""
    i = text.index(signature)
    j = text.index("{", i)
    depth = 0
    for k in range(j, len(text)):
        if text[k] == "{":
            depth += 1
        elif text[k] == "}":
            depth -= 1
            if depth == 0:
                return text[j:k + 1]
    raise ValueError("unbalanced braces after " + signature)


def mudlib_tables():
    script_d = open(os.path.join(
        REPO, "mudlib/adm/daemons/script_d.lpc"),
        encoding="utf-8").read()
    known = set(re.findall(r'"([A-Za-z0-9_]+)":\s*1\b',
                           function_body(script_d,
                                         "mapping known_commands()")))
    bonus = set(re.findall(r'"(b[A-Za-z0-9_]+)":',
                           function_body(script_d,
                                         "mapping bonus_table()")))
    sc = dict(re.findall(
        r'"(SC_[A-Z0-9_]+)":\s*\(\{\s*\d+,\s*"([a-z0-9_]+)"',
        function_body(script_d, "mapping sc_table()")))
    item_d = open(os.path.join(REPO, "mudlib/adm/daemons/item_d.lpc"),
                  encoding="utf-8").read()
    mudlib_text = []
    for root, dirs, names in os.walk(os.path.join(REPO, "mudlib")):
        dirs[:] = [d for d in dirs if d not in ("tests", "bench")]
        for n in names:
            if n.endswith(".lpc"):
                with open(os.path.join(root, n), encoding="utf-8",
                          errors="replace") as f:
                    mudlib_text.append(f.read())
    return known, bonus, sc, item_d, "\n".join(mudlib_text)


# ---- 真表 yaml（最小 Body 解析，不依賴 PyYAML） --------------------

def parse_body_rows(path):
    """rAthena yaml Body: 列 -> [{欄位: 值或 block scalar 文字}]。

    只認官方排版：列首 "  - Key:"、頂層欄位 "    Key:"、
    block scalar（Script: |）內容縮排 >= 6。巢狀 map/list 欄位
    只記欄位名存在（值為空字串），本審計只需要頂層欄位與
    script 文字。
    """
    rows = []
    in_body = False
    row = None
    block_key = None
    block_lines = []

    def flush_block():
        nonlocal block_key, block_lines
        if row is not None and block_key is not None:
            row[block_key] = "\n".join(block_lines)
        block_key, block_lines = None, []

    with open(path, encoding="utf-8", errors="replace") as f:
        for raw in f:
            line = raw.rstrip("\n")
            if not in_body:
                if line == "Body:":
                    in_body = True
                continue
            if line.startswith("#"):
                continue  # Body 內 col0 註解（含註解掉的整列）
            if re.match(r"[A-Za-z]+:", line):
                break  # Footer: 等下一個頂層段
            if block_key is not None:
                if not line.strip() or line.startswith("      "):
                    block_lines.append(line[6:] if line.strip() else "")
                    continue
                flush_block()
            m = re.match(r"  - ([A-Za-z0-9_]+):\s?(.*)$", line)
            if m:
                row = {m.group(1): m.group(2)}
                rows.append(row)
                continue
            m = re.match(r"    ([A-Za-z0-9_]+):\s?(.*)$", line)
            if m and row is not None:
                key, val = m.group(1), m.group(2)
                if val in ("|", ">", "|-", ">-"):
                    block_key, block_lines = key, []
                else:
                    row[key] = val
    flush_block()
    return rows


# ---- npc 解析（driver 聚合，避免 10k 行輸出） ----------------------

CHECKER = r'''
void run() {
    object script_d = load_object("/adm/daemons/script_d");
    mapping known = script_d->known_commands();
    write("[audit] known_commands=" + sizeof(known) + "\n");
    string manifest = read_file("/parse_bodies/manifest.txt");
    int total = 0, ok = 0;
    mapping cmd_freq = ([]), local_freq = ([]), fail_freq = ([]);
    foreach (mixed line in explode(manifest, "\n")) {
        if (line == "") continue;
        string *parts = explode(line, "\t");
        string body = read_file("/parse_bodies/" + parts[1]);
        mapping info = mmorpg_script_parse(body);
        total++;
        if (info["ok"]) {
            ok++;
            // 同 body 本地 function 定義的直接呼叫由引擎解析，
            // 與其他指令分開計頻（逐 body 判定：同名在別的
            // body 無定義時仍算未知，不灌水）
            mapping local = ([]);
            foreach (mixed fn in info["functions"]) local[fn] = 1;
            foreach (mixed cmd in info["commands"])
                if (local[cmd])
                    local_freq[cmd] = local_freq[cmd] + 1;
                else
                    cmd_freq[cmd] = cmd_freq[cmd] + 1;
        } else {
            string err = info["error"] ? info["error"] : "?";
            fail_freq[err] = fail_freq[err] + 1;
        }
    }
    write("[audit] parse_total=" + total + " parse_ok=" + ok + "\n");
    foreach (mixed cmd in keys(cmd_freq))
        write("[audit-cmd] " + cmd + " " + cmd_freq[cmd] + " " +
              (known[cmd] ? 1 : 0) + "\n");
    foreach (mixed cmd in keys(local_freq))
        write("[audit-local] " + cmd + " " + local_freq[cmd] + "\n");
    foreach (mixed err in keys(fail_freq))
        write("[audit-fail] " + fail_freq[err] + " " + err + "\n");
    shutdown(0);
}
'''


def measure_npc_parse(ref, dll, dotnet):
    npc_dir = os.path.join(ref, "npc")
    bodies = []
    for root, _dirs, names in os.walk(npc_dir):
        for n in sorted(names):
            if n.endswith(".txt"):
                path = os.path.join(root, n)
                for name, body in extract_bodies(path):
                    bodies.append((f"{n}:{name}", body))
    overlay = tempfile.mkdtemp(prefix="neolith-audit-")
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
        with open(os.path.join(overlay, "audit_check.lpc"), "w") as f:
            f.write(CHECKER)
        with open(os.path.join(overlay, "audit_master.lpc"), "w") as f:
            f.write('inherit "/adm/obj/master_demo";\n'
                    'void epilog(int load_empty) {\n'
                    '    if (load_empty) return;\n'
                    '    load_object("/audit_check")->run();\n'
                    '}\n')
        config = os.path.join(overlay, "config.audit")
        with open(config, "w") as f:
            f.write("name : NeolithSharp-CompatAudit\n"
                    "mud ip : 0.0.0.0\n"
                    "port number : 0\n"
                    "mudlib directory : .\n"
                    "master file : /audit_master\n"
                    "simulated efun file : /adm/simul_efun\n"
                    "log directory : /log\n"
                    "include directories : /include\n"
                    "global include file : <globals.h>\n"
                    "default fail message : What?\n"
                    "maximum evaluation cost : 100000000\n"
                    "maximum call depth : 100\n"
                    "heartbeat interval : 1\n")
        proc = subprocess.run([dotnet, dll, "-f", config],
                              capture_output=True, text=True, timeout=900)
    finally:
        shutil.rmtree(overlay, ignore_errors=True)
    result = {"bodies_extracted": len(bodies), "cmd_freq": {},
              "cmd_known": {}, "local_freq": {}, "fail_kinds": {}}
    for line in proc.stdout.splitlines():
        if line.startswith("[audit] "):
            for kv in line.split()[1:]:
                k, _, v = kv.partition("=")
                if v.isdigit():
                    result[k] = int(v)
        elif line.startswith("[audit-cmd] "):
            _tag, cmd, freq, known = line.split()
            result["cmd_freq"][cmd] = int(freq)
            result["cmd_known"][cmd] = known == "1"
        elif line.startswith("[audit-local] "):
            _tag, cmd, freq = line.split()
            result["local_freq"][cmd] = int(freq)
        elif line.startswith("[audit-fail] "):
            parts = line.split(None, 2)
            err = re.sub(r"'[^']*'", "'X'", parts[2]) if len(parts) > 2 \
                else "?"
            err = re.sub(r"\d+", "N", err)
            result["fail_kinds"][err] = \
                result["fail_kinds"].get(err, 0) + int(parts[1])
    if "parse_total" not in result:
        print("[audit] driver 無彙總輸出，末 30 行：", file=sys.stderr)
        print("\n".join(proc.stdout.splitlines()[-30:]), file=sys.stderr)
        raise SystemExit(1)
    return result


# ---- 主審計 --------------------------------------------------------

def coverage(counter, covered):
    """(distinct 分子, distinct 分母, 加權分子, 加權分母)"""
    d_num = sum(1 for k in counter if k in covered)
    w_num = sum(n for k, n in counter.items() if k in covered)
    return d_num, len(counter), w_num, sum(counter.values())


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--ref", default=os.environ.get("RATHENA_DIR",
                                                    DEFAULT_REF))
    ap.add_argument("--skip-parse", action="store_true",
                    help="只跑靜態量測（bonus/SC/欄位），不開 driver")
    ap.add_argument("--top", type=int, default=30)
    ap.add_argument("--json", help="同時寫 JSON 結果到此路徑")
    ap.add_argument("--dll", default="/home/hatch/workspace/.tools/"
                                     "neolith-sharp.dll")
    ap.add_argument("--dotnet", default="/home/hatch/workspace/.dotnet/"
                                        "dotnet")
    args = ap.parse_args()
    ref = os.path.abspath(os.path.expanduser(args.ref))
    for sub in ("npc", "db/re"):
        if not os.path.isdir(os.path.join(ref, sub)):
            print(f"分母缺失：{ref}/{sub} 不存在", file=sys.stderr)
            return 2

    known_static, bonus_table, sc_table, item_d_text, mudlib_text = \
        mudlib_tables()
    report = {"ref": ref, "known_commands_static": len(known_static),
              "bonus_table": len(bonus_table), "sc_table": len(sc_table)}
    rows_out = []  # (項目, 分子/分母, 百分比)

    def add_row(label, num, den):
        rows_out.append((label, f"{num}/{den}", pct(num, den)))

    # 1. npc 解析 + 指令
    unknown_cmds = collections.Counter()
    unknown_custom = collections.Counter()
    unknown_system = collections.Counter()
    resolved_global = collections.Counter()
    resolved_local = collections.Counter()
    if not args.skip_parse:
        npc = measure_npc_parse(ref, args.dll, args.dotnet)
        report["npc_parse"] = {k: v for k, v in npc.items()
                               if k not in ("cmd_freq", "cmd_known",
                                            "local_freq")}
        report["known_commands_driver"] = npc.get("known_commands")
        add_row("npc script 解析率（body）",
                npc["parse_ok"], npc["parse_total"])
        cmd_counter = collections.Counter(npc["cmd_freq"])
        local_counter = collections.Counter(npc["local_freq"])
        known_used = {c for c, k in npc["cmd_known"].items() if k}
        d = coverage(cmd_counter, known_used)
        add_row("npc 指令 distinct 覆蓋（known_commands）", d[0], d[1])
        add_row("npc 指令加權覆蓋（body 頻率）", d[2], d[3])
        unknown_cmds = collections.Counter(
            {c: n for c, n in cmd_counter.items() if c not in known_used})
        report["npc_unknown_commands"] = dict(unknown_cmds.most_common())
        report["npc_cmd_distinct_used"] = len(cmd_counter)
        # 自訂函式解析分類：全域 function script（compile_all
        # 註冊）與同 body 本地定義已由引擎解析；樹內有定義但
        # 兩者皆非 = 未解析自訂函式；無定義 = 系統指令嫌疑。
        func_defs = scan_function_defs(os.path.join(ref, "npc"))
        global_funcs = scan_global_functions(
            os.path.join(ref, "npc"))
        resolved_global = collections.Counter(
            {c: n for c, n in unknown_cmds.items()
             if c.lower() in global_funcs})
        resolved_local = local_counter
        unknown_custom = collections.Counter(
            {c: n for c, n in unknown_cmds.items()
             if c.lower() in func_defs
             and c.lower() not in global_funcs})
        unknown_system = collections.Counter(
            {c: n for c, n in unknown_cmds.items()
             if c.lower() not in func_defs})
        report["npc_function_defs"] = len(func_defs)
        report["npc_global_functions"] = len(global_funcs)
        report["npc_resolved_global"] = dict(
            resolved_global.most_common())
        report["npc_resolved_local"] = dict(
            resolved_local.most_common())
        report["npc_unknown_custom"] = dict(
            unknown_custom.most_common())
        report["npc_unknown_system"] = dict(
            unknown_system.most_common())
        # 已解析覆蓋：known + 全域/本地自訂函式。distinct 分母
        # 為全部用到的指令名（含只以本地解析出現者）；同名在
        # 某 body 本地解析、另一 body 未解析時，distinct 仍
        # 計入未解析側（分子不重複計），頻率則逐 body 分開。
        all_distinct = set(cmd_counter) | set(local_counter)
        resolved_distinct = known_used | set(resolved_global) | \
            {c for c in local_counter if c not in unknown_cmds}
        total_freq = sum(cmd_counter.values()) + \
            sum(local_counter.values())
        resolved_freq = d[2] + sum(resolved_global.values()) + \
            sum(local_counter.values())
        add_row("npc 指令 distinct 已解析（known+自訂函式）",
                len(resolved_distinct), len(all_distinct))
        add_row("npc 指令加權已解析（known+自訂函式）",
                resolved_freq, total_freq)
        custom_distinct = len(resolved_global) + \
            len({c for c in local_counter
                 if c not in known_used and c not in cmd_counter}) + \
            len(unknown_custom)
        custom_freq = sum(resolved_global.values()) + \
            sum(local_counter.values()) + \
            sum(unknown_custom.values())
        add_row("npc 系統指令 distinct 覆蓋（排除自訂函式）",
                d[0], len(all_distinct) - custom_distinct)
        add_row("npc 系統指令加權覆蓋（排除自訂函式）",
                d[2], total_freq - custom_freq)

    # 2. item_db bonus
    item_rows = []
    for name in ("item_db_equip.yml", "item_db_usable.yml",
                 "item_db_etc.yml"):
        item_rows += parse_body_rows(os.path.join(ref, "db/re", name))
    bonus_counter = collections.Counter()
    for row in item_rows:
        for field in ("Script", "EquipScript", "UnEquipScript"):
            for m in re.finditer(r"\bbonus[2-5]?\s+(b[A-Za-z0-9_]+)",
                                 row.get(field, "")):
                bonus_counter[m.group(1)] += 1
    d = coverage(bonus_counter, bonus_table)
    add_row("item_db bonus distinct 認識（bonus_table）", d[0], d[1])
    add_row("item_db bonus 加權認識（出現次數）", d[2], d[3])
    # 結算 proxy 必須先「認識」：bonus_table 未登錄者 handler 先
    # error，item_d 提及也到不了聚合（半接線，另列清單）。
    mentioned = {b for b in bonus_counter
                 if re.search(r'"' + re.escape(b) + r'"', item_d_text)}
    settled = mentioned & bonus_table
    report["bonus_in_item_d_not_recognized"] = sorted(
        mentioned - bonus_table)
    d = coverage(bonus_counter, settled)
    add_row("item_db bonus distinct 結算 proxy（item_d 提及）",
            d[0], d[1])
    add_row("item_db bonus 加權結算 proxy", d[2], d[3])
    report["item_rows"] = len(item_rows)
    report["bonus_missing"] = dict(collections.Counter(
        {b: n for b, n in bonus_counter.items()
         if b not in bonus_table}).most_common())
    report["bonus_recognized_not_in_item_d"] = sorted(
        b for b in bonus_counter
        if b in bonus_table and b not in settled)

    # 3. SC（npc + db/re）
    sc_counter = collections.Counter()
    for root, _dirs, names in os.walk(os.path.join(ref, "npc")):
        for n in names:
            if not n.endswith(".txt"):
                continue
            text = open(os.path.join(root, n), encoding="utf-8",
                        errors="replace").read()
            text = re.sub(r"/\*.*?\*/", "", text, flags=re.S)
            text = "\n".join(
                ln for ln in text.split("\n")
                if not ln.strip().startswith("//"))
            sc_counter.update(re.findall(r"\b(SC_[A-Z0-9_]+)\b", text))
    db_re = os.path.join(ref, "db/re")
    for n in sorted(os.listdir(db_re)):
        if n.endswith((".yml", ".txt")):
            text = open(os.path.join(db_re, n), encoding="utf-8",
                        errors="replace").read()
            sc_counter.update(re.findall(r"\b(SC_[A-Z0-9_]+)\b", text))
    d = coverage(sc_counter, set(sc_table))
    add_row("SC distinct 認識（sc_table）", d[0], d[1])
    add_row("SC 加權認識（npc+db 出現次數）", d[2], d[3])
    # 閘門池（段B）：行動/標記閘門 stat，非 flat 數值加成，
    # 分開量測避免灌 flat%；真結算 = flat + 閘門。
    gate_stats = {"action_lock", "cast_lock", "move_lock",
                  "attack_lock", "hide", "detect_hide",
                  "transform", "no_death_penalty",
                  "debuff_resist", "equip_protect",
                  "ignore_size", "atk_element_code",
                  "def_element_code", "element_resist",
                  "race2_damage", "race2_sub",
                  "spread_debuff", "autocast_endure"}
    flat = {s for s, stat in sc_table.items()
            if stat != "none" and stat not in gate_stats}
    gate = {s for s, stat in sc_table.items()
            if stat in gate_stats}
    d = coverage(sc_counter, flat)
    add_row("SC distinct flat 結算（數值池）", d[0], d[1])
    add_row("SC 加權 flat 結算", d[2], d[3])
    d = coverage(sc_counter, gate)
    add_row("SC distinct 閘門結算（行動/標記池）", d[0], d[1])
    add_row("SC 加權閘門結算", d[2], d[3])
    d = coverage(sc_counter, flat | gate)
    add_row("SC distinct 真結算（flat+閘門）", d[0], d[1])
    add_row("SC 加權真結算（flat+閘門）", d[2], d[3])
    report["sc_gate"] = sorted(gate)
    report["sc_missing"] = dict(collections.Counter(
        {s: n for s, n in sc_counter.items()
         if s not in sc_table}).most_common())
    report["sc_recorded_only_used"] = sorted(
        s for s in sc_counter
        if s in sc_table and sc_table[s] == "none")

    # 4. db 欄位
    mudlib_lower = mudlib_text.lower()
    report["db_fields"] = {}
    for label, rows in (
            ("item", item_rows),
            ("mob", parse_body_rows(os.path.join(db_re, "mob_db.yml"))),
            ("skill", parse_body_rows(
                os.path.join(db_re, "skill_db.yml")))):
        field_counter = collections.Counter()
        for row in rows:
            field_counter.update(row.keys())
        mentioned = {f for f in field_counter
                     if '"' + f.lower() + '"' in mudlib_lower}
        d = coverage(field_counter, mentioned)
        add_row(f"{label}_db 欄位 distinct 對映 grep", d[0], d[1])
        add_row(f"{label}_db 欄位加權對映 grep（列出現）", d[2], d[3])
        report["db_fields"][label] = {
            "rows": len(rows),
            "missing": dict(collections.Counter(
                {f: n for f, n in field_counter.items()
                 if f not in mentioned}).most_common()),
        }

    # 輸出
    print(f"審計分母：{ref}")
    print(f"known_commands={len(known_static)}（靜態）"
          + (f" / {report.get('known_commands_driver')}（driver 實查）"
             if report.get("known_commands_driver") else "")
          + f"  bonus_table={len(bonus_table)}  sc_table={len(sc_table)}"
          f"（flat {len(flat)} / 閘門 {len(gate)} / "
          f"只記錄 {len(sc_table) - len(flat) - len(gate)}）")
    print(f"item_db 列數={len(item_rows)}")
    print()
    print("| 項目 | 分子/分母 | 覆蓋率 |")
    print("|---|---:|---:|")
    for label, frac, p in rows_out:
        print(f"| {label} | {frac} | {p:.1f}% |")
    report["table"] = [{"label": l, "frac": f, "pct": round(p, 2)}
                       for l, f, p in rows_out]

    def show_top(title, counter):
        if not counter:
            print(f"\n{title}：無")
            return
        print(f"\n{title}（distinct {len(counter)}，"
              f"總頻率 {sum(counter.values())}，前 {args.top}）：")
        for name, n in counter.most_common(args.top):
            print(f"  {n:6d}  {name}")

    if not args.skip_parse:
        print(f"\n自訂函式解析分類：全域已解析 "
              f"{len(resolved_global)} distinct / "
              f"{sum(resolved_global.values())} body 頻率；"
              f"本地已解析 {len(resolved_local)} distinct / "
              f"{sum(resolved_local.values())} body 頻率；"
              f"自訂函式未解析 {len(unknown_custom)} distinct / "
              f"{sum(unknown_custom.values())} body 頻率；"
              f"系統指令嫌疑 {len(unknown_system)} distinct / "
              f"{sum(unknown_system.values())} body 頻率"
              f"（npc 樹 function 定義 "
              f"{report.get('npc_function_defs', 0)} 個、全域 "
              f"function script "
              f"{report.get('npc_global_functions', 0)} 個）")
        show_top("自訂函式・全域已解析（body 頻率）",
                 resolved_global)
        show_top("自訂函式・本地已解析（body 頻率）",
                 resolved_local)
        show_top("未知 npc 指令・自訂函式未解析（body 頻率）",
                 unknown_custom)
        show_top("未知 npc 指令・系統指令嫌疑（body 頻率）",
                 unknown_system)
        fails = collections.Counter(report["npc_parse"]["fail_kinds"])
        show_top("npc 解析失敗種類", fails)
    show_top("item_db 未認識 bonus（出現次數）",
             collections.Counter(report["bonus_missing"]))
    if report["bonus_in_item_d_not_recognized"]:
        print("\nitem_d 已提及但 bonus_table 未登錄（半接線，"
              "handler 先 error）："
              + ", ".join(report["bonus_in_item_d_not_recognized"]))
    if report["bonus_recognized_not_in_item_d"]:
        print("\n認識但 item_d 未提及（只收集未結算嫌疑）："
              + ", ".join(report["bonus_recognized_not_in_item_d"]))
    show_top("未認識 SC（npc+db 出現次數）",
             collections.Counter(report["sc_missing"]))
    for label in ("item", "mob", "skill"):
        show_top(f"{label}_db 未對映欄位（列出現次數）",
                 collections.Counter(
                     report["db_fields"][label]["missing"]))

    if args.json:
        with open(args.json, "w", encoding="utf-8") as f:
            json.dump(report, f, ensure_ascii=False, indent=1)
        print(f"\nJSON 已寫 {args.json}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
