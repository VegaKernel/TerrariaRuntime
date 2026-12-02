#!/usr/bin/env python3
"""Local WLD integration probe for the source-built generated WorldFile hooks."""
import argparse
import hashlib
import os
import pathlib
import re
import secrets
import shutil
import socket
import subprocess
import tempfile

from SourceSetupLiveSmoke import stop, wait_for, write

LOAD_MARKERS = [
    "load-world-before", "version2-before", "tiles-substituted", "chests-before",
    "chests-after", "signs-substituted", "npcs-before", "npcs-after",
    "entities-substituted", "tiles-reader-used", "signs-reader-used",
    "entities-reader-used", "version2-after", "load-world-after", "direct-cancellation",
]
SAVE_MARKERS = ["save-before", "save-completed", "save-after"]


def run(assembly, probe, world, root, phase, save):
    directory = root / phase
    directory.mkdir()
    stdout = directory / "stdout.log"
    stderr = directory / "stderr.log"
    with socket.socket() as reservation:
        reservation.bind(("127.0.0.1", 0))
        port = reservation.getsockname()[1]
    args = ["dotnet", str(assembly), "-world", str(world), "-savedirectory",
            str(directory / "data"), "-ip", "127.0.0.1", "-port", str(port),
            "-maxplayers", "4", "-password", secrets.token_hex(8), "-noupnp",
            "-nogns", "-lang", "1"]
    env = os.environ.copy()
    if probe is not None:
        env["DOTNET_STARTUP_HOOKS"] = str(probe)
    else:
        env.pop("DOTNET_STARTUP_HOOKS", None)
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    with stdout.open("wb") as output, stderr.open("wb") as error:
        server = subprocess.Popen(args, cwd=directory, stdin=subprocess.PIPE, stdout=output,
                                  stderr=error, env=env, creationflags=flags)
        try:
            wait_for(stdout, "Server started", server, seconds=90)
            if probe:
                wait_for(stdout, "source-world-hooks:direct-cancellation", server)
            write(server, "exit" if save else "exit-nosave")
            server.wait(timeout=90)
            if server.returncode != 0:
                raise RuntimeError(f"{phase}: server exited {server.returncode}")
        finally:
            stop(server)
    log = stdout.read_text(encoding="utf-8", errors="replace")
    found = re.findall(r"source-world-hooks:([a-z0-9-]+)", log)
    expected = LOAD_MARKERS + (SAVE_MARKERS if save else []) if probe else []
    if found != expected:
        raise RuntimeError(f"{phase}: wrong hook order/count: {found}; see {stdout}")
    if (directory / "client-crashlog.txt").exists() or "Unhandled exception" in stderr.read_text(
            encoding="utf-8", errors="replace"):
        raise RuntimeError(f"{phase}: native server crashed: {stderr}")
    print(f"{phase}: normal server lifecycle and exact expected hooks: PASS", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("assembly", type=pathlib.Path)
    parser.add_argument("probe", type=pathlib.Path)
    parser.add_argument("world", type=pathlib.Path)
    parser.add_argument("--output", type=pathlib.Path, required=True)
    args = parser.parse_args()
    assembly = args.assembly.resolve(strict=True)
    probe = args.probe.resolve(strict=True)
    fixture = args.world.resolve(strict=True)
    args.output.mkdir(parents=True, exist_ok=True)
    root = pathlib.Path(tempfile.mkdtemp(prefix="source-world-hooks-", dir=args.output.resolve()))
    world = root / "fixture.wld"
    shutil.copy2(fixture, world)
    initial = hashlib.sha256(fixture.read_bytes()).digest()
    print(f"Local-only evidence: {root}", flush=True)
    run(assembly, probe, world, root, "observed-save", True)
    saved = hashlib.sha256(world.read_bytes()).digest()
    if initial == saved:
        raise RuntimeError("Observed native save did not update the WLD")
    run(assembly, probe, world, root, "observed-reload", False)
    run(assembly, None, world, root, "unobserved-reload", False)
    if initial != hashlib.sha256(fixture.read_bytes()).digest():
        raise RuntimeError("Original fixture was modified")
    if saved != hashlib.sha256(world.read_bytes()).digest():
        raise RuntimeError("Read-only reload modified saved WLD")
    print("Generated WorldFile hooks, real WLD save/reload, and unchanged fixture: PASS")


if __name__ == "__main__":
    main()
