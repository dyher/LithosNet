#!/usr/bin/env python3
# daemon 公開 API 索引產生器（Fusion/Weiss Pascal interface 段的
# 等價物）：掃描 mudlib/adm/daemons/*.lpc（+ battle_config/boot/
# protocols）的頂層函式定義，產生 docs/daemon公開API索引.md，
# 新手先讀索引就懂每個 daemon 的邊界，不必通讀實作。
#
# 用法：python3 tools/gen_daemon_api_index.py
# 函式簽名以原始碼為準；本索引是產生檔，勿手改（改 daemon 後重跑）。
import pathlib
import re

ROOT = pathlib.Path(__file__).resolve().parent.parent
OUT = ROOT / "docs" / "daemon公開API索引.md"

# 頂層函式定義：行首型別 + 名稱 + (參數) + {（可跨行參數只取首行起點）
FUNC = re.compile(
    r"^(?:nosave\s+|static\s+)?"
    r"(void|int|string|mapping|object|mixed|float|buffer)"
    r"(\s*\*\s*|\s+)([A-Za-z_]\w*)\s*\(([^)]*)\)\s*\{",
    re.M,
)


def header_summary(lines):
    """檔頭註解前兩行（非空）當一句話說明。"""
    picked = []
    for line in lines:
        t = line.strip()
        if t.startswith("//"):
            text = t[2:].strip()
            if text:
                picked.append(text)
            if len(picked) >= 2:
                break
        elif t:
            break
    return " ".join(picked)


def scan(path):
    src = path.read_text(encoding="utf-8")
    lines = src.splitlines()
    funcs = []
    for m in FUNC.finditer(src):
        name = m.group(3)
        if name == "create":
            continue
        lineno = src.count("\n", 0, m.start()) + 1
        sig = f"{m.group(1)}{m.group(2).strip()} {name}({m.group(4).strip()})"
        sig = re.sub(r"\s+", " ", sig).replace(" * ", " *")
        funcs.append((name, sig, lineno))
    return header_summary(lines), funcs


def main():
    targets = sorted((ROOT / "mudlib/adm/daemons").glob("*.lpc"))
    targets += [ROOT / "mudlib/adm" / n
                for n in ("battle_config.lpc", "boot.lpc", "protocols.lpc")]
    out = ["# daemon 公開 API 索引\n",
           "由 `tools/gen_daemon_api_index.py` 產生（Fusion/Weiss "
           "`interface` 段的等價物）：先讀本索引懂邊界，再讀實作。"
           "簽名與行號以產生當下原始碼為準，改 daemon 後重跑產生器；"
           "勿手改本檔。\n"]
    total = 0
    for path in targets:
        rel = path.relative_to(ROOT)
        summary, funcs = scan(path)
        total += len(funcs)
        out.append(f"## {path.stem}（`{rel}`，{len(funcs)} 個函式）\n")
        if summary:
            out.append(f"> {summary}\n")
        for name, sig, lineno in funcs:
            out.append(f"- `{sig}` — {rel}:{lineno}")
        out.append("")
    out.append(f"合計 {len(targets)} 個檔案、{total} 個公開函式"
               "（不含 create）。\n")
    OUT.write_text("\n".join(out), encoding="utf-8")
    print(f"{OUT.relative_to(ROOT)}: {len(targets)} 檔 {total} 函式")


if __name__ == "__main__":
    main()
