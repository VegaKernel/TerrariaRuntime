#!/usr/bin/env python3
"""Summarize pooled native update tails and CLR attribution from a traced ABBA run."""
import argparse
import csv
import json
import math
import pathlib


def quantile(values, p):
    ordered = sorted(values)
    if not ordered:
        raise ValueError("No measured ticks")
    return ordered[math.ceil(len(ordered) * p) - 1]


def analyze(root, warmup, modes=("split", "pair")):
    budget = 1000 / 60
    report = {}
    for mode in modes:
        samples = []
        paths = sorted(root.glob(f"*-{mode}/**/ticks.csv"))
        if len(paths) != 4:
            raise ValueError(f"Expected four world traces for {mode}, got {len(paths)}")
        for path in paths:
            with path.open(newline="") as file:
                rows = list(csv.DictReader(file))
            if any(int(row["tick"]) != i for i, row in enumerate(rows, 1)):
                raise ValueError(f"Non-consecutive tick trace: {path}")
            samples.extend({"world": str(path.relative_to(root)), "tick": int(row["tick"]),
                            **{key: float(row[key]) for key in ("busy_ms", "cadence_ms", "gc_pause_ms",
                                "thread_jit_ms", "process_jit_ms", "thread_jit_methods")}}
                           for row in rows if int(row["tick"]) > warmup)
        slow = [row for row in samples if row["busy_ms"] > budget]
        report[mode] = {"ticks": len(samples),
                        **{f"{key}_p{label}": quantile([row[key] for row in samples], percentile)
                           for key in ("busy_ms", "cadence_ms")
                           for label, percentile in ((50, .5), (95, .95), (99, .99), (999, .999), (100, 1))},
                        "over_budget": len(slow),
                        "over_budget_jit_majority_of_excess": sum(
                            row["thread_jit_ms"] >= (row["busy_ms"] - budget) / 2 for row in slow),
                        "over_budget_gc_pause_gt_1ms": sum(row["gc_pause_ms"] > 1 for row in slow),
                        # Attribution aid only; recompilation removal will not necessarily
                        # reproduce this distribution (tiering, scheduling and workload change).
                        "diagnostic_busy_minus_thread_jit_p999": quantile(
                            [max(0, row["busy_ms"] - row["thread_jit_ms"]) for row in samples], .999),
                        "worst_ticks": sorted(samples, key=lambda row: row["busy_ms"], reverse=True)[:8]}
    return report


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=pathlib.Path)
    parser.add_argument("--warmup", type=int, default=120, help="Discard initial updates per world")
    parser.add_argument("--compare-jit-warmup", action="store_true", help="Analyze the cold/prepared ABBA")
    args = parser.parse_args()
    print(json.dumps(analyze(args.root, args.warmup, ("cold", "prepared") if args.compare_jit_warmup else ("split", "pair")), indent=2))
