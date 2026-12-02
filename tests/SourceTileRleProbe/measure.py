#!/usr/bin/env python3
"""ABBA native WLD decode/encode probe, on disposable source candidates and worlds only."""
import argparse
import hashlib
import json
import os
import pathlib
import secrets
import shutil
import socket
import statistics
import subprocess
import tempfile
import time

HERE = pathlib.Path(__file__).resolve().parent
REPO = HERE.parents[1]
PATCH = REPO / "src/TerrariaRuntime.SourceSetup/patches/010-world-rle-span.patch"
MODE = "TERRARIARUNTIME_EXPERIMENTAL_RLE_SPAN"


def checked(command, cwd=None, log=None):
    if log is None:
        subprocess.run(command, cwd=cwd, check=True)
        return
    with log.open("wb") as output:
        subprocess.run(command, cwd=cwd, stdout=output, stderr=subprocess.STDOUT, check=True)


def prepare(source, tool, root):
    workspace = root / "candidate-workspace"
    workspace.mkdir()
    for name in ("candidate", "references"):
        shutil.copytree(source / name, workspace / name)
    for name in ("workspace.json", "global.json"):
        shutil.copy2(source / name, workspace / name)
    (workspace / ".gitignore").write_text("*\n", encoding="utf-8")
    checked(["dotnet", str(tool), "apply", str(workspace), str(PATCH)])
    source_file = workspace / "candidate/Terraria.IO/WorldFile.cs"
    text = source_file.read_text(encoding="utf-8")
    start = text.index("\tpublic static void LoadWorldTiles(BinaryReader reader, bool[] importance)")
    end = text.index("\tpublic static void LoadChests(BinaryReader reader)", start)
    method = text[start:end]

    def replace_once(value, before, after):
        if value.count(before) != 1:
            raise RuntimeError("Pinned source measurement context changed")
        return value.replace(before, after)

    method = replace_once(method, "bool spanRle = TerrariaRuntime.SourceOptimizations.WorldTileRle.Enabled;",
                          "bool spanRle = TerrariaRuntime.SourceOptimizations.WorldTileRle.Enabled;\n"
                          "\t\tvar rleMeasurement = TerrariaRuntime.SourceOptimizations.WorldTileRleMeasurement.Begin();")
    method = replace_once(method, "\t\tWorldGen.AddUpAlignmentCounts(clearCounts: true);",
                          "\t\tTerrariaRuntime.SourceOptimizations.WorldTileRleMeasurement.Complete(rleMeasurement, spanRle);\n"
                          "\t\tWorldGen.AddUpAlignmentCounts(clearCounts: true);")
    source_file.write_text(text[:start] + method + text[end:], encoding="utf-8", newline="\n")
    shutil.copy2(HERE / "WorldTileRleMeasurement.cs",
                 workspace / "candidate/TerrariaRuntime.SourceOptimizations/WorldTileRleMeasurement.cs")
    checked(["dotnet", str(tool), "build", str(workspace)], log=root / "build.log")
    assembly = workspace / "build-net11/bin/TerrariaServer/release/TerrariaServer.dll"
    if not assembly.is_file():
        raise RuntimeError("CoreCLR candidate assembly was not produced")
    return assembly


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def wait_ready(log, process, timeout=180):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if process.poll() is not None:
            raise RuntimeError(f"Server exited before ready: {log}")
        if b"Server started" in log.read_bytes():
            return
        time.sleep(0.1)
    raise RuntimeError(f"Server did not become ready: {log}")


def run_world(assembly, world, directory, mode, save):
    directory.mkdir()
    stdout = directory / "stdout.log"
    stderr = directory / "stderr.log"
    with socket.socket() as reservation:
        reservation.bind(("127.0.0.1", 0))
        port = reservation.getsockname()[1]
    env = dict(os.environ, **{MODE: "1" if mode == "B" else "0"})
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    command = ["dotnet", str(assembly), "-world", str(world), "-savedirectory", str(directory / "data"),
               "-ip", "127.0.0.1", "-port", str(port), "-maxplayers", "4", "-password", secrets.token_hex(8),
               "-noupnp", "-nogns", "-lang", "1"]
    with stdout.open("wb") as output, stderr.open("wb") as error:
        server = subprocess.Popen(command, cwd=directory, stdin=subprocess.PIPE, stdout=output,
                                  stderr=error, env=env, creationflags=flags)
        try:
            wait_ready(stdout, server)
            server.stdin.write(("exit" if save else "exit-nosave").encode("utf-8") + b"\n")
            server.stdin.flush()
            server.wait(timeout=180)
            if server.returncode != 0:
                raise RuntimeError(f"Server exit code: {server.returncode}, log={stderr}")
        finally:
            if server.poll() is None:
                server.terminate()
                try:
                    server.wait(timeout=15)
                except subprocess.TimeoutExpired:
                    server.kill()
                    server.wait(timeout=15)

    text = stdout.read_text(encoding="utf-8", errors="replace")
    decode = [line.split("TR_RLE_DECODE ", 1)[1].split() for line in text.splitlines() if "TR_RLE_DECODE " in line]
    parity = [line.split("TR_RLE_PARITY ", 1)[1].split() for line in text.splitlines() if "TR_RLE_PARITY " in line]
    if len(decode) != 1 or len(parity) != 1:
        raise RuntimeError(f"Missing or duplicate native measurement: {stdout}")
    d, p = decode[0], parity[0]
    if (d[0].lower() == "true") != (mode == "B"):
        raise RuntimeError("Unexpected RLE mode")
    return dict(mode=mode, width=int(d[1]), height=int(d[2]), decode_ms=float(d[3]),
                allocated=int(d[4]), cpu_ms=float(d[5]), gc=[int(n) for n in d[6:9]],
                working_set=int(d[9]), private_bytes=int(d[10]), field_sha=p[0], counts_sha=p[1],
                section_sha=p[2], section_bytes=int(p[3]), section_ms=float(p[4]))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("workspace", type=pathlib.Path, help="Prepared, already retargeted net11 source workspace")
    parser.add_argument("--tool", type=pathlib.Path, required=True)
    parser.add_argument("--world", type=pathlib.Path, nargs="+", required=True)
    parser.add_argument("--output", type=pathlib.Path, required=True)
    parser.add_argument("--rounds", type=int, default=1)
    args = parser.parse_args()
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=True)
    root = pathlib.Path(tempfile.mkdtemp(prefix="source-rle-", dir=output))
    print(f"Local-only source RLE evidence: {root}", flush=True)
    assembly = prepare(args.workspace.resolve(strict=True), args.tool.resolve(strict=True), root)
    results = []
    for number, fixture in enumerate(args.world):
        fixture = fixture.resolve(strict=True)
        original_hash = sha256(fixture)
        expected = None
        measurements = []
        saved_world = None
        for round_index in range(args.rounds):
            for run, mode in enumerate("ABBA", 1):
                directory = root / f"{number}-{fixture.stem}-{round_index + 1}-{run}-{mode}"
                copied_world = root / f"{number}-{fixture.stem}-{round_index + 1}-{run}-{mode}.wld"
                shutil.copy2(fixture, copied_world)
                save = mode == "B" and run == 3 and round_index == args.rounds - 1
                result = run_world(assembly, copied_world, directory, mode, save)
                result.update(fixture=fixture.name, input_sha=original_hash, run=run, round=round_index + 1)
                comparison = tuple(result[k] for k in ("width", "height", "field_sha", "counts_sha", "section_sha", "section_bytes"))
                if expected is None:
                    expected = comparison
                if comparison != expected:
                    raise RuntimeError(f"Native decoded fields/counts/encoded section mismatch: {result}")
                if save:
                    saved_world = copied_world
                elif sha256(copied_world) != original_hash:
                    raise RuntimeError("Read-only measurement unexpectedly changed its disposable fixture")
                measurements.append(result)
                results.append(result)
                print(json.dumps(result), flush=True)
        if saved_world is None or not saved_world.is_file():
            raise RuntimeError("Missing saved candidate world")
        # Re-open the actual B-saved WLD with the A codec, not just the original.
        reload = run_world(assembly, saved_world, root / f"{number}-{fixture.stem}-baseline-reload", "A", False)
        if (reload["width"], reload["height"]) != expected[:2]:
            raise RuntimeError("Cross-mode reloaded world dimensions changed")
        if sha256(fixture) != original_hash:
            raise RuntimeError("Original fixture world was modified")
        print(f"{fixture.name}: exact native fields/counts/section in all ABBA trials; A reloaded actual B save.", flush=True)
        for metric in ("decode_ms", "allocated", "cpu_ms", "section_ms"):
            a = statistics.median(r[metric] for r in measurements if r["mode"] == "A")
            b = statistics.median(r[metric] for r in measurements if r["mode"] == "B")
            print(f"  {metric}: A={a:.3f}, B={b:.3f}", flush=True)
    (root / "results.json").write_text(json.dumps(results, indent=2), encoding="utf-8")
    print("Source WLD RLE ABBA + parity + pinned fixture preservation: PASS", flush=True)


if __name__ == "__main__":
    main()
