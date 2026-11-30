#!/usr/bin/env python3
"""Apply the optimized layout from layout-blueprint.html to meta1.yankai (with backup & restore)."""

import argparse
import re
import shutil
import struct
import subprocess
import sys
from collections import defaultdict
from datetime import datetime
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ROOT / "scripts"))

from read_save import (  # noqa: E402
    DEFAULT_DLL,
    DEFAULT_SAVE,
    TILE_WORLD_SIZE,
    OdinReader,
    load_building_catalog,
    load_building_enum,
    parse_save,
    rotate_shape,
)
from verify_layout import HARVEST_RULES, HTML_PATH, extract_optimized_mode  # noqa: E402

TITLE_RE = re.compile(r"^(.*?)\s*\(Lv\.(\d+),\s*rot=(\d+),\s*(\d+)x(\d+)")
RESOURCE_CLASS_BY_NAME = {
    "GraniteSlab": "stone",
    "DenseWheat": "wheat",
    "GrandTree": "wood",
    "WheatField": "wheat",
    "Forest": "wood",
}


class OffsetOdinReader(OdinReader):
    """OdinReader that also records byte offsets of scalar int32/float32 fields."""

    def read_node(self):
        tag = self.u8()
        if tag == 0x01:
            return self.str_raw(), self.read_body(is_ref=True)
        if tag == 0x02:
            return None, self.read_body(is_ref=True)
        if tag == 0x03:
            return self.str_raw(), self.read_body(is_ref=False)
        if tag == 0x04:
            return None, self.read_body(is_ref=False)
        if tag == 0x05:
            return "__END__", None
        if tag == 0x06:
            ln = self.i64()
            arr = [self.read_node()[1] for _ in range(ln)]
            assert self.u8() == 0x07
            return None, arr
        if tag == 0x08:
            ln, esz = self.i32(), self.i32()
            self.p += ln * esz
            return None, None
        if tag == 0x09:
            return self.str_raw(), ("REF", self.i32())
        if tag == 0x0A:
            return None, ("REF", self.i32())
        if tag in (0x0F, 0x2D):
            return self.str_raw(), None
        if tag in (0x10, 0x2E):
            return None, None
        if tag in (0x17, 0x19):
            name = self.str_raw()
            off = self.p
            return name, (self.i32(), off)
        if tag in (0x18, 0x1A):
            off = self.p
            return None, (self.i32(), off)
        if tag == 0x1D:
            return self.str_raw(), self.i64()
        if tag == 0x1E:
            return None, self.i64()
        if tag in (0x1F,):
            name = self.str_raw()
            off = self.p
            return name, (self.f32(), off)
        if tag in (0x20,):
            off = self.p
            return None, (self.f32(), off)
        if tag == 0x21:
            return self.str_raw(), self.f64()
        if tag == 0x22:
            return None, self.f64()
        if tag == 0x2B:
            return self.str_raw(), bool(self.u8())
        if tag == 0x2C:
            return None, bool(self.u8())
        if tag == 0x2F:
            return "__TYPE__", (self.i32(), self.str_raw())
        if tag == 0x30:
            return "__TYPEID__", self.i32()
        raise ValueError(f"Unknown Odin tag {tag:#x} at {self.p - 1:#x}")


def _scalar(v):
    return v[0] if isinstance(v, tuple) else v


def is_game_running() -> list[str]:
    """Return matching running BALL x PIT process lines, if any."""
    res = subprocess.run(["pgrep", "-fl", "BALL x PIT|Balls\\.app"], capture_output=True, text=True)
    return [line for line in res.stdout.strip().splitlines() if line]


def make_backup(save_path: Path) -> Path:
    """Create a timestamped backup next to save_path and return its path."""
    ts = datetime.now().strftime("%Y%m%d_%H%M%S")
    bak_path = save_path.with_name(f"{save_path.name}.bak.{ts}")
    shutil.copy2(save_path, bak_path)
    return bak_path


def _rot_candidates(info: dict | None) -> list[tuple[int, int, int, list[tuple[int, int]]]]:
    if not info:
        return [(0, 1, 1, [(0, 0)])]
    return [(r, *rotate_shape(info["base_w"], info["base_h"], info["base_cells"], r)) for r in range(4)]


def compute_patches(save_path: Path, dll_path: Path, html_path: Path, allow_missing: bool = False):
    """Map every building and resource in meta1.yankai to a 0-overlap target (X, Y, Rotation).

    Note: layout-blueprint.html uses CSS Grid where row 1 is TOP and row 30 is BOTTOM (launcher),
    whereas meta1.yankai uses Y=0 at BOTTOM (launcher) and Y=29*1.125 at TOP. So we flip Y.
    """
    enum_map = load_building_enum(dll_path)
    catalog = load_building_catalog(dll_path.parent.parent, enum_map)
    data = save_path.read_bytes()

    b_pos = data.index(b"\x01\x01\x09\x00\x00\x00" + "Buildings".encode("utf-16-le"))
    raw_bldgs = OffsetOdinReader(data, b_pos).read_node()[1]["_0"]
    cols, rows, fills, blocks = extract_optimized_mode(html_path.read_text(encoding="utf-8"))

    # Group save buildings and resources
    save_by_name = defaultdict(list)
    save_resources = defaultdict(list)
    for rb in raw_bldgs:
        tid = _scalar(rb["Type"])
        name = enum_map.get(tid, f"Type_{tid}")
        info = catalog.get(tid)
        dname = info["display_name"] if info else name
        if name in RESOURCE_CLASS_BY_NAME:
            save_resources[RESOURCE_CLASS_BY_NAME[name]].append((rb, name))
        else:
            save_by_name[dname].append((rb, name, info))

    for dname in save_by_name:
        save_by_name[dname].sort(key=lambda item: (-_scalar(item[0]["UpgradeLvl"]), _scalar(item[0]["Id"])))

    # Parse optimized blocks; flip Y from CSS-Grid top-down (cy=1..30) to game bottom-up (by=0..29)
    parsed_blocks = []
    for blk in blocks:
        cx, cy, w, h, cls, _short, title = blk[:7]
        m = TITLE_RE.match(title)
        if not m:
            raise ValueError(f"Cannot parse block title: {title!r}")
        dname, lvl, rot, tw, th = m.group(1), int(m.group(2)), int(m.group(3)), int(m.group(4)), int(m.group(5))
        # Flip Y for both position and shape_cells
        game_bx = cx - 1
        game_by = rows - (cy - 1 + h)
        sc = (
            set((dx, (h - 1) - dy) for dx, dy in blk[7])
            if len(blk) > 7 and isinstance(blk[7], list)
            else None
        )
        parsed_blocks.append((dname, lvl, rot, tw, th, game_bx, game_by, sc, cy, cls))

    # Match higher-level blocks first so levels align
    parsed_blocks.sort(key=lambda x: (-x[1], x[0]))
    harv_items = []
    urban_items = []
    skipped_blocks = []
    for dname, lvl, rot, tw, th, bx, by, sc, html_cy, cls in parsed_blocks:
        pool = save_by_name.get(dname)
        if not pool:
            if not allow_missing:
                raise ValueError(f"No remaining save building for {dname!r}")
            skipped_blocks.append((dname, bx, by, tw, th, sc, html_cy, cls))
            continue
        rb, name, info = pool.pop(0)
        # Auto-align rot with real game InnerGrid if flipped shape_cells matches a real rotation
        if info and sc:
            for r, rw2, rh2, c2 in _rot_candidates(info):
                if (rw2, rh2) == (tw, th) and set(c2) == sc:
                    rot = r
                    break
        rw, rh, cells = rotate_shape(info["base_w"], info["base_h"], info["base_cells"], rot) if info else (tw, th, [(0, 0)])
        entry = (rb, bx, by, rot, rw, rh, cells, info, dname)
        if cls in HARVEST_RULES or html_cy >= 13:
            harv_items.append(entry)
        else:
            urban_items.append(entry)

    leftover_bldgs = [dname for dname, pool in save_by_name.items() if pool]
    if leftover_bldgs:
        raise ValueError(f"Unassigned save buildings: {leftover_bldgs}")

    # Build terrain grid in game coordinates (by=0 is bottom/launcher, by=29 is top)
    grid = [["empty" for _ in range(cols)] for _ in range(rows)]
    for cx, cy, w, h, cls, _ in fills:
        for r_html in range(cy - 1, cy - 1 + h):
            game_y = (rows - 1) - r_html
            for c in range(cx - 1, cx - 1 + w):
                grid[game_y][c] = cls

    occ = set()
    patches = []
    for rb, bx, by, rot, rw, rh, cells, _info, dname in harv_items:
        for dx, dy in cells:
            occ.add((bx + dx, by + dy))
            grid[by + dy][bx + dx] = "harv"
        patches.append((rb, bx, by, rot, rw, rh, dname))

    # Reserve cells of skipped harvester-zone blocks so resources don't fill their empty slots
    for dname, bx, by, tw, th, sc, html_cy, cls in skipped_blocks:
        if cls in HARVEST_RULES or html_cy >= 13:
            cells = sc if sc else [(dx, dy) for dx in range(tw) for dy in range(th)]
            for dx, dy in cells:
                occ.add((bx + dx, by + dy))
                grid[by + dy][bx + dx] = "harv"

    # Place resources on remaining resource tiles (stone/wheat/wood), avoiding occ
    res_targets = {"stone": [], "wheat": [], "wood": [], "extra": []}
    for game_y in range(rows):
        for c in range(cols):
            if (c, game_y) in occ:
                continue
            cell = grid[game_y][c]
            if cell in ("stone", "wheat", "wood"):
                res_targets[cell].append((c, game_y))
            elif cell == "empty" and game_y <= 17:
                res_targets["extra"].append((c, game_y))

    for res_cls in ("stone", "wheat", "wood"):
        items = save_resources[res_cls]
        targets = list(res_targets[res_cls])
        if len(items) > len(targets):
            diff = len(items) - len(targets)
            if len(res_targets["extra"]) < diff:
                raise ValueError(f"Not enough tiles for {res_cls}: need {len(items)}, have {len(targets)}")
            targets.extend(res_targets["extra"][:diff])
            res_targets["extra"] = res_targets["extra"][diff:]
        for (rb, name), (bx, by) in zip(items, targets):
            occ.add((bx, by))
            patches.append((rb, bx, by, 0, 1, 1, name))

    # Forbid urban buildings from entering resource zone (anything marked stone/wheat/wood/harv)
    forbidden = set(occ)
    for game_y in range(rows):
        for c in range(cols):
            if grid[game_y][c] in ("stone", "wheat", "wood"):
                forbidden.add((c, game_y))

    # Place urban buildings in top half (game_y = 15..29), preferring exact optimized position, 0 overlaps
    urban_occ = set(forbidden)
    fallback_urban = []
    for rb, pref_x, pref_y, pref_rot, rw, rh, cells, info, dname in urban_items:
        pts = [(pref_x + dx, pref_y + dy) for dx, dy in cells]
        if (
            0 <= pref_x
            and pref_x + rw <= cols
            and 15 <= pref_y
            and pref_y + rh <= rows
            and not any(pt in urban_occ for pt in pts)
        ):
            urban_occ.update(pts)
            patches.append((rb, pref_x, pref_y, pref_rot, rw, rh, dname))
        else:
            fallback_urban.append((rb, pref_x, pref_y, pref_rot, rw, rh, cells, info, dname))

    fallback_urban.sort(key=lambda x: (-len(x[6]), x[8]))
    for rb, pref_x, pref_y, pref_rot, _rw, _rh, _cells, info, dname in fallback_urban:
        rots = _rot_candidates(info)
        best = None
        best_score = 10**9
        for r, rw, rh, cells in rots:
            for y in range(15, rows - rh + 1):
                for x in range(0, cols - rw + 1):
                    pts = [(x + dx, y + dy) for dx, dy in cells]
                    if any(pt in urban_occ for pt in pts):
                        continue
                    score = abs(x - pref_x) + abs(y - pref_y) + (0.0 if r == pref_rot else 0.5)
                    if score < best_score:
                        best_score = score
                        best = (x, y, r, rw, rh, pts)
        if best is None:
            raise RuntimeError(f"Could not place urban building {dname!r} without overlap")
        x, y, r, rw, rh, pts = best
        urban_occ.update(pts)
        patches.append((rb, x, y, r, rw, rh, dname))

    return data, patches, skipped_blocks


def apply_patches(data: bytes, patches: list) -> bytes:
    """Patch X, Y, Rotation in-place in a copy of meta1.yankai bytes."""
    buf = bytearray(data)
    for rb, bx, by, rot, rw, rh, _label in patches:
        world_x = (bx + (rw - 1) * 0.5) * TILE_WORLD_SIZE
        world_y = (by + (rh - 1) * 0.5) * TILE_WORLD_SIZE
        struct.pack_into("<f", buf, rb["X"][1], world_x)
        struct.pack_into("<f", buf, rb["Y"][1], world_y)
        struct.pack_into("<i", buf, rb["Rotation"][1], rot)
    return bytes(buf)


def main():
    parser = argparse.ArgumentParser(description="Apply optimized layout from layout-blueprint.html to meta1.yankai.")
    parser.add_argument("--save", type=Path, default=DEFAULT_SAVE)
    parser.add_argument("--dll", type=Path, default=DEFAULT_DLL)
    parser.add_argument("--html", type=Path, default=HTML_PATH)
    parser.add_argument("--apply", action="store_true", help="Backup and write patched meta1.yankai (game must be closed)")
    parser.add_argument("--allow-missing", action="store_true", help="Skip optimized blocks missing from save and reserve their slots")
    parser.add_argument("--restore", type=Path, help="Restore meta1.yankai from the given backup file")
    args = parser.parse_args()

    if args.restore:
        if not args.restore.exists():
            print(f"Backup not found: {args.restore}", file=sys.stderr)
            return 1
        procs = is_game_running()
        if procs:
            print("ERROR: BALL x PIT is currently running. Close the game before restoring:", *procs, sep="\n  ")
            return 1
        shutil.copy2(args.restore, args.save)
        print(f"Restored {args.save} from {args.restore}")
        return 0

    data, patches, skipped_blocks = compute_patches(
        args.save, args.dll, args.html, allow_missing=args.allow_missing
    )
    patched = apply_patches(data, patches)
    print(f"Prepared {len(patches)} in-place patches (buildings + resources). Byte length unchanged: {len(data)} -> {len(patched)}")
    if skipped_blocks:
        print(f"Skipped {len(skipped_blocks)} missing building(s) (reserved empty slots):")
        for dname, bx, by, tw, th, _sc, html_cy, _cls in skipped_blocks:
            print(f"  - {dname} ({tw}x{th}) at game=(x={bx}, y={by}), html=(cx={bx+1}, cy={html_cy})")

    if not args.apply:
        print("DRY-RUN complete. Re-run with --apply (after closing BALL x PIT) to backup and write meta1.yankai.")
        return 0

    procs = is_game_running()
    if procs:
        print("ERROR: BALL x PIT is currently running. Close the game first so it doesn't overwrite meta1.yankai:", *procs, sep="\n  ")
        return 1

    bak_path = make_backup(args.save)
    print(f"Backup created: {bak_path}")
    args.save.write_bytes(patched)

    enum_map = load_building_enum(args.dll)
    catalog = load_building_catalog(args.dll.parent.parent, enum_map)
    verified = parse_save(args.save, enum_map, catalog)
    val = verified["validation"]
    print(
        f"Post-write validation: {len(verified['buildings'])} total items, "
        f"{len(val['overlaps'])} overlaps, {len(val['out_of_bounds'])} out-of-bounds"
    )
    if val["overlaps"] or val["out_of_bounds"]:
        print("VALIDATION FAILED! Restoring from backup...")
        shutil.copy2(bak_path, args.save)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
