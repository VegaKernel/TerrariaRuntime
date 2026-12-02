#!/usr/bin/env python3
"""Local-only TCP/world smoke for an experimental source-built Terraria candidate.

The world and (optional) tbot executable are supplied by the developer. Never
commit or upload the temporary run directory or any original game assets.
"""

import argparse
import hashlib
import os
import pathlib
import secrets
import shutil
import socket
import subprocess
import tempfile
import time


def wait_for(path, text, process, seconds=45):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"Process exited ({process.returncode}) before {text!r}: {path}")
        if path.exists() and text.encode("utf-8") in path.read_bytes():
            return
        time.sleep(0.2)
    raise RuntimeError(f"Timed out waiting for {text!r}: {path}")


def write(process, command, encoding="utf-8"):
    process.stdin.write((command + "\n").encode(encoding))
    process.stdin.flush()


def stop(process, command=None):
    if process is None or process.poll() is not None:
        return
    if command is not None:
        try:
            write(process, command)
            process.wait(timeout=8)
            return
        except (OSError, subprocess.TimeoutExpired):
            pass
    process.terminate()
    try:
        process.wait(timeout=8)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait(timeout=8)


def run(candidate, world, root, bot_path, phase, host_probe=None, console_encoding="utf-8"):
    server_root = root / "server"
    stdout = server_root / f"server-{phase}.stdout.log"
    stderr = server_root / f"server-{phase}.stderr.log"
    with socket.socket() as reservation:
        reservation.bind(("127.0.0.1", 0))
        port = reservation.getsockname()[1]
    password = secrets.token_hex(8)
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    commands = [
        "dotnet", str(candidate), "-world", str(world), "-savedirectory", str(server_root / "data"),
        "-ip", "127.0.0.1", "-port", str(port), "-maxplayers", "4",
        "-password", password, "-noupnp", "-nogns", "-lang", "1",
    ]
    peers = []
    handles = []
    environment = os.environ.copy()
    if host_probe is not None:
        environment["DOTNET_STARTUP_HOOKS"] = str(host_probe)
    with stdout.open("wb") as output, stderr.open("wb") as error:
        server = subprocess.Popen(commands, cwd=server_root, stdin=subprocess.PIPE,
                                  stdout=output, stderr=error, creationflags=flags, env=environment)
        try:
            wait_for(stdout, "Server started", server)
            print(f"{phase}: server ready on loopback:{port}", flush=True)
            if host_probe is not None:
                write(server, "source-host-probe", console_encoding)
                wait_for(stdout, "source-host:console-cancelled", server)
            if bot_path is not None:
                for index in range(2):
                    name = f"SourceFixture{index}"
                    peer_dir = root / name
                    peer_dir.mkdir()
                    log = peer_dir / "client.log"
                    handle = log.open("wb")
                    handles.append(handle)
                    peer = subprocess.Popen(
                        [str(bot_path), "-s", f"127.0.0.1:{port}", "-n", name, "-pass", password, "-h"],
                        cwd=peer_dir, stdin=subprocess.PIPE, stdout=handle,
                        stderr=subprocess.STDOUT, creationflags=flags)
                    peers.append((peer, log))
                    wait_for(log, "joined", peer)
                    wait_for(stdout, f"{name} has joined.", server)
                # A leading space is the existing tbot console syntax for normal
                # public chat. Verify both receivers, not only sender echo.
                for index in range(2):
                    text = f"SourceCandidate peer {index} normal chat"
                    write(peers[index][0], " " + text)
                    wait_for(stdout, text, server)
                    wait_for(peers[1 - index][1], text, peers[1 - index][0])
                print("Two independent ordinary TCP clients exchanged public chat.", flush=True)
                for peer, _ in peers:
                    stop(peer, "quit")
                if host_probe is not None:
                    for slot in range(2):
                        wait_for(stdout, f"source-host:closed:{slot}", server)
                        markers = ["activated", "uuid-before", "uuid-after", "world-data",
                                   "world-entry", "closing", "closed"]
                        lines = stdout.read_text(encoding="utf-8", errors="replace").splitlines()
                        positions = [lines.index(f"source-host:{marker}:{slot}") for marker in markers]
                        if positions != sorted(positions):
                            raise RuntimeError(f"Incorrect session lifecycle order in slot {slot}")
                        if any(lines.count(f"source-host:{marker}:{slot}") != 1 for marker in markers):
                            raise RuntimeError(f"Duplicate session lifecycle event in slot {slot}")
                        send_before = lines.index(f"source-host:send-before:{slot}")
                        send_after = lines.index(f"source-host:send-after:{slot}")
                        generated = lines.index(f"source-host:generated-send:{slot}")
                        if not generated < send_before < send_after or lines.count(f"source-host:announce:{slot}") != 2:
                            raise RuntimeError(f"Incorrect send or join/leave announcement sequence in slot {slot}")
                    for marker in ("listener", "admission", "packet-pass", "receive", "frame-budget", "tile-writer",
                                   "packet-writer", "send-readonly", "send-borrowed", "generated-owned"):
                        wait_for(stdout, f"source-host:{marker}", server)
                    print("Native listener/receive/send/connection/UUID/section hooks: PASS", flush=True)
            write(server, "exit" if phase == "save" else "exit-nosave", console_encoding)
            server.wait(timeout=30)
            if server.returncode != 0:
                raise RuntimeError(f"Server exit code {server.returncode}")
        finally:
            for peer, _ in peers:
                stop(peer)
            for handle in handles:
                handle.close()
            stop(server)
    if (server_root / "client-crashlog.txt").exists():
        raise RuntimeError(f"Server crash log exists in {server_root}")
    if "Unhandled exception" in stderr.read_text(encoding="utf-8", errors="replace"):
        raise RuntimeError(f"Unhandled exception in {stderr}")
    if host_probe is not None and phase == "save" and "source-host:save-completed" not in stdout.read_text(encoding="utf-8", errors="replace"):
        raise RuntimeError("Native save-completion hook was not observed.")
    print(f"{phase}: server exited successfully", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("workspace", type=pathlib.Path)
    parser.add_argument("world", type=pathlib.Path)
    parser.add_argument("--bot", type=pathlib.Path)
    parser.add_argument("--assembly", type=pathlib.Path,
                        help="Optional local candidate override; defaults to the retarget-net11 output.")
    parser.add_argument("--host-probe", type=pathlib.Path,
                        help="Optional SourceHostHookProbe.dll; requires two ordinary clients via --bot.")
    parser.add_argument("--console-encoding", choices=("utf-8", "utf-16-le"),
                        default="utf-16-le" if os.name == "nt" else "utf-8",
                        help="Native console encoding (pre-086 Linux-origin candidates used UTF-8).")
    args = parser.parse_args()
    workspace = args.workspace.resolve(strict=True)
    candidate = (args.assembly or workspace / "build-net11" / "bin" / "TerrariaServer" / "release" /
                 "TerrariaServer.dll").resolve(strict=True)
    original = args.world.resolve(strict=True)
    bot = args.bot.resolve(strict=True) if args.bot else None
    host_probe = args.host_probe.resolve(strict=True) if args.host_probe else None
    if host_probe is not None and bot is None:
        parser.error("--host-probe requires --bot")
    root = pathlib.Path(tempfile.mkdtemp(prefix="source-live-", dir=workspace))
    (root / "server").mkdir()
    world = root / "server" / "fixture.wld"
    shutil.copy2(original, world)
    initial = hashlib.sha256(world.read_bytes()).hexdigest()
    print(f"Local-only evidence: {root}", flush=True)
    run(candidate, world, root, bot, "save", host_probe, args.console_encoding)
    saved = hashlib.sha256(world.read_bytes()).hexdigest()
    print(f"Saved world hash changed: {initial != saved}", flush=True)
    run(candidate, world, root, None, "reload", console_encoding=args.console_encoding)
    if hashlib.sha256(original.read_bytes()).hexdigest() != initial:
        raise RuntimeError("The original fixture world was modified.")
    print("Source candidate world/load/save/reload smoke: PASS")


if __name__ == "__main__":
    main()
