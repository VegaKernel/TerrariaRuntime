#!/usr/bin/env python3
"""Run the disposable source-only native simulation fixture.

No input packets are generated. The native game thread advances synthetic
legitimate clients and bounded ordinary actors; passive sockets only record
native output. Optional dotnet-trace attaches only to the child owned by this
test. Keep generated worlds, binaries and traces outside version control.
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
import time

sys.dont_write_bytecode = True
from SourceSetupLiveSmoke import stop, wait_for, write


def await_report(path, server, timeout=300):
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        if server.poll() is not None:
            raise RuntimeError(f"Native trial exited {server.returncode}: {path}")
        if path.exists():
            return json.loads(path.read_text(encoding="utf-8"))
        time.sleep(0.2)
    raise TimeoutError(f"Native trial timed out: {path}")


def run(probe, world_source, root, ticks, trace, duration):
    root.mkdir(exist_ok=False)
    world = root / "fixture.wld"
    shutil.copy2(world_source, world)
    digest = hashlib.sha256(world_source.read_bytes()).hexdigest()
    report = root / "native.json"
    stdout = root / "server.stdout.log"
    stderr = root / "server.stderr.log"
    with socket.socket() as reservation:
        reservation.bind(("127.0.0.1", 0))
        port = reservation.getsockname()[1]
    env = os.environ.copy()
    env["TERRARIARUNTIME_FASTPARALLEL_WAIT"] = "0"
    env["TERRARIARUNTIME_DEDICATED_TICK_PACING"] = "1"
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    args = [
        "dotnet", str(probe), "serve", str(report), str(ticks),
        "-world", str(world), "-savedirectory", str(root / "data"),
        "-ip", "127.0.0.1", "-port", str(port), "-maxplayers", "255",
        "-password", secrets.token_hex(8), "-noupnp", "-nogns", "-lang", "1",
    ]
    collector = None
    trace_log = None
    with stdout.open("wb") as output, stderr.open("wb") as error:
        server = subprocess.Popen(args, cwd=root, env=env, stdin=subprocess.PIPE,
                                  stdout=output, stderr=error, creationflags=flags)
        try:
            wait_for(stdout, "NATIVE_PROFILE_MEASURE_START", server, 120)
            if trace:
                trace_log = (root / "trace.log").open("wb")
                collector = subprocess.Popen([
                    str(trace), "collect", "--process-id", str(server.pid),
                    "--profile", "dotnet-sampled-thread-time",
                    "--duration", f"00:00:{duration:02d}", "--output", str(root / "native.nettrace"),
                ], cwd=root, stdout=trace_log, stderr=subprocess.STDOUT, creationflags=flags)
            metrics = await_report(report, server)
            if metrics["Players"] != 255 or metrics["VerifiedNativeTicks"] != ticks:
                raise RuntimeError("Incomplete native simulation measurement")
            if collector:
                if collector.wait(timeout=30) != 0:
                    raise RuntimeError("Managed thread sampling failed; inspect trace.log")
            write(server, "exit-nosave")
            server.wait(timeout=45)
            if server.returncode != 0:
                raise RuntimeError(f"Native server exit {server.returncode}")
        finally:
            stop(collector)
            if trace_log:
                trace_log.close()
            stop(server)
    if not pathlib.Path(str(report) + ".stopped").exists() or (root / "client-crashlog.txt").exists():
        raise RuntimeError("Native fixture did not stop normally")
    if hashlib.sha256(world_source.read_bytes()).hexdigest() != digest:
        raise RuntimeError("The original fixture world was modified")
    if trace:
        subprocess.run([str(trace), "convert", str(root / "native.nettrace"), "--format", "Speedscope"],
                       cwd=root, check=True)
    print(json.dumps(metrics, separators=(",", ":")), flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--probe", type=pathlib.Path, required=True)
    parser.add_argument("--world", type=pathlib.Path, required=True)
    parser.add_argument("--output", type=pathlib.Path, required=True)
    parser.add_argument("--ticks", type=int, default=600, choices=range(120, 3601), metavar="[120-3600]")
    parser.add_argument("--trace", type=pathlib.Path)
    parser.add_argument("--duration", type=int, default=15, choices=range(1, 60), metavar="[1-59]")
    args = parser.parse_args()
    if args.trace and args.ticks < (args.duration + 4) * 60:
        parser.error("Sampling needs a sufficiently long measured window")
    run(args.probe.resolve(strict=True), args.world.resolve(strict=True), args.output.resolve(),
        args.ticks, args.trace.resolve(strict=True) if args.trace else None, args.duration)


if __name__ == "__main__":
    main()
