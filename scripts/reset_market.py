#!/usr/bin/env python3
"""Reset Market inflation counters (MarketResources) in BALL x PIT save file."""

import argparse
import shutil
import struct
import sys
from pathlib import Path

from read_save import DEFAULT_DLL, DEFAULT_SAVE, load_building_catalog, load_building_enum, parse_save

RESOURCE_NAMES = ("Gold", "Wheat", "Wood", "Stone", "Gem")
MARKER = b"\x01\x01\x0f\x00\x00\x00" + "MarketResources".encode("utf-16-le")


def find_market_array_offset(data: bytes) -> int:
    """Locate the 5x int32 MarketResources payload offset in meta1.yankai."""
    pos = data.find(MARKER)
    if pos == -1:
        raise ValueError("MarketResources marker not found in save file")
    # Layout: marker + 0x30 (1B) + type_id (4B) + ref_id (4B) + 0x08 (1B) + len (4B) + esz (4B)
    arr_hdr = pos + len(MARKER) + 1 + 4 + 4
    if data[arr_hdr] != 0x08:
        raise ValueError(f"Expected PrimitiveArray tag 0x08, got {data[arr_hdr]:#x}")
    ln, esz = struct.unpack_from("<II", data, arr_hdr + 1)
    if (ln, esz) != (5, 4):
        raise ValueError(f"Expected 5x int32 array, got ({ln}, {esz})")
    return arr_hdr + 9


def format_resources(vals: tuple[int, ...]) -> str:
    return ", ".join(f"{name}={val}" for name, val in zip(RESOURCE_NAMES, vals))


def main() -> int:
    parser = argparse.ArgumentParser(description="Reset Market inflation in BALL x PIT save.")
    parser.add_argument("--save", type=Path, default=DEFAULT_SAVE, help="Path to meta1.yankai")
    parser.add_argument("--dll", type=Path, default=DEFAULT_DLL, help="Path to Assembly-CSharp.dll")
    parser.add_argument("--dry-run", action="store_true", help="Inspect without modifying the save file")
    args = parser.parse_args()

    if not args.save.exists():
        print(f"Save file not found: {args.save}", file=sys.stderr)
        return 1

    data = bytearray(args.save.read_bytes())
    data_off = find_market_array_offset(data)
    before = struct.unpack_from("<5i", data, data_off)
    print(f"Before: {format_resources(before)}")

    if args.dry_run:
        print("Dry-run mode: no changes written.")
        return 0

    backup_path = args.save.with_suffix(args.save.suffix + ".bak")
    shutil.copy2(args.save, backup_path)
    print(f"Backup saved to: {backup_path}")

    struct.pack_into("<5i", data, data_off, 0, 0, 0, 0, 0)
    args.save.write_bytes(bytes(data))

    after = struct.unpack_from("<5i", args.save.read_bytes(), data_off)
    print(f"After:  {format_resources(after)}")

    enum_map = load_building_enum(args.dll) if args.dll.exists() else {}
    data_dir = args.dll.parent.parent if args.dll.exists() else None
    catalog = load_building_catalog(data_dir, enum_map) if data_dir and data_dir.exists() else {}
    parsed = parse_save(args.save, enum_map, catalog)
    g = parsed["grid"]
    print(f"Verified save integrity: {g['cols']}x{g['rows']} grid, {len(parsed['buildings'])} buildings")
    return 0


if __name__ == "__main__":
    sys.exit(main())
