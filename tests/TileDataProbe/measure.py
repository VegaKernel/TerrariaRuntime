"""Compare two release probe directories containing the 14- and 16-byte engine builds."""
import argparse
import csv
import json
from pathlib import Path
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("probe14", type=Path)
parser.add_argument("probe16", type=Path)
parser.add_argument("csv", type=Path)
args = parser.parse_args()
def executable(path):
    path = path.resolve()
    return path / "TileDataProbe.dll" if path.is_dir() else path

probes = {14: executable(args.probe14), 16: executable(args.probe16)}
with args.csv.open("x", newline="", encoding="utf-8") as output:
    writer = None
    for size in ["small", "medium", "large"]:
        checksum = None
        comparisons = [
            (("flat", 14), ("flat", 16)),
            (("paged", 14), ("paged", 16)),
            (("flat", 14), ("paged", 14)),
        ]
        for a, b in comparisons:
            for order, (layout, stride) in enumerate([a, b, b, a], start=1):
                result = subprocess.run(["dotnet", str(probes[stride]), layout, size],
                                        check=True, capture_output=True, text=True)
                row = json.loads(result.stdout)
                if row["stride"] != stride or row["allocated"] != 0 or row["mutateAllocated"] != 0:
                    raise ValueError(f"Unexpected layout or scan allocation: {row}")
                if checksum is not None and row["checksum"] != checksum:
                    raise ValueError(f"World checksum changed: {row}")
                checksum = row["checksum"]
                row.update(comparison=f"{a[0]}{a[1]}-{b[0]}{b[1]}", order=order)
                if writer is None:
                    writer = csv.DictWriter(output, fieldnames=list(row))
                    writer.writeheader()
                writer.writerow(row)
                output.flush()

