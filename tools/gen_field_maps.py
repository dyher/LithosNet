#!/usr/bin/env python3
"""產生普隆德拉/依斯魯得/吉芬周邊地圖的文字格子（d/<map>/<map>.txt）。

骨架地形：100x100、`#` 阻擋（邊界 + 樹叢/岩壁/水池形狀），
其餘可走。地形由固定 seed 的程式生成（非 rAthena GAT 複製），
warp 落點、守衛、spawn 點周圍保證淨空。重跑本工具會重寫
MAPS 內地圖；prontera/prt_fild08 為既有手寫格子，不在此列。

用法：python3 tools/gen_field_maps.py
"""
import os
import random

ROOT = os.path.join(os.path.dirname(__file__), "..", "mudlib", "d")
W = H = 100

# 每圖：seed、淨空點（warp 落點/守衛/spawn，與 npc_sample.txt 對齊）、
# 地形風格（clusters 樹叢數、ponds 水池數、walls 岩壁段數）
MAPS = {
    "prt_fild00": dict(seed=100, clusters=26, ponds=2, walls=0,
                       clear=[(90, 50), (88, 50), (86, 52), (30, 30),
                              (60, 70), (45, 45), (70, 25)]),
    "prt_fild01": dict(seed=101, clusters=22, ponds=1, walls=2,
                       clear=[(50, 10), (50, 12), (52, 14), (50, 88),
                              (30, 60), (70, 60), (50, 50), (25, 30),
                              (75, 30)]),
    "prt_fild05": dict(seed=105, clusters=18, ponds=0, walls=5,
                       clear=[(50, 10), (50, 12), (52, 14), (50, 88),
                              (35, 55), (65, 55), (50, 70), (30, 30)]),
    "prt_fild06": dict(seed=106, clusters=24, ponds=3, walls=0,
                       clear=[(10, 50), (12, 50), (14, 52), (50, 88),
                              (40, 40), (65, 65), (55, 30), (30, 70),
                              (75, 40)]),
    "prt_maze01": dict(seed=201, clusters=6, ponds=1, walls=14,
                       clear=[(50, 10), (50, 12), (52, 14), (35, 45),
                              (65, 45), (50, 70), (30, 75), (70, 75)]),
    # 依斯魯得（衛星城市形狀：水池/競技場空地）+ 東原野
    "izlude": dict(seed=301, clusters=10, ponds=2, walls=0,
                   clear=[(50, 50), (48, 55), (52, 55), (47, 47),
                          (54, 47), (10, 50), (90, 50), (50, 30)]),
    "prt_fild07": dict(seed=107, clusters=20, ponds=2, walls=0,
                       clear=[(10, 50), (12, 50), (14, 52), (40, 40),
                              (60, 60), (50, 30), (70, 35)]),
    # 吉芬（魔法城市形狀：岩壁/塔樓牆段）+ 西原野
    "geffen": dict(seed=302, clusters=8, ponds=0, walls=3,
                   clear=[(50, 50), (48, 55), (52, 55), (47, 47),
                          (54, 47), (10, 50), (90, 50), (50, 70)]),
    "gef_fild00": dict(seed=303, clusters=24, ponds=1, walls=2,
                       clear=[(88, 50), (86, 52), (40, 40), (60, 65),
                              (35, 65), (65, 35), (50, 50)]),
    # 拉薩尼亞（喵族村形狀：水池/樹叢，南通依斯魯得飛空艇形狀）
    "lasagna": dict(seed=401, clusters=14, ponds=3, walls=0,
                    clear=[(50, 50), (48, 55), (52, 55), (47, 47),
                           (54, 47), (50, 10), (50, 30), (30, 70)]),
}


def gen(name, cfg):
    rng = random.Random(cfg["seed"])
    grid = [["."] * W for _ in range(H)]
    for x in range(W):
        grid[0][x] = grid[H - 1][x] = "#"
    for y in range(H):
        grid[y][0] = grid[y][W - 1] = "#"
    # 樹叢/岩塊：隨機小簇
    for _ in range(cfg["clusters"]):
        cx, cy = rng.randint(4, W - 5), rng.randint(4, H - 5)
        for _ in range(rng.randint(4, 14)):
            x = min(W - 2, max(1, cx + rng.randint(-3, 3)))
            y = min(H - 2, max(1, cy + rng.randint(-3, 3)))
            grid[y][x] = "#"
    # 水池：橢圓阻擋
    for _ in range(cfg["ponds"]):
        cx, cy = rng.randint(15, W - 16), rng.randint(15, H - 16)
        rx, ry = rng.randint(4, 8), rng.randint(3, 5)
        for y in range(H):
            for x in range(W):
                if ((x - cx) / rx) ** 2 + ((y - cy) / ry) ** 2 <= 1:
                    grid[y][x] = "#"
    # 岩壁段：橫/直牆帶缺口（迷宮/峽谷形狀）
    for _ in range(cfg["walls"]):
        if rng.random() < 0.5:
            y = rng.randint(12, H - 13)
            gap = rng.randint(10, W - 11)
            for x in range(3, W - 3):
                if abs(x - gap) > 2:
                    grid[y][x] = "#"
        else:
            x = rng.randint(12, W - 13)
            gap = rng.randint(10, H - 11)
            for y in range(3, H - 3):
                if abs(y - gap) > 2:
                    grid[y][x] = "#"
    # 淨空：關鍵點半徑 3 內可走（邊界除外）
    for cx, cy in cfg["clear"]:
        for y in range(max(1, cy - 3), min(H - 1, cy + 4)):
            for x in range(max(1, cx - 3), min(W - 1, cx + 4)):
                grid[y][x] = "."
    return "\n".join("".join(row) for row in grid) + "\n"


def main():
    for name, cfg in MAPS.items():
        path = os.path.join(ROOT, name, f"{name}.txt")
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8") as fh:
            fh.write(gen(name, cfg))
        print(f"wrote {path}")


if __name__ == "__main__":
    main()
