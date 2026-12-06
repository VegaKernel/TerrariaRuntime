#!/usr/bin/env python3
"""Fail-closed native SoA diagnostic: local generated world or same-WLD load."""
import argparse
import hashlib
import json
import os
import pathlib
import re
import secrets
import shutil
import socket
import struct
import subprocess
import time

from SourceSetupLiveSmoke import stop, write

MARKER = "SOA_DIAGNOSTIC_UNPORTED_DETACHED_TILE"


def tile_section_hash(path):
    # The pinned version's actual WLD section pointers, not a cache or
    # reconstituted tile representation. Compare only the tile section;
    # world IDs/timestamps and unrelated metadata are allowed to differ.
    with path.open("rb") as stream:
        version, = struct.unpack("<i", stream.read(4))
        if version >= 135:
            stream.seek(20, 1)
        count, = struct.unpack("<h", stream.read(2))
        if count < 3:
            raise ValueError("Missing native WLD section pointers")
        positions = struct.unpack("<" + "i" * count, stream.read(4 * count))
        start, end = positions[1], positions[2]
        if start < 0 or end <= start or end > path.stat().st_size:
            raise ValueError("Invalid native tile section range")
        stream.seek(start)
        digest = hashlib.sha256(stream.read(end - start)).hexdigest()
        return digest, end - start


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--assembly", required=True, type=pathlib.Path)
    parser.add_argument("--probe", required=True, type=pathlib.Path)
    parser.add_argument("--metrics", type=pathlib.Path)
    parser.add_argument("--gameplay-probe", type=pathlib.Path)
    parser.add_argument("--console-encoding", default="utf-8", choices=("utf-8", "utf-16-le"))
    parser.add_argument("--output", required=True, type=pathlib.Path)
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--size", type=int, choices=(1, 2, 3))
    group.add_argument("--world", type=pathlib.Path)
    parser.add_argument("--expected-hash")
    parser.add_argument("--expected-section-hash")
    parser.add_argument("--save", action="store_true")
    parser.add_argument("--verify-detached", action="store_true", help="Verify independent exceptional owners with patch 105.")
    parser.add_argument("--verify-owner-reset", action="store_true")
    parser.add_argument("--verify-actors", action="store_true")
    parser.add_argument("--concrete", action="store_true", help="Use the unchanged concrete provider probe for generation or cross-reload.")
    args = parser.parse_args()
    assembly, probe = args.assembly.resolve(strict=True), args.probe.resolve(strict=True)
    root = args.output.resolve()
    root.mkdir(exist_ok=False, parents=True)
    world = root / "fixture.wld"
    initial = None
    if args.world:
        original = args.world.resolve(strict=True)
        shutil.copy2(original, world)
        initial = hashlib.sha256(original.read_bytes()).hexdigest()
    stdout, stderr = root / "stdout.log", root / "stderr.log"
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        port = listener.getsockname()[1]
    hooks = [str(probe)]
    if args.metrics:
        hooks.append(str(args.metrics.resolve(strict=True)))
    if args.gameplay_probe:
        if args.save:
            parser.error("The gameplay fixture modifies its disposable world; use exit-nosave.")
        hooks.append(str(args.gameplay_probe.resolve(strict=True)))
    env = dict(os.environ, DOTNET_STARTUP_HOOKS=os.pathsep.join(hooks),
               TERRARIARUNTIME_DEDICATED_TICK_PACING="1", TERRARIARUNTIME_FASTPARALLEL_WAIT="0",
               SOURCE_PROVIDER_MODE="flat")
    if args.verify_detached:
        if args.concrete:
            parser.error("--verify-detached requires the source SoA candidate")
        env["SOURCE_SOA_VERIFY_DETACHED"] = "1"
    if args.verify_owner_reset:
        if args.concrete or args.save or args.gameplay_probe:
            parser.error("Owner reset requires an isolated SoA run with exit-nosave and no gameplay probe.")
        env["SOURCE_SOA_VERIFY_OWNER_RESET"] = "1"
    if args.verify_actors:
        if args.concrete or args.save or args.gameplay_probe or args.verify_owner_reset:
            parser.error("Actor verification requires an isolated SoA run with exit-nosave.")
        env["SOURCE_SOA_VERIFY_ACTORS"] = "1"
    command = ["dotnet", str(assembly), "-world", str(world), "-savedirectory", str(root / "data"),
               "-ip", "127.0.0.1", "-port", str(port), "-maxplayers", "4", "-password", secrets.token_hex(8),
               "-noupnp", "-nogns", "-lang", "1"]
    if args.size:
        command += ["-autocreate", str(args.size), "-seed", "4123917", "-worldname", "ProviderQualification"]
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    with stdout.open("wb") as output, stderr.open("wb") as error:
        server = subprocess.Popen(command, cwd=root, env=env, stdin=subprocess.PIPE, stdout=output,
                                  stderr=error, creationflags=flags)
        deadline = time.monotonic() + 180
        try:
            ready = None
            verified = False
            while time.monotonic() < deadline:
                log = stdout.read_text(encoding="utf-8", errors="replace")
                failures = stderr.read_text(encoding="utf-8", errors="replace")
                if MARKER in log or MARKER in failures:
                    raise RuntimeError(f"Native detached-path gate reached; inspect {stdout} and {stderr}")
                if args.concrete:
                    ready = re.search(r"source-provider:sha256:([0-9A-F]+).*?source-provider:private-bytes:(\d+)", log, re.S)
                else:
                    ready = re.search(r"source-soa:ready:(\d+):(\d+):(\d+):([0-9A-F]+):(\d+)", log)
                if ready:
                    if args.verify_detached and "source-soa:detached-owner:PASS" not in log:
                        raise RuntimeError("Detached owner regression did not run")
                    gameplay_pass = not args.gameplay_probe or "source-native-gameplay:PASS" in log
                    owner_pass = not args.verify_owner_reset or "source-soa:owner-reset:PASS" in log
                    actor_pass = not args.verify_actors or "source-soa:server-actors:PASS" in log
                    if gameplay_pass and owner_pass and actor_pass:
                        verified = True
                        break
                    if "Source native gameplay regression:" in log or "Source native gameplay regression:" in failures or "Server actor regression:" in log or "Server actor regression:" in failures:
                        raise RuntimeError(f"Native gameplay regression; inspect {stdout} and {stderr}")
                if server.poll() is not None:
                    raise RuntimeError(f"Native diagnostic server exited {server.returncode}")
                time.sleep(0.1)
            if not verified:
                raise RuntimeError(f"Diagnostic readiness timeout; inspect {stdout}")
            write(server, "exit" if args.save else "exit-nosave", args.console_encoding)
            server.wait(timeout=60)
            if server.returncode != 0:
                raise RuntimeError(f"Diagnostic exit code {server.returncode}")
            if args.verify_actors and "source-soa:actor-world-retired:PASS" not in stdout.read_text(encoding="utf-8", errors="replace"):
                raise RuntimeError(f"World shutdown did not retire native actors; inspect {stdout} and {stderr}")
        finally:
            stop(server)
    if args.concrete:
        digest, private = ready.groups()
        width = height = absent = None
    else:
        width, height, absent, digest, private = map(str, ready.groups())
        width, height, absent = int(width), int(height), int(absent)
    section_digest, section_bytes = tile_section_hash(world)
    result = dict(Width=width, Height=height, Absent=absent, ReadyTileSha256=digest,
                  WldTileSectionSha256=section_digest, WldTileSectionBytes=section_bytes,
                  PrivateBytes=int(private), WldSha256=hashlib.sha256(world.read_bytes()).hexdigest())
    (root / "result.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
    print(json.dumps(result), flush=True)
    if args.gameplay_probe:
        print(re.search(r"source-native-gameplay:PASS[^\r\n]*", stdout.read_text(encoding="utf-8", errors="replace")).group(), flush=True)
    if (absent is not None and absent != 0) or args.expected_hash and digest != args.expected_hash:
        raise RuntimeError("Native tile parity not established")
    if args.expected_section_hash and section_digest != args.expected_section_hash:
        raise RuntimeError("Native WLD tile-section parity not established")
    if initial and hashlib.sha256(original.read_bytes()).hexdigest() != initial:
        raise RuntimeError("Original fixture changed")
    print("Diagnostic native stage completed; this is not full runtime qualification.")


if __name__ == "__main__":
    main()
