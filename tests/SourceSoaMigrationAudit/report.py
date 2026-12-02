#!/usr/bin/env python3
"""Summarize local Roslyn inventory and intentionally incomplete SoA compile log."""
import argparse
from collections import Counter, defaultdict
import json
from pathlib import Path
import re


def diagnostics(path, prefix):
    severity = "warning" if prefix == "TRSOA" else "error"
    pattern = re.compile(r"^(.*?\.cs)\((\d+),(\d+)\):\s+" + severity + r"\s+(" + prefix +
                         r"\d+):\s+(.*?)\s+\[")
    # PowerShell redirected native output can be UTF-16; dotnet and MSBuild
    # themselves may use UTF-8. Respect BOM without guessing source contents.
    data = path.read_bytes()
    encoding = "utf-16" if data[:2] in (b"\xff\xfe", b"\xfe\xff") else "utf-8-sig"
    entries = set()
    for line in data.decode(encoding, errors="replace").splitlines():
        match = pattern.match(line)
        if match:
            entries.add(match.groups())
    return sorted(entries)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("inventory", type=Path)
    parser.add_argument("compile", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    inventory = diagnostics(args.inventory, "TRSOA")
    errors = diagnostics(args.compile, "CS")
    if not inventory or not errors:
        raise RuntimeError("Expected baseline inventory and deliberately failing migration compile logs")
    report = {
        "InventoryCounts": dict(Counter(code for _, _, _, code, _ in inventory)),
        "InventoryCategories": dict(Counter(f"{code}:{message}" for _, _, _, code, message in inventory)),
        "CompilerErrors": dict(Counter(code for _, _, _, code, _ in errors)),
        "CompilerFiles": dict(Counter(Path(path).name for path, *_ in errors)),
        "Inventory": [dict(File=path, Line=int(line), Column=int(col), Code=code, Category=message)
                      for path, line, col, code, message in inventory],
        "Diagnostics": [dict(File=path, Line=int(line), Column=int(col), Code=code, Message=message)
                        for path, line, col, code, message in errors],
    }
    args.output.write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(json.dumps({k: report[k] for k in ("InventoryCounts", "InventoryCategories", "CompilerErrors",
                                           "CompilerFiles")}, indent=2))


if __name__ == "__main__":
    main()
