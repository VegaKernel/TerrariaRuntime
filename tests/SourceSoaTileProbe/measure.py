#!/usr/bin/env python3
"""Balanced real-WLD cache replay of concrete Flat/Paged and canonical SoA."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("probe", type=Path)
    parser.add_argument("--world", type=Path, nargs="+", required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    probe = args.probe.resolve(strict=True)
    output = args.output.resolve()
    output.mkdir(exist_ok=False, parents=True)
    reports = []
    orders = [
        ("flat", "paged", "soa", "soa", "paged", "flat"),
        ("paged", "soa", "flat", "flat", "soa", "paged"),
        ("soa", "flat", "paged", "paged", "flat", "soa"),
    ]
    keys = ("CellCount", "RawBefore", "RawAfter", "RawAfterComponents",
            "SnapshotBefore", "SnapshotAfter", "ScanChecksum", "ScatterChecksum")
    for world_index, world in enumerate(args.world):
        world = world.resolve(strict=True)
        image = world.with_suffix(".vworld")
        pinned = (digest(world), digest(image))
        parity = None
        for trial, mode in enumerate(orders[world_index % len(orders)]):
            path = output / f"{world_index}-{trial}-{mode}"
            path.mkdir()
            with (path / "stderr.log").open("wb") as error:
                result = subprocess.run(["dotnet", str(probe), mode, str(world)],
                                        stdout=subprocess.PIPE, stderr=error, check=True)
            (path / "stdout.json").write_bytes(result.stdout)
            data = json.loads(result.stdout)
            current = tuple(data[key] for key in keys)
            if parity is None:
                parity = current
            elif parity != current:
                raise RuntimeError(f"All-field/collision/snapshot parity failed: {path}")
            data.update(World=str(world), Trial=trial, InputWldSha256=pinned[0], InputCacheSha256=pinned[1])
            reports.append(data)
            (output / "results.json").write_text(json.dumps(reports, indent=2), encoding="utf-8")
            print(json.dumps(data), flush=True)
        if (digest(world), digest(image)) != pinned:
            raise RuntimeError(f"Source fixture modified: {world}")
    print("Concrete Flat/Paged/SoA real-data replay: exact field, snapshot and traversal parity PASS", flush=True)


if __name__ == "__main__":
    main()
