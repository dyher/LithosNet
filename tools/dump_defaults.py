#!/usr/bin/env python3
# 全部預設值 dump（Fusion/Weiss「預設值寫回 INI」形狀的等價物）：
# 把散在 battle_config / boot / config.mmorpg / resource_d 的
# 開服旋鈕與現行預設值，彙整成一份繁中 markdown 清單。
# 唯讀：只解析原始碼文字，不改任何檔案、不啟動 server。
#
# 用法：
#   python3 tools/dump_defaults.py            # 印到 stdout
#   python3 tools/dump_defaults.py -o 旋鈕.md  # 寫到檔案
import argparse
import pathlib
import re
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent


def read(rel):
    return (ROOT / rel).read_text(encoding="utf-8")


def battle_knobs():
    """adm/battle_config.lpc config() 內的 key -> (值, 行尾註解)。"""
    src = read("mudlib/adm/battle_config.lpc")
    start = src.index("mapping config()")
    end = src.index("\n}", start)
    rows = []
    for line in src[start:end].splitlines():
        m = re.search(r'"(\w+)":\s*(-?\d+)\s*,?\s*(?://\s*(.*))?$', line)
        if m:
            rows.append((m.group(1), m.group(2), (m.group(3) or "").strip()))
    return rows


def atcommand_levels():
    src = read("mudlib/adm/battle_config.lpc")
    start = src.index("mapping atcommand_levels()")
    end = src.index("\n}", start)
    return re.findall(r'"(\w+)":\s*(\d+)', src[start:end])


def ports():
    """adm/boot.lpc 的 env_port 預設（環境變數可覆寫）。"""
    src = read("mudlib/adm/boot.lpc")
    rows = re.findall(r'env_port\("(\w+)",\s*(\d+)\)', src)
    peer = re.search(r'mmorpg_env\("NEOLITH_NODE_PEER",\s*"([^"]+)"\)', src)
    return rows, (peer.group(1) if peer else "")


def driver_config():
    rows = []
    for line in read("mudlib/config.mmorpg").splitlines():
        line = line.strip()
        if not line or line.startswith("#") or ":" not in line:
            continue
        key, _, value = line.partition(":")
        rows.append((key.strip(), value.strip()))
    return rows


def resource_paths():
    src = read("mudlib/adm/daemons/resource_d.lpc")
    start = src.index("paths = ([")
    end = src.index("]);", start)
    return re.findall(r'"(\w+)":\s*"([^"]*)"', src[start:end])


def main():
    ap = argparse.ArgumentParser(description="NeolithSharp 全部預設值一覽")
    ap.add_argument("-o", "--out", help="輸出檔案（預設 stdout）")
    args = ap.parse_args()

    out = []
    out.append("# NeolithSharp 全部預設值一覽\n")
    out.append("由 `tools/dump_defaults.py` 從原始碼產生（唯讀清單，"
               "改值請改對應檔案或 conf/import 差分，見 "
               "`mudlib/conf/README.md`）。\n")

    out.append("## 戰鬥/經濟旋鈕（adm/battle_config.lpc，"
               "可用 conf/import/battle_conf.txt 差分覆寫）\n")
    out.append("| 旋鈕 | 預設值 | 說明 |")
    out.append("|---|---|---|")
    for key, value, note in battle_knobs():
        out.append(f"| `{key}` | {value} | {note} |")
    out.append("\n倍率 100 = 1 倍；稅率/精煉加成為萬分比"
               "（10000 = 100%）。\n")

    out.append("## 監聽 port（adm/boot.lpc，環境變數可覆寫）\n")
    out.append("| 環境變數 | 預設 port |")
    out.append("|---|---|")
    port_rows, peer = ports()
    for env, port in port_rows:
        out.append(f"| `{env}` | {port} |")
    if peer:
        out.append(f"\n多 process 分圖的 coordinator 位址預設："
                   f"`NEOLITH_NODE_PEER={peer}`。\n")

    out.append("## Driver 設定（mudlib/config.mmorpg）\n")
    out.append("| 設定 | 值 |")
    out.append("|---|---|")
    for key, value in driver_config():
        out.append(f"| {key} | {value} |")
    out.append("")

    out.append("## 資源主檔路徑（resource_d，pre/addon 預設皆空）\n")
    out.append("| 資源 kind | 主檔路徑（空 = 停用） |")
    out.append("|---|---|")
    for kind, path in resource_paths():
        out.append(f"| `{kind}` | {path or '（停用）'} |")
    out.append("\n覆寫分層（pre/main/addon）與 conf/import 差分說明："
               "`mudlib/conf/README.md`。\n")

    out.append("## GM 指令權限門檻（battle_config atcommand_levels）\n")
    out.append("| 指令 | 最低等級 |")
    out.append("|---|---|")
    for cmd, level in atcommand_levels():
        out.append(f"| @{cmd} | {level} |")
    out.append("")

    text = "\n".join(out)
    if args.out:
        pathlib.Path(args.out).write_text(text, encoding="utf-8")
        print(f"已寫入 {args.out}（{len(text)} 字元）", file=sys.stderr)
    else:
        print(text)


if __name__ == "__main__":
    main()
