"""Subset extracted fonts for the Japanese client's existing font bundles."""

import argparse
import gzip
import hashlib
import json
import struct
from pathlib import Path

from fontTools import subset
from fontTools.ttLib import TTFont


def table_characters(path):
    with gzip.open(path, "rb") as tables:
        magic, version, count = struct.unpack("<4sII", tables.read(12))
        if magic != b"JCTP" or version != 1:
            raise ValueError("Unsupported portable language table format")
        for _ in range(count):
            tables.read(8)  # Upstream string hash.
            length = 0
            for shift in range(0, 35, 7):
                (value,) = tables.read(1)
                length |= (value & 127) << shift
                if value < 128:
                    break
            else:
                raise ValueError("Invalid language table string size")
            yield from tables.read(length).decode("utf-8")


def fit_fonts(pack):
    meta_path = pack / "pack_meta.json"
    meta = json.loads(meta_path.read_text(encoding="utf-8"))
    if meta["SourceRegion"] != "CN":
        raise ValueError("Expected a mainland Chinese language pack")

    characters = set(table_characters(pack / "chs_tables.bin.gz"))
    static = json.loads((pack / "static_text.json").read_text(encoding="utf-8"))
    for value in static.values():
        characters.update(value)
    for name in ("builtin_lang.csv", "updatable_builtin_lang.csv"):
        characters.update((pack / name).read_text(encoding="utf-8-sig"))
    required = set(map(ord, characters))
    # Keep ASCII, the Japanese phonetic scripts, and fullwidth punctuation.
    required.update(range(0x20, 0x7F))
    required.update(range(0x3000, 0x3100))
    required.update(range(0xFF00, 0xFFF0))

    for name in ("fonts/a00.otf", "fonts/b00.otf", "fonts/c00.ttf"):
        path = pack / name
        before = path.stat().st_size
        with TTFont(path, recalcTimestamp=False) as font:
            retained = required.intersection(font.getBestCmap())
            options = subset.Options()
            options.desubroutinize = False
            subsetter = subset.Subsetter(options=options)
            subsetter.populate(unicodes=retained)
            subsetter.subset(font)
            output = path.with_suffix(path.suffix + ".subset")
            font.save(output)
        with TTFont(output) as font:
            if not retained.issubset(font.getBestCmap()):
                raise ValueError(f"{name} lost mapped characters during subsetting")
        output.replace(path)
        meta["FileSha256"][name] = hashlib.sha256(path.read_bytes()).hexdigest()
        print(f"{name}: {before:,} -> {path.stat().st_size:,} bytes, {len(retained):,} characters")

    meta_path.write_text(json.dumps(meta, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("pack", type=Path)
    fit_fonts(parser.parse_args().pack)
