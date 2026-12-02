#!/usr/bin/env python3
"""Local source-built ordinary world generation and WLD reload with generated hooks.

Requires the developer's compiled SourceSetupWorldHookProbe. The script creates
a fresh, small disposable native world; no original source/binary/world data is
uploaded. All hook callbacks are local normal game API invocations, no client
packet or adversarial traffic.
"""

import argparse
import hashlib
import json
import os
import pathlib
import secrets
import socket
import subprocess
import sys
import tempfile
import time

sys.dont_write_bytecode = True
from SourceSetupLiveSmoke import stop, write


def wait_for_report(path, process, timeout):
    limit = time.monotonic() + timeout
    while time.monotonic() < limit:
        if process.poll() is not None:
            raise RuntimeError(f"Native server exited {process.returncode} before hook test result: {path}")
        if path.exists():
            return json.loads(path.read_text(encoding="utf-8"))
        time.sleep(0.2)
    raise TimeoutError(f"Timed out waiting for native hook report: {path}")


def run(probe, root, world, phase, seed, expected_removal, console_encoding):
    run_root = root / phase
    run_root.mkdir()
    result = run_root / "hooks.json"
    stdout = run_root / "server.stdout.log"
    stderr = run_root / "server.stderr.log"
    env = os.environ.copy()
    if expected_removal:
        env["SOURCE_HOOK_REMOVED_X"] = str(expected_removal[0])
        env["SOURCE_HOOK_REMOVED_Y"] = str(expected_removal[1])
    with socket.socket() as reservation:
        reservation.bind(("127.0.0.1", 0))
        port = reservation.getsockname()[1]
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    commands = [
        "dotnet", str(probe), "serve", str(result), phase,
        "-world", str(world), "-savedirectory", str(run_root / "data"),
        "-ip", "127.0.0.1", "-port", str(port), "-maxplayers", "4",
        "-password", secrets.token_hex(8), "-noupnp", "-nogns", "-lang", "1",
    ]
    if phase == "generate":
        commands += ["-autocreate", "1", "-worldname", "SourceHookFixture", "-seed", seed, "-difficulty", "0"]
    with stdout.open("wb") as output, stderr.open("wb") as error:
        server = subprocess.Popen(commands, cwd=run_root, stdin=subprocess.PIPE,
                                  stdout=output, stderr=error, env=env, creationflags=flags)
        try:
            report = wait_for_report(result, server, 300 if phase == "generate" else 90)
            if (not report["BehaviorChecksPassed"] or report["DirectAllocatedBytes"] != 0
                    or report["WaterOriginalCalls"] != report["StartupWaterCheck"]):
                raise RuntimeError("Generated wrapper behavior or allocation invariant failed")
            if phase == "generate" and (report["GenerationCalls"] != 1 or not report["GenerationSucceeded"]):
                raise RuntimeError("Native generation did not complete through the generated hook")
            if phase == "load" and not report["ReloadedRemovedTile"]:
                raise RuntimeError("Saved tile edit was not reloaded")
            write(server, "exit" if phase == "generate" else "exit-nosave", console_encoding)
            server.wait(timeout=60)
            if server.returncode != 0:
                raise RuntimeError(f"Native server exit {server.returncode}")
        finally:
            stop(server)
    stopped = pathlib.Path(str(result) + ".stopped")
    if not stopped.exists() or not json.loads(stopped.read_text(encoding="utf-8"))["Stopped"]:
        raise RuntimeError("Native lifecycle stopping hook was not reached")
    if (run_root / "client-crashlog.txt").exists() or b"Unhandled exception" in stderr.read_bytes():
        raise RuntimeError(f"Native source server crashed: {run_root}")
    print(json.dumps(report, separators=(",", ":")), flush=True)
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--probe", type=pathlib.Path, required=True)
    parser.add_argument("--output", type=pathlib.Path)
    parser.add_argument("--seed", default="31415926")
    parser.add_argument("--console-encoding", choices=("utf-8", "utf-16-le"),
                        default="utf-16-le" if os.name == "nt" else "utf-8")
    args = parser.parse_args()
    probe = args.probe.resolve(strict=True)
    root = args.output.resolve() if args.output else pathlib.Path(tempfile.mkdtemp(prefix="source-world-hooks-"))
    if args.output:
        root.mkdir(exist_ok=False)
    world = root / "fixture.wld"
    print(f"Local-only generation evidence: {root}", flush=True)
    generated = run(probe, root, world, "generate", args.seed, None, args.console_encoding)
    if not world.exists() or world.stat().st_size == 0:
        raise RuntimeError("Native generation/save did not produce WLD")
    saved = hashlib.sha256(world.read_bytes()).hexdigest()
    loaded = run(probe, root, world, "load", args.seed, (generated["RemovedX"], generated["RemovedY"]), args.console_encoding)
    if hashlib.sha256(world.read_bytes()).hexdigest() != saved:
        raise RuntimeError("No-save reload unexpectedly modified the disposable WLD")
    (root / "qualification.json").write_text(json.dumps(
        {"Generate": generated, "Load": loaded, "SavedWorldBytes": world.stat().st_size}, indent=2),
        encoding="utf-8")
    print("Source native generation, generated hooks, zero-allocation direct paths and WLD save/reload: PASS", flush=True)


if __name__ == "__main__":
    main()
