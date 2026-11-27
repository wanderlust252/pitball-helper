#!/usr/bin/env python3
"""Read BALL x PIT town grid, chunks, building shapes, and resources from local save & game data."""

import argparse
import json
import re
import struct
import sys
from collections import Counter
from pathlib import Path

DEFAULT_SAVE = Path.home() / "Library/Application Support/Kenny Sun/BALL x PIT/meta1.yankai"
DEFAULT_DLL = (
    Path.home()
    / "Library/Application Support/Steam/steamapps/common/BALLxPIT/Balls.app/Contents/Resources/Data/Managed/Assembly-CSharp.dll"
)
TILE_WORLD_SIZE = 1.125

BUILDING_CATS = {0: "Economy", 1: "Warfare", 2: "Housing"}
RESOURCE_NAMES = {"DenseWheat", "GrandTree", "GraniteSlab", "CrystalCluster", "WheatField", "Forest"}

RESOURCE_STYLE = {
    "DenseWheat": ("wheat", "W"),
    "WheatField": ("wheat", "W"),
    "GrandTree": ("wood", "WD"),
    "Forest": ("wood", "WD"),
    "GraniteSlab": ("stone", "S"),
    "CrystalCluster": ("ctile", "CR"),
}


def classify_building_css(name: str, category: str) -> str:
    """Map a BuildingType name & category to layout-blueprint.html CSS class."""
    if name == "IdleStoneMine":
        return "smine"
    if name in ("IdleLumberyard", "Lumberyard"):
        return "lumber"
    if name in ("IdleFarm", "Farm"):
        return "farm"
    if name == "GoldMine":
        return "gold"
    if name == "VeteranHut":
        return "vet"
    if name == "CaptainQuarters":
        return "cap"
    if name.startswith("FloatingFortress"):
        return "iron"
    if name in ("Furnace", "FissionChamber", "CrystalMonolith", "CrystalCavern"):
        return "crystal"
    if category == "Housing":
        return "house"
    return "util"


def load_building_enum(dll_path: Path) -> dict[int, str]:
    """Extract BuildingType enum {int: name} from Assembly-CSharp.dll ECMA-335 metadata."""
    if not dll_path.exists():
        return {}
    dll = dll_path.read_bytes()
    pe_off = struct.unpack_from("<I", dll, 0x3C)[0]
    num_sec = struct.unpack_from("<H", dll, pe_off + 6)[0]
    opt_sz = struct.unpack_from("<H", dll, pe_off + 20)[0]
    cli_rva = struct.unpack_from("<I", dll, pe_off + 24 + 208)[0]
    sec_off = pe_off + 24 + opt_sz
    secs = [
        struct.unpack_from("<IIII", dll, sec_off + i * 40 + 8)
        for i in range(num_sec)
    ]

    def rva2off(rva: int) -> int:
        for vsize, va, rsz, roff in secs:
            if va <= rva < va + max(vsize, rsz):
                return roff + (rva - va)
        raise ValueError(f"RVA {rva:#x} not found")

    cli_off = rva2off(cli_rva)
    meta_rva = struct.unpack_from("<I", dll, cli_off + 8)[0]
    meta_off = rva2off(meta_rva)
    ver_len = struct.unpack_from("<I", dll, meta_off + 12)[0]
    num_streams = struct.unpack_from("<H", dll, meta_off + 16 + ver_len + 2)[0]
    p = meta_off + 16 + ver_len + 4
    streams = {}
    for _ in range(num_streams):
        soff, ssz = struct.unpack_from("<II", dll, p)
        p += 8
        end = dll.index(b"\x00", p)
        sname = dll[p:end].decode("ascii")
        p = (end + 4) & ~3
        streams[sname] = (meta_off + soff, ssz)

    str_off, _ = streams["#Strings"]
    blob_off, _ = streams["#Blob"]
    t_off, _ = streams["#~"]

    def get_str(idx: int) -> str:
        end = dll.index(b"\x00", str_off + idx)
        return dll[str_off + idx : end].decode("utf-8", errors="replace")

    valid_mask = struct.unpack_from("<Q", dll, t_off + 8)[0]
    heap_sizes = dll[t_off + 6]
    str_sz = 4 if (heap_sizes & 1) else 2
    guid_sz = 4 if (heap_sizes & 2) else 2
    blob_sz = 4 if (heap_sizes & 4) else 2

    rc = {}
    p = t_off + 24
    for tid in range(64):
        if (valid_mask >> tid) & 1:
            rc[tid] = struct.unpack_from("<I", dll, p)[0]
            p += 4

    def isz(tid: int) -> int:
        return 4 if rc.get(tid, 0) >= 65536 else 2

    def csz(tids: list[int], bits: int) -> int:
        return 4 if max(rc.get(t, 0) for t in tids) >= (1 << (16 - bits)) else 2

    sizes = {
        0: 2 + str_sz + 3 * guid_sz,
        1: csz([0, 1, 26, 35], 2) + 2 * str_sz,
        2: 4 + 2 * str_sz + csz([2, 1, 27], 2) + isz(4) + isz(6),
        3: isz(4),
        4: 2 + str_sz + blob_sz,
        5: isz(6),
        6: 4 + 2 + 2 + str_sz + blob_sz + isz(8),
        7: isz(8),
        8: 2 + 2 + str_sz,
        9: isz(2) + csz([2, 1, 27], 2),
        10: csz([2, 1, 0, 6, 27], 3) + str_sz + blob_sz,
        11: 2 + csz([4, 8, 23], 2) + blob_sz,
    }
    tbl_off = {}
    for tid in range(12):
        if (valid_mask >> tid) & 1:
            tbl_off[tid] = p
            p += rc[tid] * sizes[tid]

    td_off, td_sz = tbl_off[2], sizes[2]
    td_field_off = 4 + 2 * str_sz + csz([2, 1, 27], 2)
    for i in range(rc[2]):
        rp = td_off + i * td_sz
        nidx = struct.unpack_from("<I" if str_sz == 4 else "<H", dll, rp + 4)[0]
        if get_str(nidx) != "BuildingType":
            continue
        f_start = struct.unpack_from("<I" if isz(4) == 4 else "<H", dll, rp + td_field_off)[0]
        f_end = struct.unpack_from("<I" if isz(4) == 4 else "<H", dll, rp + td_sz + td_field_off)[0]
        c_off, c_sz = tbl_off[11], sizes[11]
        pc_sz = csz([4, 8, 23], 2)
        const_map = {}
        for ci in range(rc[11]):
            cp = c_off + ci * c_sz
            parent = struct.unpack_from("<I" if pc_sz == 4 else "<H", dll, cp + 2)[0]
            if (parent & 3) == 0:
                bidx = struct.unpack_from("<I" if blob_sz == 4 else "<H", dll, cp + 2 + pc_sz)[0]
                const_map[parent >> 2] = struct.unpack_from("<i", dll, blob_off + bidx + 1)[0]
        f_off, f_sz = tbl_off[4], sizes[4]
        result = {}
        for fi in range(f_start, f_end):
            if fi in const_map:
                fp = f_off + (fi - 1) * f_sz
                fn_idx = struct.unpack_from("<I" if str_sz == 4 else "<H", dll, fp + 2)[0]
                name = get_str(fn_idx)
                result[const_map[fi]] = name[1:] if name.startswith("k") else name
        return result
    return {}


def _parse_unity_assets(path: Path):
    """Parse Unity SerializedFile (format >= 22) object table."""
    b = path.read_bytes()
    fmt = struct.unpack_from(">I", b, 8)[0]
    if fmt != 22:
        raise ValueError(f"Unsupported Unity SerializedFile format {fmt} in {path.name}")
    data_off = struct.unpack_from(">Q", b, 32)[0]
    pos = b.index(b"\x00", 48) + 1 + 5
    tc = struct.unpack_from("<i", b, pos)[0]
    pos += 4
    types = []
    for _ in range(tc):
        cid, _stripped, script_idx = struct.unpack_from("<ibh", b, pos)
        pos += 7
        if cid == 114:
            pos += 16
        pos += 16
        types.append((cid, script_idx))
    oc = struct.unpack_from("<i", b, pos)[0]
    pos += 4
    objs = []
    for _ in range(oc):
        pos = (pos + 3) & ~3
        pid, bstart, bsize, tid = struct.unpack_from("<qQIi", b, pos)
        pos += 24
        cid, _sidx = types[tid]
        objs.append((pid, data_off + bstart, bsize, cid))
    return b, objs


def _find_building_info_script_pid(gg_assets_path: Path) -> int:
    """Locate the MonoScript PathID for BuildingInfo in globalgamemanagers.assets."""
    if not gg_assets_path.exists():
        return 1486
    b, objs = _parse_unity_assets(gg_assets_path)
    for pid, off, sz, cid in objs:
        if cid == 115:
            slen = struct.unpack_from("<i", b, off)[0]
            if 0 < slen < 100 and b[off + 4 : off + 4 + slen] == b"BuildingInfo":
                return pid
    return 1486


def _parse_odin_inner_grid(ser_bytes: bytes) -> list[list[bool]] | None:
    """Decode Odin-serialized bool[,] InnerGrid from BuildingInfo SerializationData."""
    if len(ser_bytes) < 30:
        return None
    idx = ser_bytes.find("ranks".encode("utf-16-le"))
    if idx == -1:
        return None
    p = idx + 10
    if ser_bytes[p] != 0x01:
        return None
    ln = struct.unpack_from("<i", ser_bytes, p + 1)[0]
    dims_str = ser_bytes[p + 5 : p + 5 + ln * 2].decode("utf-16-le")
    d0, d1 = map(int, dims_str.split("|"))
    p += 5 + ln * 2
    vals = []
    for _ in range(d0 * d1):
        if ser_bytes[p] != 0x2C:
            return None
        vals.append(bool(ser_bytes[p + 1]))
        p += 2
    return [[vals[i * d1 + j] for j in range(d1)] for i in range(d0)]


def _extract_display_name(tail: bytes, fallback: str) -> str:
    """Extract the localized English display name from BuildingInfo trailing fields."""
    strs = []
    i = 0
    while i < len(tail) - 4:
        slen = struct.unpack_from("<i", tail, i)[0]
        if 2 <= slen <= 150 and i + 4 + slen <= len(tail):
            s = tail[i + 4 : i + 4 + slen]
            if all(32 <= c < 127 for c in s):
                strs.append(s.decode("ascii"))
                i += 4 + ((slen + 3) & ~3)
                continue
        i += 4
    gen_idx = next((idx for idx, s in enumerate(strs) if s.startswith("Generated/")), None)
    if gen_idx is not None and gen_idx + 1 < len(strs):
        return strs[gen_idx + 1]
    return strs[0] if strs else fallback


def load_building_catalog(data_dir: Path, enum_map: dict[int, str]) -> dict[int, dict]:
    """Extract BuildingInfo footprints and display names from sharedassets1.assets."""
    sa1 = data_dir / "sharedassets1.assets"
    if not sa1.exists():
        return {}
    script_pid = _find_building_info_script_pid(data_dir / "globalgamemanagers.assets")
    b, objs = _parse_unity_assets(sa1)
    catalog = {}
    for _pid, off, sz, cid in objs:
        if cid != 114:
            continue
        _scr_fid, scr_pid = struct.unpack_from("<iq", b, off + 16)
        if scr_pid != script_pid:
            continue
        nlen = struct.unpack_from("<i", b, off + 28)[0]
        asset_name = b[off + 32 : off + 32 + nlen].decode("utf-8", errors="replace")
        p = off + 32 + ((nlen + 3) & ~3)
        _ser_fmt, ser_len = struct.unpack_from("<ii", b, p)
        inner_grid = _parse_odin_inner_grid(b[p + 8 : p + 8 + ser_len])

        # Skip remaining Odin SerializationData fields (32 bytes) to reach BuildingInfo fields
        q = p + 8 + ((ser_len + 3) & ~3) + 32
        btype, bcat = struct.unpack_from("<ii", b, q)
        q += 8 + 12  # Icon PPtr
        lvl_cnt = struct.unpack_from("<i", b, q)[0]
        q += 4 + lvl_cnt * 12  # LevelIcons
        q += 4 + 12 + 4 + 12  # IsMeshBorrowed, MeshPrefab, IsScaffoldBorrowed, ScaffoldPrefab
        col_type, w, h, num_tiles = struct.unpack_from("<iiif", b, q)

        use_ig = (
            col_type == 1
            and inner_grid is not None
            and len(inner_grid) == w
            and len(inner_grid[0]) == h
        )
        if use_ig:
            # Odin TableMatrix stores [x][y_from_top]; convert to bottom-left origin [x, y_from_bottom]
            base_cells = [
                (ix, h - 1 - iy)
                for ix in range(w)
                for iy in range(h)
                if inner_grid[ix][iy]
            ]
        else:
            base_cells = [(ix, iy) for ix in range(w) for iy in range(h)]

        enum_name = enum_map.get(btype, asset_name)
        display_name = _extract_display_name(b[q : off + sz], enum_name)
        catalog[btype] = {
            "type_id": btype,
            "name": enum_name,
            "display_name": display_name,
            "asset_name": asset_name,
            "category": BUILDING_CATS.get(bcat, f"Cat_{bcat}"),
            "base_w": w,
            "base_h": h,
            "col_type": col_type,
            "num_tiles": int(round(num_tiles)),
            "is_custom_shape": use_ig and len(base_cells) < w * h,
            "base_cells": base_cells,
        }
    return catalog


def rotate_shape(
    w: int, h: int, cells: list[tuple[int, int]], rot: int
) -> tuple[int, int, list[tuple[int, int]]]:
    """Rotate local bottom-left-origin cells clockwise by rot * 90 degrees."""
    cw, ch = w, h
    cur = list(cells)
    for _ in range(rot % 4):
        cur = [(y, cw - 1 - x) for x, y in cur]
        cw, ch = ch, cw
    cur.sort(key=lambda c: (c[1], c[0]))
    return cw, ch, cur


def shape_to_rows(w: int, h: int, cells: list[tuple[int, int]]) -> list[str]:
    """Render shape as top-to-bottom ASCII rows ('#' = occupied, '.' = empty)."""
    cell_set = set(cells)
    return [
        "".join("#" if (x, y) in cell_set else "." for x in range(w))
        for y in range(h - 1, -1, -1)
    ]


class OdinReader:
    """Minimal OdinSerializer binary stream reader."""

    def __init__(self, b: bytes, pos: int = 0):
        self.b = b
        self.p = pos

    def u8(self) -> int:
        v = self.b[self.p]
        self.p += 1
        return v

    def i32(self) -> int:
        v = struct.unpack_from("<i", self.b, self.p)[0]
        self.p += 4
        return v

    def i64(self) -> int:
        v = struct.unpack_from("<q", self.b, self.p)[0]
        self.p += 8
        return v

    def f32(self) -> float:
        v = struct.unpack_from("<f", self.b, self.p)[0]
        self.p += 4
        return v

    def f64(self) -> float:
        v = struct.unpack_from("<d", self.b, self.p)[0]
        self.p += 8
        return v

    def str_raw(self) -> str:
        cs = self.u8()
        ln = self.i32()
        if cs == 0:
            s = self.b[self.p : self.p + ln].decode("latin1")
            self.p += ln
        else:
            s = self.b[self.p : self.p + ln * 2].decode("utf-16-le")
            self.p += ln * 2
        return s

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
            return self.str_raw(), self.i32()
        if tag in (0x18, 0x1A):
            return None, self.i32()
        if tag == 0x1D:
            return self.str_raw(), self.i64()
        if tag == 0x1E:
            return None, self.i64()
        if tag == 0x1F:
            return self.str_raw(), self.f32()
        if tag == 0x20:
            return None, self.f32()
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

    def read_body(self, is_ref: bool):
        if self.b[self.p] in (0x2F, 0x30):
            self.read_node()
        obj = {"__ref": self.i32()} if is_ref else {}
        idx = 0
        while True:
            k, v = self.read_node()
            if k == "__END__":
                break
            if k is None:
                obj[f"_{idx}"] = v
                idx += 1
            else:
                obj[k] = v
        return obj


def parse_save(save_path: Path, enum_map: dict[int, str], catalog: dict[int, dict]) -> dict:
    """Parse BaseChunks and Buildings with exact rotated footprints from meta1.yankai."""
    data = save_path.read_bytes()

    marker = b"\x01\x01\x09\x00\x00\x00" + "Buildings".encode("utf-16-le")
    b_pos = data.index(marker)
    bldgs_raw = OdinReader(data, b_pos).read_node()[1]["_0"]

    c_marker = b"\x01\x01\x0a\x00\x00\x00" + "BaseChunks".encode("utf-16-le")
    c_pos = data.index(c_marker)
    chunks_raw = OdinReader(data, c_pos).read_node()[1]["_0"]

    def unwrap(x):
        return x["_0"] if isinstance(x, dict) and "_0" in x else x

    chunks_2d = [unwrap(col) for col in chunks_raw]
    chunk_cols = len(chunks_2d)
    chunk_rows = len(chunks_2d[0])
    tiles_2d = [unwrap(tcol) for tcol in unwrap(chunks_2d[0][0]["Tiles"])]
    tile_w = len(tiles_2d)
    tile_h = len(tiles_2d[0])
    cols = chunk_cols * tile_w
    rows = chunk_rows * tile_h
    purchased = sum(1 for col in chunks_2d for ch in col if ch.get("IsPurchased"))

    occ_grid: dict[tuple[int, int], str] = {}
    overlaps = []
    out_of_bounds = []
    buildings = []

    for b in bldgs_raw:
        tid = b.get("Type")
        rot = b.get("Rotation", 0)
        name = enum_map.get(tid, f"Type_{tid}")
        info = catalog.get(tid)
        if info:
            rw, rh, cells = rotate_shape(info["base_w"], info["base_h"], info["base_cells"], rot)
            cat = info["category"]
            is_custom = info["is_custom_shape"]
        else:
            rw, rh, cells = 1, 1, [(0, 0)]
            cat = "Unknown"
            is_custom = False

        cx = b.get("X", 0.0) / TILE_WORLD_SIZE
        cy = b.get("Y", 0.0) / TILE_WORLD_SIZE
        bx = round(cx - (rw - 1) * 0.5)
        by = round(cy - (rh - 1) * 0.5)
        occupied = [[bx + dx, by + dy] for dx, dy in cells]

        for gx, gy in occupied:
            if not (0 <= gx < cols and 0 <= gy < rows):
                out_of_bounds.append({"name": name, "x": gx, "y": gy})
            elif (gx, gy) in occ_grid:
                overlaps.append({"x": gx, "y": gy, "a": occ_grid[(gx, gy)], "b": name})
            else:
                occ_grid[(gx, gy)] = name

        buildings.append(
            {
                "id": b.get("Id"),
                "type_id": tid,
                "name": name,
                "display_name": info["display_name"] if info else name,
                "category": cat,
                "is_resource": name in RESOURCE_NAMES,
                "bx": bx,
                "by": by,
                "w": rw,
                "h": rh,
                "rot": rot,
                "lvl": b.get("UpgradeLvl", 0),
                "is_custom_shape": is_custom,
                "shape": shape_to_rows(rw, rh, cells),
                "cells": [[dx, dy] for dx, dy in cells],
                "occupied": occupied,
            }
        )

    return {
        "grid": {
            "chunks_x": chunk_cols,
            "chunks_y": chunk_rows,
            "chunk_w": tile_w,
            "chunk_h": tile_h,
            "cols": cols,
            "rows": rows,
            "purchased_chunks": purchased,
            "total_chunks": chunk_cols * chunk_rows,
        },
        "validation": {
            "overlaps": overlaps,
            "out_of_bounds": out_of_bounds,
        },
        "buildings": buildings,
    }


def render_ascii_map(result: dict) -> str:
    """Render the 40x30 town grid top-to-bottom using distinct symbols per type."""
    cols = result["grid"]["cols"]
    rows = result["grid"]["rows"]
    grid = [["." for _ in range(cols)] for _ in range(rows)]
    res_char = {"DenseWheat": "w", "GrandTree": "t", "GraniteSlab": "s", "CrystalCluster": "c"}
    for b in result["buildings"]:
        if b["is_resource"]:
            ch = res_char.get(b["name"], "r")
        else:
            ch = b["name"][0].upper()
        for gx, gy in b["occupied"]:
            if 0 <= gx < cols and 0 <= gy < rows:
                grid[gy][gx] = ch

    lines = ["   " + "".join(str((c + 1) // 10) if (c + 1) % 10 == 0 else " " for c in range(cols))]
    lines.append("   " + "".join(str((c + 1) % 10) for c in range(cols)))
    for y in range(rows - 1, -1, -1):
        lines.append(f"{y:2d} " + "".join(grid[y]))
    return "\n".join(lines)


def sync_html_current(result: dict, html_path: Path) -> None:
    """Update the 'current' mode fills and exact polygon blocks in layout-blueprint.html."""
    rows = result["grid"]["rows"]
    fills = []
    blocks = []

    for b in result["buildings"]:
        name = b["name"]
        if b["is_resource"]:
            cls, lbl = RESOURCE_STYLE.get(name, ("empty", "?"))
            cx = b["bx"] + 1
            cy = rows - b["by"]
            fills.append([cx, cy, 1, 1, cls, lbl])
            continue

        cx = b["bx"] + 1
        cy = rows - (b["by"] + b["h"]) + 1
        cls = classify_building_css(name, b["category"])
        disp = b.get("display_name") or name
        short = disp[:6] if b["w"] >= 2 else disp[:3]
        full = f"{disp} (Lv.{b['lvl']}, rot={b['rot']}, {b['w']}x{b['h']})"
        if b["is_custom_shape"]:
            shape_cells = [[dx, b["h"] - 1 - dy] for dx, dy in b["cells"]]
            blocks.append([cx, cy, b["w"], b["h"], cls, short, full, shape_cells])
        else:
            blocks.append([cx, cy, b["w"], b["h"], cls, short, full])

    html = html_path.read_text(encoding="utf-8")
    fills_js = json.dumps(fills, ensure_ascii=False)
    blocks_js = json.dumps(blocks, ensure_ascii=False)
    pattern = re.compile(
        r"(current:\s*\{.*?fills:\s*)\[.*?\](\s*,\s*\n\s*blocks:\s*)\[.*?\](\s*\n\s*\})",
        re.S,
    )
    new_html, n = pattern.subn(
        lambda m: f"{m.group(1)}{fills_js}{m.group(2)}{blocks_js}{m.group(3)}",
        html,
        count=1,
    )
    if n != 1:
        raise RuntimeError(f"Could not locate 'current' fills/blocks in {html_path}")
    html_path.write_text(new_html, encoding="utf-8")


def main() -> int:
    parser = argparse.ArgumentParser(description="Read BALL x PIT save & exact building shapes.")
    parser.add_argument("--save", type=Path, default=DEFAULT_SAVE, help="Path to meta1.yankai")
    parser.add_argument("--dll", type=Path, default=DEFAULT_DLL, help="Path to Assembly-CSharp.dll")
    parser.add_argument("--data-dir", type=Path, help="Path to Unity Data directory")
    parser.add_argument("--json", type=Path, help="Optional output JSON path")
    parser.add_argument("--map", action="store_true", help="Print 40x30 ASCII town map")
    parser.add_argument("--buildings", action="store_true", help="List non-resource buildings with shapes")
    parser.add_argument("--filter", type=str, help="Filter buildings by name substring")
    parser.add_argument(
        "--sync-html",
        type=Path,
        nargs="?",
        const=Path(__file__).resolve().parent.parent / "layout-blueprint.html",
        help="Sync 'current' mode in layout-blueprint.html with exact shapes",
    )
    args = parser.parse_args()

    if not args.save.exists():
        print(f"Save file not found: {args.save}", file=sys.stderr)
        return 1

    data_dir = args.data_dir or args.dll.parent.parent
    enum_map = load_building_enum(args.dll)
    catalog = load_building_catalog(data_dir, enum_map)
    result = parse_save(args.save, enum_map, catalog)

    g = result["grid"]
    v = result["validation"]
    non_res = [b for b in result["buildings"] if not b["is_resource"]]
    res_objs = [b for b in result["buildings"] if b["is_resource"]]
    print(
        f"Grid: {g['cols']}x{g['rows']} "
        f"({g['chunks_x']}x{g['chunks_y']} chunks of {g['chunk_w']}x{g['chunk_h']}, "
        f"purchased: {g['purchased_chunks']}/{g['total_chunks']})"
    )
    print(
        f"Catalog: {len(catalog)} building definitions | "
        f"Placed: {len(non_res)} buildings + {len(res_objs)} resources = {len(result['buildings'])} total"
    )
    print(f"Validation: {len(v['overlaps'])} overlaps, {len(v['out_of_bounds'])} out-of-bounds")
    counts = Counter(b["name"] for b in result["buildings"])
    print("Top types:", ", ".join(f"{k}={v}" for k, v in counts.most_common(12)))

    if args.buildings or args.filter:
        items = non_res
        if args.filter:
            kw = args.filter.lower()
            items = [
                b for b in result["buildings"]
                if kw in b["name"].lower() or kw in b.get("display_name", "").lower()
            ]
        print(f"\nBuildings ({len(items)}):")
        for b in sorted(items, key=lambda x: (x["by"], x["bx"])):
            shape_str = "/".join(b["shape"])
            disp = b.get("display_name") or b["name"]
            label = disp if disp == b["name"] else f"{disp} [{b['name']}]"
            print(
                f"  {label:38s} pos=({b['bx']:2d},{b['by']:2d}) "
                f"size={b['w']}x{b['h']} rot={b['rot']} lv={b['lvl']} shape=[{shape_str}]"
            )

    if args.map:
        print("\nTown Map (y=29 top -> y=0 bottom; w=Wheat t=Tree s=Stone .=Empty):")
        print(render_ascii_map(result))

    if args.sync_html:
        sync_html_current(result, args.sync_html)
        print(f"Synced exact current layout to {args.sync_html}")

    if args.json:
        out = {
            **result,
            "catalog": {
                k: {**val, "shape": shape_to_rows(val["base_w"], val["base_h"], val["base_cells"])}
                for k, val in sorted(catalog.items())
            },
        }
        args.json.write_text(json.dumps(out, indent=2), encoding="utf-8")
        print(f"Wrote JSON to {args.json}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
