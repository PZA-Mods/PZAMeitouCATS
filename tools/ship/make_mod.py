#!/usr/bin/env python3
# PZA's CATS for Meitou: writes PZACats.mod, the empty data mod beside the code mod. Author: PZA. Licence: GPLv3 or later.
# Meitou's data loader reads every .mod named in mods.cfg; a 0-byte file fails ("The file is shorter than its file type", the user's game
# 2026-11-20: "PZACats is continuously failing to load"). This writes the smallest valid file, the same layout as PZA's other Meitou mods:
# int32 file type 16, int32 version 1, string author, string description, string dependencies, string references, int32 0, int32 records 0
# (strings are an int32 byte length and the bytes). Holds no records.
#   python -I tools/ship/make_mod.py <out file>
import struct
import sys

DESCRIPTION = ("PZA's CATS for Meitou (code mod pza.cats): called shots with honest odds, a Focus budget and cinematic shots. "
               "Holds no records. GPLv3.")


def text(s: str) -> bytes:
    b = s.encode("utf-8")
    return struct.pack("<i", len(b)) + b


def build() -> bytes:
    return (struct.pack("<ii", 16, 1) + text("PZA") + text(DESCRIPTION) + text("") + text("")
            + struct.pack("<ii", 0, 0))


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit("usage: make_mod.py <out file>")
    data = build()
    with open(sys.argv[1], "wb") as f:
        f.write(data)
    print(f"{sys.argv[1]}: {len(data)} bytes")
