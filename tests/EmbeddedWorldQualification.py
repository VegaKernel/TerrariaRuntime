#!/usr/bin/env python3
"""Local, offline native-world ALC qualification and A/B process comparison."""
import argparse
import hashlib
import json
import pathlib
import statistics
import subprocess
import time


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def start(host, worker, fixture, root, mode, players, ticks, gate="-", extra=None):
    root.mkdir()
    # The native host will create its own output tree; logs/cwd are isolated too.
    command = ["dotnet", str(host), str(worker), str(fixture), str(root / "data"),
               mode, str(players), str(ticks), str(gate)]
    if extra:
        command.append(extra)
    log = (root / "console.log").open("wb")
    try:
        process = subprocess.Popen(command, cwd=root, stdout=log, stderr=subprocess.STDOUT)
    finally:
        log.close()
    return process


def results(processes, roots, timeout=240):
    deadline = time.monotonic() + timeout
    try:
        for process, root in zip(processes, roots):
            code = process.wait(timeout=max(1, deadline - time.monotonic()))
            if code != 0:
                raise RuntimeError(f"Native probe exited {code}. See {root / 'console.log'}")
        return [json.loads((root / "data/result.json").read_text()) for root in roots]
    finally:
        # These are exclusively disposable local test subprocesses, not live servers.
        for process in processes:
            if process.poll() is None:
                process.kill()
                process.wait()


def trial(host, worker, fixture, root, mode, players, ticks):
    root.mkdir()
    if mode == "pair":
        run = root / "pair"
        report = results([start(host, worker, fixture, run, "pair", players, ticks)], [run])
    else:
        gate = root / "go"
        roots = [root / "A", root / "B"]
        processes = []
        try:
            for name, run in zip(("A", "B"), roots):
                processes.append(start(host, worker, fixture, run, name, players, ticks, gate))
            deadline = time.monotonic() + 180
            while not all((run / "data/ready.json").exists() for run in roots):
                if any(p.poll() is not None for p in processes) or time.monotonic() > deadline:
                    raise RuntimeError(f"Two-process start failed. See {root}")
                time.sleep(.025)
            gate.touch()
            report = results(processes, roots)
        finally:
            for p in processes:
                if p.poll() is None:
                    p.kill()
                    p.wait()
    worlds = [world for process in report for world in process["Worlds"]]
    if len(worlds) != 2 or any(world["NativeUpdates"] != ticks + 120 for world in worlds):
        raise RuntimeError("Native tick count is not comparable")
    pids = {world["Initial"]["ProcessId"] for world in worlds}
    if len(pids) != (1 if mode == "pair" else 2):
        raise RuntimeError("Unexpected native process topology")
    return {"Mode": mode, "CpuMs": sum(r["CpuMs"] for r in report),
            "ReadyPrivateMiB": sum(r["ReadyPrivateBytes"] for r in report) / 1048576,
            "SumProcessPeakPrivateMiB": sum(r["PeakPrivateBytes"] for r in report) / 1048576,
            "Tps": statistics.mean(ticks * 1000 / w["WallMs"] for w in worlds),
            "P99Ms": statistics.mean(w["P99Ms"] for w in worlds),
            "OverBudget": sum(w["OverBudget"] for w in worlds), "Worlds": worlds}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--host", type=pathlib.Path, required=True)
    parser.add_argument("--worker", type=pathlib.Path, required=True)
    parser.add_argument("--world", type=pathlib.Path, required=True)
    parser.add_argument("--output", type=pathlib.Path, required=True)
    parser.add_argument("--players", type=int, default=255)
    parser.add_argument("--ticks", type=int, default=600)
    parser.add_argument("--lifecycle-only", action="store_true")
    args = parser.parse_args()
    host, worker, fixture, root = (p.resolve() for p in (args.host, args.worker, args.world, args.output))
    for p in (host, worker, fixture):
        if not p.is_file():
            parser.error(f"Missing {p}")
    original = digest(fixture)
    root.mkdir(parents=True)
    lifecycle = root / "lifecycle"
    report = results([start(host, worker, fixture, lifecycle, "pair", 4, 600, extra="stagger")], [lifecycle])[0]
    if not report["StaggerVerified"] or not report["FirstUnloadedWhileSurvivorRunning"] or not all(report["Unloaded"]):
        raise RuntimeError("Stopping and collecting the first world while the second advances failed")
    # Re-open both different saved WLD copies in fresh native contexts.
    for name in ("A", "B"):
        saved = lifecycle / "data" / name / "fixture.wld"
        run = root / f"reload-{name}"
        reload = results([start(host, worker, saved, run, name, 4, 120, extra="reload")], [run])[0]
        if not reload["ReloadVerified"]:
            raise RuntimeError("Independent native WLD reload failed")
    print("Native two-context lifecycle, independent save/reload and unload: PASS", flush=True)
    rows = []
    if not args.lifecycle_only:
        for i, mode in enumerate(("split", "pair", "pair", "split"), 1):
            record = trial(host, worker, fixture, root / f"{i}-{mode}", mode, args.players, args.ticks)
            rows.append(record)
            print(json.dumps({k: v for k, v in record.items() if k != "Worlds"}), flush=True)
    if digest(fixture) != original:
        raise RuntimeError("Original fixture was modified")
    (root / "summary.json").write_text(json.dumps(rows, indent=2))


if __name__ == "__main__":
    main()
