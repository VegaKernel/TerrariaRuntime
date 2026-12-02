#!/usr/bin/env python3
"""Compare native Flat/SoA using the same value-based collision and simulation fixture."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))
from SourceSetupNativeSimulation import run


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--flat", required=True, type=Path)
    parser.add_argument("--soa", required=True, type=Path)
    parser.add_argument("--flat-hook", required=True, type=Path)
    parser.add_argument("--soa-hook", required=True, type=Path)
    parser.add_argument("--world", required=True, type=Path)
    parser.add_argument("--expected-ready-hash", required=True)
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--ticks", type=int, default=600, choices=range(120, 3601))
    parser.add_argument("--strict-native-counts", action="store_true", help="Also require equal native emergent projectile/item counts.")
    args = parser.parse_args()
    for name in ("flat", "soa", "flat_hook", "soa_hook", "world"):
        setattr(args, name, getattr(args, name).resolve(strict=True))
    args.output.mkdir(exist_ok=False, parents=True)
    initial = hashlib.sha256(args.world.read_bytes()).hexdigest()
    reports = []
    hooks_before = os.environ.get("DOTNET_STARTUP_HOOKS")
    mode_before = os.environ.get("SOURCE_PROVIDER_MODE")
    try:
        for index, mode in enumerate(("flat", "soa", "soa", "flat")):
            probe = getattr(args, mode)
            hook = getattr(args, mode + "_hook")
            os.environ["DOTNET_STARTUP_HOOKS"] = str(hook)
            os.environ["SOURCE_PROVIDER_MODE"] = "flat"
            directory = args.output / f"{index}-{mode}"
            run(probe, args.world, directory, args.ticks, None, 15)
            text = (directory / "server.stdout.log").read_text(encoding="utf-8", errors="replace")
            if "SOA_DIAGNOSTIC_UNPORTED_DETACHED_TILE" in text:
                raise RuntimeError(f"Reached unresolved detached native path: {directory}")
            marker = (r"source-provider:sha256:([0-9A-F]+)" if mode == "flat" else
                      r"source-soa:ready:\d+:\d+:0:([0-9A-F]+):")
            ready = re.search(marker, text)
            if not ready or ready.group(1) != args.expected_ready_hash:
                raise RuntimeError(f"Native complete ready-state field parity failed: {directory}")
            result = json.loads((directory / "native.json").read_text(encoding="utf-8"))
            result.update(Mode=mode, ReadyTileSha256=ready.group(1), Trial=index)
            reports.append(result)
            (args.output / "results.json").write_text(json.dumps(reports, indent=2), encoding="utf-8")
        if hashlib.sha256(args.world.read_bytes()).hexdigest() != initial:
            raise RuntimeError("Original WLD changed")
        expected = ("Players", "VerifiedNativeTicks", "MovementUpdates", "Hits", "Damage", "Messages",
                    "CollisionDigest", "ReadyTileSha256")
        if len(set(tuple(r[k] for k in expected) for r in reports)) != 1:
            raise RuntimeError("Native collision or deterministic workload parity failed")
        # The original seeded NativeTrial records conditional replenishment of
        # active native entities, not a constant injected count. Preserve and
        # report the variation rather than presenting it as exact trace parity.
        counts = {k: [r[k] for r in reports] for k in ("ProjectileSpawns", "ItemSpawns",
                  "MeanActiveProjectiles", "MeanActiveItems", "MeanActiveNpcs", "Sends", "OutputBytes")}
        strict = all(len(set(counts[k])) == 1 for k in ("ProjectileSpawns", "ItemSpawns"))
        summary = dict(DeterministicWorkloadParity=True, StrictEntityCountParity=strict,
                       NativeCounts=counts)
        (args.output / "parity.json").write_text(json.dumps(summary, indent=2), encoding="utf-8")
        print(json.dumps(summary))
        if args.strict_native_counts and not strict:
            raise RuntimeError("Strict native entity count parity failed; inspect conditional native workload")
        print("Native value-fixture Flat/SoA 255-slot simulation: deterministic workload parity PASS")
    finally:
        for key, old in (("DOTNET_STARTUP_HOOKS", hooks_before), ("SOURCE_PROVIDER_MODE", mode_before)):
            if old is None:
                os.environ.pop(key, None)
            else:
                os.environ[key] = old


if __name__ == "__main__":
    main()
