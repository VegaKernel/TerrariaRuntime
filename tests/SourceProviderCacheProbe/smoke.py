#!/usr/bin/env python3
"""Real native WLD and adapted Vega schema-2 tile-only cache parity."""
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
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent.parent))
from SourceSetupLiveSmoke import stop, wait_for, write


def run(assembly, probe, world, directory, mode, hit):
    directory.mkdir()
    stdout, stderr = directory / "stdout.log", directory / "stderr.log"
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
    env = os.environ.copy()
    env.update(DOTNET_STARTUP_HOOKS=str(probe), SOURCE_PROVIDER_MODE=mode,
               TERRARIARUNTIME_EXPERIMENTAL_RLE_SPAN="0")
    command = ["dotnet", str(assembly), "-world", str(world), "-savedirectory",
               str(directory / "data"), "-ip", "127.0.0.1", "-port", str(port),
               "-maxplayers", "4", "-password", secrets.token_hex(8), "-noupnp", "-nogns", "-lang", "1"]
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    with stdout.open("wb") as output, stderr.open("wb") as error:
        server = subprocess.Popen(command, cwd=directory, env=env, stdin=subprocess.PIPE,
                                  stdout=output, stderr=error, creationflags=flags)
        try:
            wait_for(stdout, "source-provider-cache:ready:", server, seconds=90)
            write(server, "exit-nosave")
            server.wait(timeout=90)
            if server.returncode != 0:
                raise RuntimeError(f"Server exited {server.returncode}: {directory}")
        finally:
            stop(server)
    text = stdout.read_text(encoding="utf-8", errors="replace")
    selection = "hit" if hit else "built"
    selected = re.search(rf"source-provider-cache:{selection}:([0-9A-F]+)(?::([\d.]+))?", text)
    ready = re.search(r"source-provider-cache:ready:([0-9A-F]+)", text)
    if not selected or not ready or (directory / "client-crashlog.txt").exists():
        raise RuntimeError(f"Missing native cache outcome: {directory}")
    return dict(Mode=mode, Selection=selection, TileSectionSha256=selected.group(1),
                ReadyTileSha256=ready.group(1), DecodeMs=float(selected.group(2)) if hit else None)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("assembly", type=pathlib.Path)
    parser.add_argument("probe", type=pathlib.Path)
    parser.add_argument("--world", nargs="+", required=True, type=pathlib.Path)
    parser.add_argument("--output", required=True, type=pathlib.Path)
    args = parser.parse_args()
    assembly, probe = args.assembly.resolve(strict=True), args.probe.resolve(strict=True)
    root = args.output.resolve()
    root.mkdir(exist_ok=False, parents=True)
    reports = []
    for i, fixture in enumerate(args.world):
        fixture = fixture.resolve(strict=True)
        directory = root / str(i)
        directory.mkdir()
        flat_world = directory / "flat-source.wld"
        paged_world = directory / "paged-source.wld"
        shutil.copy2(fixture, flat_world)
        shutil.copy2(fixture, paged_world)
        initial = hashlib.sha256(fixture.read_bytes()).digest()
        records = []
        trials = [("flat", False, flat_world), ("paged", True, flat_world),
                  ("paged", False, paged_world), ("flat", True, paged_world)]
        for number, (mode, hit, world) in enumerate(trials):
            result = run(assembly, probe, world, directory / f"{number}-{mode}", mode, hit)
            print(json.dumps(result), flush=True)
            records.append(result)
        if len(set(r["ReadyTileSha256"] for r in records)) != 1 or any(
                ref_hash(path) != initial for path in (fixture, flat_world, paged_world)):
            raise RuntimeError(f"Native fields or source WLD changed for {fixture}")
        if len(set(r["TileSectionSha256"] for r in records)) != 1:
            raise RuntimeError("Independently built flat/paged cache section checksum differs")
        reports.append(dict(Fixture=str(fixture), Runs=records))
        (root / "results.json").write_text(json.dumps(reports, indent=2), encoding="utf-8")
    print("Source concrete provider + actual schema-2 tile cache parity: PASS", flush=True)


def ref_hash(path):
    return hashlib.sha256(path.read_bytes()).digest()


if __name__ == "__main__":
    main()
