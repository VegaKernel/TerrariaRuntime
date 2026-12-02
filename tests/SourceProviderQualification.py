#!/usr/bin/env python3
"""Local concrete reference provider qualification: generation and same-WLD ABBA."""
import argparse
import hashlib
import json
import os
import pathlib
import re
import secrets
import shutil
import socket
import subprocess
import time

from SourceSetupLiveSmoke import stop, wait_for, write


def hash_file(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def run(args, root, mode, world_source=None, size=None, players=0):
    root.mkdir()
    world = root / "fixture.wld"
    if world_source:
        shutil.copy2(world_source, world)
    stdout, stderr = root / "stdout.log", root / "stderr.log"
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
    password = secrets.token_hex(8)
    env = os.environ.copy()
    env.update(DOTNET_STARTUP_HOOKS=os.pathsep.join([str(args.provider), str(args.metrics)]),
               SOURCE_PROVIDER_MODE=mode, SOURCE_PROVIDER_PLAYERS=str(players),
               TERRARIARUNTIME_EXPERIMENTAL_RLE_SPAN="0",
               TERRARIARUNTIME_DEDICATED_TICK_PACING="1",
               TERRARIARUNTIME_FASTPARALLEL_WAIT="0")
    command = ["dotnet", str(args.assembly), "-world", str(world), "-savedirectory",
               str(root / "data"), "-ip", "127.0.0.1", "-port", str(port), "-maxplayers",
               str(max(4, players)), "-password", password, "-noupnp", "-nogns", "-lang", "1"]
    if size:
        command += ["-autocreate", str(size), "-seed", "4123917", "-worldname", "ProviderQualification"]
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    peers, handles = [], []
    started = time.monotonic()
    with stdout.open("wb") as output, stderr.open("wb") as error:
        server = subprocess.Popen(command, cwd=root, env=env, stdin=subprocess.PIPE, stdout=output,
                                  stderr=error, creationflags=flags)
        try:
            wait_for(stdout, "source-provider:private-bytes:", server, seconds=600)
            ready_time = time.monotonic() - started
            if players:
                for index in range(players):
                    name = f"ProviderPlayer{index}"
                    peer_dir = root / name
                    peer_dir.mkdir()
                    log = peer_dir / "client.log"
                    handle = log.open("wb")
                    handles.append(handle)
                    peer = subprocess.Popen([str(args.bot), "-s", f"127.0.0.1:{port}", "-n", name,
                                             "-pass", password, "-h"], cwd=peer_dir, stdin=subprocess.PIPE,
                                            stdout=handle, stderr=subprocess.STDOUT, creationflags=flags)
                    peers.append((peer, log))
                    wait_for(log, "joined", peer)
                    wait_for(stdout, f"{name} has joined.", server)
                for i, (peer, _) in enumerate(peers):
                    message = f"Provider qualification hello {i}"
                    write(peer, " " + message)
                    wait_for(stdout, message, server)
                    wait_for(peers[(i + 1) % players][1], message, peers[(i + 1) % players][0])
                # Ordinary low-frequency public chat during real connected
                # simulation; no stress traffic or special client protocol.
                for sample in range(5):
                    time.sleep(1.5)
                    i = sample % players
                    message = f"Provider qualification sample {sample}"
                    write(peers[i][0], " " + message)
                    wait_for(stdout, message, server)
                    wait_for(peers[(i + 1) % players][1], message, peers[(i + 1) % players][0])
                wait_for(stdout, "source-provider-ticks:", server, seconds=90)
                for peer, _ in peers:
                    stop(peer, "quit")
            write(server, "exit-nosave")
            server.wait(timeout=90)
            if server.returncode != 0:
                raise RuntimeError(f"{root}: unexpected exit {server.returncode}")
        finally:
            for peer, _ in peers:
                stop(peer)
            for handle in handles:
                handle.close()
            stop(server)
    log = stdout.read_text(encoding="utf-8", errors="replace")
    if not world.is_file() or (root / "client-crashlog.txt").exists() or             "Unhandled exception" in stderr.read_text(encoding="utf-8", errors="replace"):
        raise RuntimeError(f"Invalid completed world run: {root}")
    result = dict(Mode=mode, Size=size, World=str(world), ReadySeconds=ready_time,
                  WldBytes=world.stat().st_size, WldSha256=hash_file(world),
                  TileSha256=re.search(r"source-provider:sha256:([0-9A-F]+)", log).group(1),
                  ReadyPrivateBytes=int(re.search(r"source-provider:private-bytes:(\d+)", log).group(1)),
                  Stages=[json.loads(s) for s in re.findall(r"source-provider-metric:(\{[^\n]+\})", log)])
    ticks = re.findall(r"source-provider-ticks:(\{[^\n]+\})", log)
    if players:
        if len(ticks) != 1:
            raise RuntimeError(f"Missing gameplay measurement: {root}")
        result["Gameplay"] = json.loads(ticks[0])
    if size and not any(s["Stage"] == "generation" for s in result["Stages"]):
        raise RuntimeError("Generation was not observed")
    print(json.dumps(result), flush=True)
    return result


def verify_replays(replays, world, original, players):
    # Ordinary player disconnect may trigger a native save in the disposable
    # copy even before exit-nosave. Only read-only replay requires it unchanged.
    if len(replays) != 4 or len(set(r["TileSha256"] for r in replays)) != 1 or hash_file(world) != original or \
            (not players and any(r["WldSha256"] != original for r in replays)):
        raise RuntimeError(f"Same-WLD parity or source preservation failed: {world}")
    if players and any(r.get("Gameplay", {}).get("Players") != players or
                       r["Gameplay"]["Ticks"] != 600 for r in replays):
        raise RuntimeError("Incomplete real connected native tick samples")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--assembly", required=True, type=pathlib.Path)
    parser.add_argument("--provider", required=True, type=pathlib.Path)
    parser.add_argument("--metrics", required=True, type=pathlib.Path)
    parser.add_argument("--output", required=True, type=pathlib.Path)
    parser.add_argument("--generate", action="store_true")
    parser.add_argument("--world", nargs="+", type=pathlib.Path)
    parser.add_argument("--bot", type=pathlib.Path)
    parser.add_argument("--players", type=int, default=0, choices=(0, 2, 4))
    args = parser.parse_args()
    for name in ("assembly", "provider", "metrics", "bot"):
        path = getattr(args, name)
        if path:
            setattr(args, name, path.resolve(strict=True))
    if args.players and not args.bot:
        parser.error("--players requires --bot")
    if not args.generate and not args.world:
        parser.error("choose --generate and/or --world")
    args.output = args.output.resolve()
    args.output.mkdir(exist_ok=False, parents=True)
    reports = []
    if args.generate:
        for size in (1, 2, 3):
            # Alternate order to reduce systematic first-run bias.
            for mode in ("flat", "paged") if size != 2 else ("paged", "flat"):
                reports.append(run(args, args.output / f"generate-{size}-{mode}", mode, size=size))
                (args.output / "results.json").write_text(json.dumps(reports, indent=2), encoding="utf-8")
            if len(set(r["TileSha256"] for r in reports[-2:])) != 1:
                raise RuntimeError(f"Generated native tile parity failed at size {size}")
    for index, world in enumerate(args.world or []):
        world = world.resolve(strict=True)
        original = hash_file(world)
        for i, mode in enumerate(("flat", "paged", "paged", "flat")):
            reports.append(run(args, args.output / f"replay-{index}-{i}-{mode}", mode, world,
                               players=args.players))
            (args.output / "results.json").write_text(json.dumps(reports, indent=2), encoding="utf-8")
        verify_replays(reports[-4:], world, original, args.players)
    print("Concrete native provider qualification: PASS", flush=True)


if __name__ == "__main__":
    main()
