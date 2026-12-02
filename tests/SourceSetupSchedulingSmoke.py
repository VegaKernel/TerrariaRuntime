#!/usr/bin/env python3
"""Local-only real source-built dedicated loop ABBA using two ordinary test clients.

Supply a locally compiled scheduling probe, test world and tbot. The fixture
uses loopback and normal public chat; the optional bounded pause is injected
by the test's game-thread hook, not by client traffic. Keep all generated
worlds, assemblies and evidence outside version control.
"""

import argparse
import hashlib
import json
import os
import pathlib
import secrets
import shutil
import socket
import subprocess
import sys
import tempfile
import time

sys.dont_write_bytecode = True
from SourceSetupLiveSmoke import stop, wait_for, write


def wait_report(path, process, seconds=120):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"Server exited ({process.returncode}) before tick report {path}")
        if path.exists():
            return json.loads(path.read_text(encoding="utf-8"))
        time.sleep(0.1)
    raise TimeoutError(f"Missing native tick result {path}")


def run(probe, world_source, bot, root, mode, ticks, stall_ms):
    root.mkdir()
    world = root / "fixture.wld"
    shutil.copy2(world_source, world)
    result_path = root / "ticks.json"
    stdout = root / "server.stdout.log"
    stderr = root / "server.stderr.log"
    with socket.socket() as reservation:
        reservation.bind(("127.0.0.1", 0))
        port = reservation.getsockname()[1]
    password = secrets.token_hex(8)
    env = os.environ.copy()
    env["TERRARIARUNTIME_DEDICATED_TICK_PACING"] = mode
    # Same FastParallel setting for every pacing series, plus exercise the
    # actual WorldGenerator.HashWorld source call site after measurement.
    env["TERRARIARUNTIME_FASTPARALLEL_WAIT"] = "1"
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    args = [
        "dotnet", str(probe), "serve", str(result_path), str(ticks), str(stall_ms),
        "-world", str(world), "-savedirectory", str(root / "data"),
        "-ip", "127.0.0.1", "-port", str(port), "-maxplayers", "4",
        "-password", password, "-noupnp", "-nogns", "-lang", "1",
    ]
    peers, handles = [], []
    with stdout.open("wb") as output, stderr.open("wb") as error:
        server = subprocess.Popen(args, cwd=root, env=env, stdin=subprocess.PIPE,
                                  stdout=output, stderr=error, creationflags=flags)
        try:
            wait_for(stdout, "Server started", server)
            for index in range(2):
                name = f"SourceSchedule{index}"
                peer_dir = root / name
                peer_dir.mkdir()
                log = peer_dir / "client.log"
                handle = log.open("wb")
                handles.append(handle)
                peer = subprocess.Popen([str(bot), "-s", f"127.0.0.1:{port}",
                                         "-n", name, "-pass", password, "-h"],
                                        cwd=peer_dir, stdin=subprocess.PIPE,
                                        stdout=handle, stderr=subprocess.STDOUT,
                                        creationflags=flags)
                peers.append((peer, log))
                wait_for(log, "joined", peer)
                wait_for(stdout, f"{name} has joined.", server)
            for index in range(2):
                message = f"Source scheduling fixture peer {index}"
                write(peers[index][0], " " + message)
                wait_for(stdout, message, server)
                wait_for(peers[1 - index][1], message, peers[1 - index][0])

            result = wait_report(result_path, server)
            if (result["Pacing"] != (mode == "1") or not result["FastParallel"]
                    or not result["WorldHashVerified"]
                    or result["VerifiedActiveNativeTicks"] != ticks):
                raise RuntimeError("Incomplete source scheduling qualification")
            for peer, _ in peers:
                stop(peer, "quit")
            # Observe actual idle passes after the connected fixture leaves.
            time.sleep(2)
            write(server, "exit-nosave")
            server.wait(timeout=30)
            if server.returncode != 0:
                raise RuntimeError(f"Source server/probe exit code {server.returncode}")
        finally:
            for peer, _ in peers:
                stop(peer)
            for handle in handles:
                handle.close()
            stop(server)
    lifecycle = json.loads(pathlib.Path(str(result_path) + ".stopped").read_text(encoding="utf-8"))
    if lifecycle["Ready"] != 1 or lifecycle["Stopping"] != 1 or lifecycle["IdleTicksAfter"] <= 0:
        raise RuntimeError("Source ready/active/idle/stopping transitions were not verified")
    if (root / "client-crashlog.txt").exists():
        raise RuntimeError(f"Unexpected source server crash report in {root}")
    return {"Trial": root.name, **result, **lifecycle}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--probe", type=pathlib.Path, required=True)
    parser.add_argument("--world", type=pathlib.Path, required=True)
    parser.add_argument("--bot", type=pathlib.Path, required=True)
    parser.add_argument("--output", type=pathlib.Path,
                        help="New local directory; must not already exist.")
    parser.add_argument("--ticks", type=int, default=600, choices=range(120, 3601),
                        metavar="[120-3600]")
    parser.add_argument("--stall-ms", type=int, default=200, choices=range(0, 501),
                        metavar="[0-500]")
    args = parser.parse_args()
    probe, world, bot = (p.resolve(strict=True) for p in (args.probe, args.world, args.bot))
    root = args.output.resolve() if args.output else pathlib.Path(tempfile.mkdtemp(prefix="source-ticks-"))
    if args.output:
        root.mkdir(exist_ok=False)
    initial = hashlib.sha256(world.read_bytes()).hexdigest()
    reports = []
    print(f"Local-only source scheduling evidence: {root}", flush=True)
    for index, mode in enumerate(("0", "1", "1", "0")):
        label = "native" if mode == "0" else "paced"
        result = run(probe, world, bot, root / f"{index}-{label}", mode, args.ticks, args.stall_ms)
        reports.append(result)
        print(json.dumps(result, separators=(",", ":")), flush=True)
    if hashlib.sha256(world.read_bytes()).hexdigest() != initial:
        raise RuntimeError("Original test world changed")
    (root / "abba.json").write_text(json.dumps(reports, indent=2), encoding="utf-8")
    print("Source candidate real dedicated scheduling ABBA: PASS", flush=True)


if __name__ == "__main__":
    main()
