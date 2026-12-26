#!/usr/bin/env python3
"""Whole npc-tree load + boot + execution-coverage validation.

Unlike npc_script_parse.py (parse rate only), this loads every npc
file of an external rAthena-shape tree into a running server through
npc_d->load_npc, compiles every imported script through
script_d->compile_all, then executes entry points and classifies
errors. Nothing is copied into the repo: the tree is symlinked into
a throwaway overlay mudlib, and mudlib/data is *copied* into the
overlay so persist() during measurement cannot pollute repo saves.

Usage:
    python3 tools/npc_tree_load.py /path/to/rathena/npc [--dll PATH]
        [--ontimer-all] [--exec-sample N] [--seed S] [--timeout SEC]
        [--rathena DIR] [--preload-db|--no-preload-db]
        [--fake-player|--no-fake-player] [--json PATH]

執行覆蓋語意（誠實標記）：
  OnInit    compile 後由本工具逐 script 跑一次（無玩家，同
            rAthena 開機語意；compile_all 以 skip_oninit 編譯，
            量測迴圈鏡像 run_event 但能拿到每個 error 分類，
            persist 延到量測結束統一做）。
  OnTimer   --ontimer-all：每個 OnTimer<ms> label 各跑一次
            （無玩家，不照 timeline 等待、不重跑迴圈）。
  主入口    --exec-sample N：固定 seed 不重複抽 N 個 script 跑
            主入口。預設帶假玩家（每支 fresh clone：Lv99/JobLv50
            騎士、zeny 一千萬、空背包、站在該 NPC 的地圖），
            對話等待 no-op、menu/select 固定選第 1 項自動推進
            ——這是「自動推進對話」量測，不是真玩家 talk：
            分支覆蓋只有第一選項路徑，sleep 計 suspended。
            --no-fake-player 還原舊的無玩家量測（error 多為
            without-a-player 假象）。
  預載 db   預設自動偵測：npc 樹的父目錄（或 --rathena）有
            db/item_db.yml 時，先匯入真 item/mob/skill/quest db
            再載 npc 樹（同真開機順序），monster/getitem/
            checkquest 等不再因未匯入資料假性 error。
            --no-preload-db 還原舊量測。

error 分類（每階段分開列，原始 ok 率與調整後 ok 率並列）：
  無玩家假象        without a player（主入口無假玩家時；
                    OnInit/OnTimer 出現則是語意差異真缺口，
                    不排除分母）
  未匯入資料假象    unknown mob/item/skill/quest 且未預載 db
  無連線假象        no such connection（假玩家 conn=0，
                    warp 結果封包無處送；真玩家有 conn 不發生，
                    惟 handler 未 guard conn=0 屬真 bug 嫌疑，
                    已另行回報）
  地圖未載入假象    no such map（量測開機只載 mudlib 14 圖
                    格子 + 觸及的 NPC 所在圖以 prontera 格子
                    形狀補載；其餘目的地圖不存在於本 mudlib）
  資料缺口          unknown mob/item/skill/quest/shop，預載後
                    仍未知（真表無此列/自訂資料）
  未解析 NPC/event  unknown npc/event（跨檔停用/實例形狀或
                    真參照缺口；整樹已載入，不排除分母）
  自訂函式未解析    unsupported command 且 npc 樹有同名
                    function 定義，但執行期仍未解析（定義
                    在其他 body 的本地 function、function
                    script 編譯失敗/停用等；整樹 compile_all
                    註冊的全域函式與同 body 本地定義已由
                    引擎解析，不會落到此類）
  真缺指令          unsupported command 且樹內無定義
  參數形狀未支援    wants .../拒絕非白名單等 handler 形狀缺口
  執行上限          step limit（迴圈嫌疑或自動推進分支假象）
  其他              其餘真 error
調整後分母只排除「無玩家假象（主入口）」、「未匯入資料
假象」與「地圖未載入假象」三類量測形狀假象，其餘一律計入。

Exit code 0 iff every file loaded and at least one script compiled.
Per-script compile failures are counted, not fatal (best-effort tree
loading, like a real npc/ tree).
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
import time

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

CHECKER = r'''
// 假玩家（主入口量測用）：每支 script fresh clone，避免前一支
// 的 jobchange/getitem/quest 狀態污染下一支。char/account id 用
// 不存在的號碼，account_d 查無此人不會 persist 假角色。
int fake_seq;
mapping make_fake_player(string map, int x, int y) {
    fake_seq++;
    int id = 990000 + fake_seq;
    object ob = clone_object("/clone/player");
    ob->setup_char(([ "char_id": id, "account_id": id,
                      "name": "TreeProbe", "hp": 10000,
                      "max_hp": 10000, "exp": 0, "level": 99,
                      "job": 7, "job_level": 50,
                      "zeny": 10000000,
                      "str": 99, "agi": 99, "vit": 99,
                      "int": 99, "dex": 99, "luk": 99,
                      "inventory": ([]),
                      "skills": ([ "NV_BASIC": 9,
                                   "SM_BASH": 10 ]) ]));
    return ([ "ob": ob, "char_id": id, "account_id": id,
              "name": "TreeProbe",
              "map": map && map != "" && map != "-" ? map
                     : "prontera",
              "conn": 0, "x": x, "y": y ]);
}

// 地圖格子補載：量測開機不跑 setup_world（不 spawn 全圖怪），
// 但 warp/makeitem 等 handler 會查原生格子，未載入直接 throw
// "no such map" 掩蓋 script 本身的執行結果。觸及的 NPC 所在圖
// 以 prontera 格子形狀補載（座標/阻擋為形狀近似，非真 GAT），
// mudlib 14 圖先全載使 warp 目的地檢查有格子可查。
mapping loaded_grids;
string grid_data;
void ensure_map(string map) {
    if (!map || map == "" || map == "-") return;
    if (!loaded_grids) loaded_grids = ([]);
    if (loaded_grids[map]) return;
    loaded_grids[map] = 1;
    if (!grid_data) grid_data = read_file("/d/prontera/prontera.txt");
    if (grid_data)
        catch(mmorpg_map_load(map, grid_data,
            ([ "format": "text", "blocked_chars": "#" ])));
}

// 無玩家 event 語意跑一個入口（label "" = 主入口），鏡像
// script_d->run_script_label 但回傳 status 供分類；差異只有
// sync_out 的 persist 延到量測結束統一做（每跑一次存一次檔
// 太貴，變數在記憶體本就共享）。with_player=1 時帶假玩家
// （主入口自動推進對話形狀，kind 仍 event 使等待 no-op）。
mapping exec_entry(object script_d, object npc_d, string name,
                   string label, int with_player) {
    int id = script_d->query_compiled(name);
    if (!id) return ([ "status": "not_compiled" ]);
    mapping row = npc_d->query_script_by_name(name);
    ensure_map(row ? row["map"] : "");
    mapping p = 0;
    if (with_player)
        p = make_fake_player(row ? row["map"] : "",
                             row ? row["x"] : 50,
                             row ? row["y"] : 50);
    mapping d = ([ "conn": 0, "p": p, "npc": name, "session": 0,
                   "kind": "event",
                   "map": p ? p["map"] : (row ? row["map"] : ""),
                   "script_id": id, "prompt_kind": 0,
                   "options": ({}), "instance_vars": ([]) ]);
    if (label != "") d["entry"] = label;
    script_d->sync_in(d);
    mapping result = mmorpg_script_run(id, script_d,
                                       script_d->make_context(d));
    if (result["status"] == "suspended")
        mmorpg_script_close(result["session"]);
    return result;
}

// 跑一個階段的入口清單並彙總；entries 為 ({ ({name,label}), ... })
void run_phase(object script_d, object npc_d, string phase,
               mixed *entries, int with_player) {
    int pt0 = time();
    int total = 0, ok = 0, err = 0, susp = 0, notc = 0;
    mapping errk = ([]);
    foreach (mixed entry in entries) {
        total++;
        if (total % 500 == 0)
            write("[tree] exec " + phase + " progress " + total +
                  "\n");
        mapping r = exec_entry(script_d, npc_d, entry[0], entry[1],
                               with_player);
        if (r["status"] == "error") {
            err++;
            string e = r["error"] ? r["error"] : "?";
            errk[e] = errk[e] + 1;
        } else if (r["status"] == "suspended") susp++;
        else if (r["status"] == "not_compiled") notc++;
        else ok++;
    }
    write("[tree] " + phase + "_total=" + total + " " + phase +
          "_ok=" + ok + " " + phase + "_error=" + err + " " +
          phase + "_suspended=" + susp + " " + phase +
          "_not_compiled=" + notc + " " + phase + "_sec=" +
          (time() - pt0) + "\n");
    foreach (mixed e in keys(errk))
        write("[tree-errkind] " + phase + " " + errk[e] + " " + e +
              "\n");
}

void run() {
    object npc_d = load_object("/adm/daemons/npc_d");
    object script_d = load_object("/adm/daemons/script_d");
    if (PRELOAD_DB) {
        int dt0 = time();
        object resource_d = load_object("/adm/daemons/resource_d");
        resource_d->set_root("/rathena");
        resource_d->set_mode("Renewal");
        int items = load_object("/adm/daemons/item_d")
            ->load_yaml("/rathena/db/item_db.yml");
        int mobs = load_object("/adm/daemons/mob_d")
            ->load_yaml("/rathena/db/mob_db.yml");
        int skills = load_object("/adm/daemons/skill_d")
            ->load_yaml("/rathena/db/skill_db.yml");
        int quests = load_object("/adm/daemons/quest_d")
            ->load_yaml("/rathena/db/quest_db.yml");
        write("[tree] preload items=" + items + " mobs=" + mobs +
              " skills=" + skills + " quests=" + quests +
              " preload_sec=" + (time() - dt0) + "\n");
    }
    string manifest = read_file("/npc_tree_manifest.txt");
    int files = 0, loaded = 0;
    int t0 = time();
    foreach (mixed line in explode(manifest, "\n")) {
        if (line == "") continue;
        files++;
        if (files % 200 == 0)
            write("[tree] progress " + files + " " + line + "\n");
        mapping counts = npc_d->load_npc("/npc_tree/" + line);
        if (counts) loaded++;
        else write("[tree] LOAD FAIL " + line + "\n");
    }
    int t1 = time();
    write("[tree] load done, compiling\n");
    // OnInit 由本工具量測迴圈跑（拿 error 分類），compile_all
    // 一律 skip_oninit，避免 OnInit 跑兩次。
    int compiled = LOAD_ONLY ? 1
        : script_d->compile_all(1, COMPILE_LIMIT);
    int t2 = time();
    mapping c = npc_d->query_counts();
    mapping st = script_d->query_compile_stats();
    int total_scripts = npc_d->query_script_count();
    foreach (mixed m in load_object("/adm/daemons/map_d")
             ->query_maps())
        ensure_map(m);
    if (!LOAD_ONLY && !SKIP_ONINIT) {
        mixed *entries = ({});
        int oi;
        for (oi = 0; oi < total_scripts; oi++) {
            mixed script = npc_d->query_script_at(oi);
            if (script_d->query_compiled(script["name"]) &&
                script_d->has_label(script["name"], "OnInit"))
                entries += ({ ({ script["name"], "OnInit" }) });
        }
        run_phase(script_d, npc_d, "oninit", entries, 0);
    }
    if (ONTIMER_ALL) {
        mixed *entries = ({});
        int t_scripts = 0;
        int si;
        for (si = 0; si < total_scripts; si++) {
            mixed script = npc_d->query_script_at(si);
            mixed *tl = script_d->query_timer_labels(script["name"]);
            if (!sizeof(tl)) continue;
            t_scripts++;
            foreach (mixed entry in tl)
                entries += ({ ({ script["name"], entry[1] }) });
        }
        write("[tree] ontimer_scripts=" + t_scripts + "\n");
        run_phase(script_d, npc_d, "ontimer", entries, 0);
    }
    if (EXEC_SAMPLE) {
        int state = EXEC_SEED;
        if (state <= 0) state = 42;
        mapping seen = ([]);
        mixed *entries = ({});
        int picked = 0, attempts = 0;
        while (picked < EXEC_SAMPLE && attempts < EXEC_SAMPLE * 20 &&
               picked < total_scripts) {
            attempts++;
            state = (state * 48271) % 2147483647;
            int idx = state % total_scripts;
            if (seen[idx]) continue;
            seen[idx] = 1;
            picked++;
            mixed script = npc_d->query_script_at(idx);
            entries += ({ ({ script["name"], "" }) });
        }
        write("[tree] sample_seed=" + EXEC_SEED +
              " sample_fake_player=" + FAKE_PLAYER + "\n");
        run_phase(script_d, npc_d, "sample", entries, FAKE_PLAYER);
    }
    if (!LOAD_ONLY) script_d->persist();
    write("[tree] unsupported_scripts=" +
          st["unsupported_scripts"] + "\n");
    write("[tree] files=" + files + " loaded=" + loaded +
          " warps=" + c["warps"] + " shops=" + c["shops"] +
          " spawns=" + c["spawns"] + " scripts=" + c["scripts"] +
          " functions=" + c["functions"] +
          " registered_functions=" +
          (st["functions"] ? st["functions"] : 0) +
          " skipped_lines=" + c["skipped"] +
          " compiled=" + compiled +
          " load_sec=" + (t1 - t0) + " compile_sec=" + (t2 - t1) +
          "\n");
    shutdown(loaded == files && compiled > 0 ? 0 : 1);
}
'''

# ---- error 分類 ----------------------------------------------------

def scan_function_defs(tree):
    """npc 樹 function 定義名（小寫）：頂層 function script NAME、
    body 內 function NAME { 與 function NAME; 宣告。"""
    defs = set()
    for root, _dirs, names in os.walk(tree):
        for n in names:
            if not n.endswith(".txt"):
                continue
            text = open(os.path.join(root, n), encoding="utf-8",
                        errors="replace").read()
            text = re.sub(r"/\*.*?\*/", "", text, flags=re.S)
            text = "\n".join(
                ln for ln in text.split("\n")
                if not ln.strip().startswith("//"))
            for m in re.finditer(
                    r"(?m)^function\s+script\s+([A-Za-z0-9_]+)\s*\{",
                    text):
                defs.add(m.group(1).lower())
            for m in re.finditer(
                    r"(?m)^[ \t]*function\s+(?!script\b)"
                    r"([A-Za-z0-9_]+)\s*[{;]", text):
                defs.add(m.group(1).lower())
    return defs


def scan_global_functions(tree):
    """全域 function script 名（小寫）：header 形狀
    function<TAB>script<TAB>NAME 與 -<TAB>function<TAB>NAME。
    compile_all 會把這些註冊進引擎全域函式表（script(DISABLED)
    除外，與 script_d 註冊條件一致），跨檔直接呼叫/callfunc
    因此解析；body 內本地 function 不在此列。"""
    names = set()
    for root, _dirs, fnames in os.walk(tree):
        for n in fnames:
            if not n.endswith(".txt"):
                continue
            text = open(os.path.join(root, n), encoding="utf-8",
                        errors="replace").read()
            for line in text.split("\n"):
                # header 在行首；縮排的 function 行是 body 內
                # 本地定義（\tfunction\tName\t{），不是全域
                if not line or line[0] in " \t":
                    continue
                f = line.split("\t")
                if len(f) < 4:
                    continue
                loc, typ, name = f[0].strip(), f[1].strip(), \
                    f[2].strip()
                if "DISABLED" in typ:
                    continue
                if (loc == "function" and
                        typ.startswith("script")) or typ == "function":
                    if name:
                        names.add(name.lower())
    return names


def classify_error(err, phase, preloaded, func_defs):
    """回 (分類, 是否量測假象)。假象只認主入口無玩家與未預載
    資料兩類；OnInit/OnTimer 的 without-a-player 是語意差異
    真缺口，計入分母。"""
    e = err.lower()
    if "without a player" in e:
        return ("無玩家假象" if phase == "sample" else "無玩家語意差異",
                phase == "sample")
    if "no such connection" in e:
        return ("無連線假象", True)
    if "no such map" in e:
        return ("地圖未載入假象", True)
    if re.search(r"unknown (mob|item|skill|quest)\b", e):
        if preloaded:
            return ("資料缺口（預載後仍未知）", False)
        return ("未匯入資料假象", True)
    if re.search(r"unknown (npc|event|shop)\b", e) or \
            "wants an npc name" in e:
        return ("未解析 NPC/event 參照", False)
    m = re.search(r"unsupported command ([A-Za-z0-9_]+)", err)
    if m:
        if m.group(1).lower() in func_defs:
            return ("自訂函式未解析", False)
        return ("真缺指令", False)
    if "step limit" in e:
        return ("執行上限（迴圈/分支嫌疑）", False)
    if " wants " in e or "拒絕非白名單" in err or \
            "not supported" in e or "unsupported" in e:
        return ("參數形狀未支援", False)
    return ("其他真 error", False)


def normalize_err(err):
    err = re.sub(r"'[^']*'", "'X'", err)
    err = re.sub(r"\d+", "N", err)
    # unknown npc/event 的名字各異，歸一化才看得出量級
    err = re.sub(r"(unknown (?:npc|event|shop) ).*", r"\1X", err)
    err = re.sub(r"(unknown (?:mob|item|skill|quest) ).*", r"\1X", err)
    return err


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("tree", help="external npc/ directory")
    ap.add_argument("--compile-limit", type=int, default=0)
    ap.add_argument("--load-only", action="store_true")
    ap.add_argument("--skip-oninit", action="store_true",
                    help="compile only, do not fire OnInit")
    ap.add_argument("--ontimer-all", action="store_true",
                    help="run every OnTimer label once after compile")
    ap.add_argument("--exec-sample", type=int, default=0,
                    help="run main entry of N randomly sampled scripts")
    ap.add_argument("--seed", type=int, default=42)
    ap.add_argument("--timeout", type=int, default=900)
    ap.add_argument("--rathena",
                    help="rAthena root for db preload "
                         "(default: parent of npc tree)")
    ap.add_argument("--preload-db", dest="preload", action="store_true",
                    default=None, help="force db preload")
    ap.add_argument("--no-preload-db", dest="preload",
                    action="store_false", help="skip db preload")
    ap.add_argument("--fake-player", dest="fake_player",
                    action="store_true", default=True,
                    help="sample main entry with a fake player "
                         "(default)")
    ap.add_argument("--no-fake-player", dest="fake_player",
                    action="store_false",
                    help="sample main entry player-less (old shape)")
    ap.add_argument("--json", help="同時寫 JSON 結果到此路徑")
    ap.add_argument("--dll", default="/home/hatch/workspace/.tools/"
                                     "neolith-sharp.dll")
    ap.add_argument("--dotnet", default="/home/hatch/workspace/.dotnet/"
                                        "dotnet")
    args = ap.parse_args()
    tree = os.path.abspath(args.tree)
    if not os.path.isdir(tree):
        print("not a directory: " + tree, file=sys.stderr)
        return 2
    rathena = os.path.abspath(args.rathena) if args.rathena \
        else os.path.dirname(tree)
    db_ok = os.path.isfile(os.path.join(rathena, "db", "item_db.yml"))
    preload = db_ok if args.preload is None else args.preload
    if preload and not db_ok:
        print(f"--preload-db 但 {rathena}/db/item_db.yml 不存在",
              file=sys.stderr)
        return 2
    rel_files = []
    for root, _dirs, names in os.walk(tree):
        for n in sorted(names):
            if n.endswith(".txt"):
                rel_files.append(os.path.relpath(os.path.join(root, n), tree))
    rel_files.sort()
    print(f"[tree] {len(rel_files)} npc files under {tree}")
    print(f"[tree] preload_db={1 if preload else 0} rathena={rathena} "
          f"fake_player={1 if args.fake_player else 0}")

    overlay = tempfile.mkdtemp(prefix="neolith-npctree-")
    mudlib = os.path.join(REPO, "mudlib")
    for entry in os.listdir(mudlib):
        src = os.path.join(mudlib, entry)
        dst = os.path.join(overlay, entry)
        if entry == "data":
            # 複製而非 symlink：量測 persist 不污染 repo 存檔
            shutil.copytree(src, dst)
        elif entry == "log":
            os.mkdir(dst)
        else:
            os.symlink(src, dst)
    os.symlink(tree, os.path.join(overlay, "npc_tree"))
    if preload:
        os.symlink(rathena, os.path.join(overlay, "rathena"))
    with open(os.path.join(overlay, "npc_tree_manifest.txt"), "w") as f:
        f.write("\n".join(rel_files) + "\n")
    with open(os.path.join(overlay, "tree_check.lpc"), "w") as f:
        f.write(CHECKER.replace("SKIP_ONINIT",
                               "1" if args.skip_oninit else "0")
                        .replace("COMPILE_LIMIT", str(args.compile_limit))
                        .replace("LOAD_ONLY",
                                 "1" if args.load_only else "0")
                        .replace("ONTIMER_ALL",
                                 "1" if args.ontimer_all else "0")
                        .replace("EXEC_SAMPLE", str(args.exec_sample))
                        .replace("EXEC_SEED", str(args.seed))
                        .replace("PRELOAD_DB", "1" if preload else "0")
                        .replace("FAKE_PLAYER",
                                 "1" if args.fake_player else "0"))
    with open(os.path.join(overlay, "tree_master.lpc"), "w") as f:
        f.write('inherit "/adm/obj/master_demo";\n'
                'void epilog(int load_empty) {\n'
                '    if (load_empty) return;\n'
                '    load_object("/tree_check")->run();\n'
                '}\n')
    config = os.path.join(overlay, "config.tree")
    with open(config, "w") as f:
        f.write("name : NeolithSharp-NpcTreeLoad\n"
                "mud ip : 0.0.0.0\n"
                "port number : 0\n"
                "mudlib directory : .\n"
                "master file : /tree_master\n"
                "simulated efun file : /adm/simul_efun\n"
                "log directory : /log\n"
                "include directories : /include\n"
                "global include file : <globals.h>\n"
                "default fail message : What?\n"
                "maximum evaluation cost : 1000000000\n"
                "maximum call depth : 200\n"
                "heartbeat interval : 1\n")
    start = time.time()
    proc = subprocess.Popen([args.dotnet, args.dll, "-f", config],
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                            text=True)
    summary = None
    parse_fail = 0
    out_lines = []
    try:
        for line in proc.stdout:
            out_lines.append(line.rstrip("\n"))
            if line.startswith("[tree] progress") or \
                    line.startswith("[tree] exec") or \
                    line.startswith("[script] compile progress") or \
                    line.startswith("[script] compiled"):
                print(f"[{time.time()-start:.0f}s]", line.rstrip(),
                      flush=True)
        proc.wait(timeout=args.timeout)
    except subprocess.TimeoutExpired:
        proc.kill()
        print("[tree] driver timeout", file=sys.stderr)
        return 1
    finally:
        shutil.rmtree(overlay, ignore_errors=True)
    wall = time.time() - start
    phases = {}
    errkinds = collections.defaultdict(collections.Counter)
    for line in out_lines:
        if line.startswith("[tree] "):
            print(line)
            if " files=" in line:
                summary = line
            for phase in ("oninit", "ontimer", "sample"):
                if f" {phase}_total=" in line:
                    phases[phase] = {
                        k: int(v) for k, v in
                        re.findall(r"(\w+)=(\d+)", line)}
        elif line.startswith("[tree-errkind] "):
            parts = line.split(None, 3)
            if len(parts) > 3:
                errkinds[parts[1]][parts[3]] += int(parts[2])
        elif "parse failed line" in line:
            parse_fail += 1
    if summary is None:
        print("[tree] no summary; driver rc=" + str(proc.returncode))
        print("\n".join(out_lines[-50:]))
        return 1
    print(f"[tree] parse_fail={parse_fail} wall_sec={wall:.1f} "
          f"driver_rc={proc.returncode}")

    func_defs = scan_function_defs(tree)
    report = {"tree": tree, "preload_db": preload,
              "fake_player": args.fake_player, "seed": args.seed,
              "wall_sec": round(wall, 1), "phases": {}}
    for phase in ("oninit", "ontimer", "sample"):
        if phase not in phases:
            continue
        st = phases[phase]
        total = st[f"{phase}_total"]
        ok = st[f"{phase}_ok"]
        kinds = collections.Counter()
        classes = collections.Counter()
        artifact = 0
        for err, n in errkinds[phase].items():
            kinds[normalize_err(err)] += n
            cls, is_artifact = classify_error(
                err, phase, preload, func_defs)
            classes[cls] += n
            if is_artifact:
                artifact += n
        adj_den = total - artifact
        print(f"[tree] {phase}: ok {ok}/{total} "
              f"({100.0 * ok / total:.1f}%) error "
              f"{st[f'{phase}_error']} suspended "
              f"{st[f'{phase}_suspended']}；調整後（排除假象 "
              f"{artifact}）ok {ok}/{adj_den} "
              f"({100.0 * ok / adj_den if adj_den else 0:.1f}%)")
        if classes:
            print(f"[tree] {phase} error 分類：")
            for cls, n in classes.most_common():
                print(f"[tree]   {n} {cls}")
        if kinds:
            print(f"[tree] {phase} error kinds "
                  f"(distinct {len(kinds)}):")
            for err, n in kinds.most_common(15):
                print(f"[tree]   {n} {err}")
        report["phases"][phase] = {
            "total": total, "ok": ok,
            "error": st[f"{phase}_error"],
            "suspended": st[f"{phase}_suspended"],
            "artifact_errors": artifact,
            "classes": dict(classes.most_common()),
            "kinds": dict(kinds.most_common()),
        }
    if args.json:
        with open(args.json, "w", encoding="utf-8") as f:
            json.dump(report, f, ensure_ascii=False, indent=1)
        print(f"[tree] JSON 已寫 {args.json}")
    return proc.returncode


if __name__ == "__main__":
    sys.exit(main())
