#!/usr/bin/env python3
"""Verify BALL x PIT layout coverage, overlap, and building placement in layout-blueprint.html."""

import json
import math
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
HTML_PATH = ROOT / "layout-blueprint.html"

# Harvest range from building center (in tiles, matching Assembly-CSharp.dll GetRange)
HARVEST_RULES = {
    "smine": {"center_radius": 2, "target": "stone", "name": "Stone Mine"},
    "shouse": {"center_radius": 2, "target": "stone", "name": "Hovel (Theater)"},
    "farm": {"center_radius": 3, "target": "wheat", "name": "Farm"},
    "whouse": {"center_radius": 3, "target": "wheat", "name": "Wheat House"},
    "lumber": {"center_radius": 3, "target": "wood", "name": "Lumberyard"},
    "fhouse": {"center_radius": 3, "target": "wood", "name": "Wood House"},
}


def extract_optimized_mode(html_text: str):
    """Parse optimized mode fills and blocks from layout-blueprint.html."""
    cols_m = re.search(r"const COLS\s*=\s*(\d+);", html_text)
    rows_m = re.search(r"const ROWS\s*=\s*(\d+);", html_text)
    cols = int(cols_m.group(1))
    rows = int(rows_m.group(1))

    opt_m = re.search(r"optimized:\s*\{(.*?)\n\s*\},\s*\n\s*current:", html_text, re.S)
    if not opt_m:
        raise RuntimeError("Could not locate 'optimized' block in layout-blueprint.html")
    opt_body = opt_m.group(1)

    fills_m = re.search(r"fills:\s*(\[.*?\])\s*,\s*\n\s*blocks:", opt_body, re.S)
    blocks_m = re.search(r"blocks:\s*(\[.*?\])\s*(?:\n\s*\})?$", opt_body, re.S)

    # Strip JS line comments before json.loads
    fills_raw = re.sub(r"//.*", "", fills_m.group(1))
    blocks_raw = re.sub(r"//.*", "", blocks_m.group(1))
    fills = json.loads(fills_raw)
    blocks = json.loads(blocks_raw)
    return cols, rows, fills, blocks


def verify():
    html_text = HTML_PATH.read_text(encoding="utf-8")
    cols, rows, fills, blocks = extract_optimized_mode(html_text)

    grid = [["empty" for _ in range(cols)] for _ in range(rows)]
    for cx, cy, w, h, cls, _ in fills:
        for r in range(cy - 1, cy - 1 + h):
            for c in range(cx - 1, cx - 1 + w):
                grid[r][c] = cls

    occupied = [[None for _ in range(cols)] for _ in range(rows)]
    placement_errors = []

    for item in blocks:
        cx, cy, w, h, cls, label = item[:6]
        shape_cells = item[7] if len(item) > 7 else None
        iter_cells = (
            [(cy - 1 + dy, cx - 1 + dx) for dx, dy in shape_cells]
            if isinstance(shape_cells, list) and shape_cells
            else [(r, c) for r in range(cy - 1, cy - 1 + h) for c in range(cx - 1, cx - 1 + w)]
        )
        for r, c in iter_cells:
            if not (0 <= r < rows and 0 <= c < cols):
                placement_errors.append(f"Out of bounds: {label} at ({cx},{cy})")
                continue
            if occupied[r][c] is not None:
                # Allow Aura hubs (vet/cap/iron) to sit inside their own cluster rectangle (house/stat/inf)
                prev = occupied[r][c]
                if not (
                    (prev == "house" and cls == "vet")
                    or (prev == "stat" and cls == "cap")
                    or (prev == "inf" and cls == "iron")
                ):
                    placement_errors.append(
                        f"Overlap at (col={c+1}, row={r+1}): {prev} vs {cls} ({label})"
                    )
            occupied[r][c] = cls
            grid[r][c] = cls

    # Coverage check for passive harvest buildings
    coverage = {t: [[0 for _ in range(cols)] for _ in range(rows)] for t in ("stone", "wheat", "wood")}
    for item in blocks:
        cx, cy, w, h, cls, label = item[:6]
        if cls not in HARVEST_RULES:
            continue
        rule = HARVEST_RULES[cls]
        target = rule["target"]
        cr = rule["center_radius"]
        center_r = cy - 1 + h / 2.0
        center_c = cx - 1 + w / 2.0
        r_min = math.floor(center_r - cr)
        r_max = math.ceil(center_r + cr)
        c_min = math.floor(center_c - cr)
        c_max = math.ceil(center_c + cr)
        for r in range(r_min, r_max):
            for c in range(c_min, c_max):
                if 0 <= r < rows and 0 <= c < cols and grid[r][c] == target:
                    coverage[target][r][c] += 1

    uncovered = {t: [] for t in coverage}
    overlapped = {t: [] for t in coverage}
    totals = {t: 0 for t in coverage}

    for r in range(rows):
        for c in range(cols):
            cell = grid[r][c]
            if cell in coverage:
                totals[cell] += 1
                cnt = coverage[cell][r][c]
                if cnt == 0:
                    uncovered[cell].append((c + 1, r + 1))
                elif cnt > 1:
                    overlapped[cell].append((c + 1, r + 1, cnt))

    print(f"Grid: {cols}x{rows}")
    print(f"Resource tiles -> Stone: {totals['stone']}, Wheat: {totals['wheat']}, Wood: {totals['wood']}")
    has_err = False

    if placement_errors:
        has_err = True
        print("PLACEMENT ERRORS:")
        for e in placement_errors:
            print("  -", e)

    for t in ("stone", "wheat", "wood"):
        if uncovered[t]:
            has_err = True
            print(f"UNCOVERED {t.upper()} ({len(uncovered[t])} tiles): {uncovered[t][:10]}")
        if overlapped[t]:
            has_err = True
            print(f"OVERLAPPED {t.upper()} ({len(overlapped[t])} tiles): {overlapped[t][:10]}")

    if not has_err:
        print("PASS: 0 placement errors, 0 uncovered resource tiles, 0 radius overlaps!")
        return 0
    return 1


if __name__ == "__main__":
    sys.exit(verify())
