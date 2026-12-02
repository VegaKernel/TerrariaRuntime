#!/usr/bin/env python3
"""Summarize managed sampled-thread-time data for the native game loop only.

Input is the local speedscope JSON converted from dotnet-trace. Weighted
samples estimate thread residence, not kernel CPU cycles. Inclusive groups
may overlap (for example Collision inside an NPC update); exclusive selects
the deepest measured subsystem frame. No packet/world data are processed.
"""

import argparse
import collections
import json
import pathlib

GROUPS = {
    "Collision": ("Terraria.Collision.", "Terraria.Collision::"),
    "Liquid": ("Terraria.Liquid.", "Terraria.Liquid::", "Terraria.LiquidBuffer."),
    "Wiring": ("Terraria.Wiring.", "Terraria.Wiring::"),
    "NPC": ("Terraria.NPC.", "Terraria.NPC::"),
    "Projectile": ("Terraria.Projectile.", "Terraria.Projectile::"),
    "Item": ("Terraria.WorldItem.", "Terraria.WorldItem::", "Terraria.Item.", "Terraria.Item::"),
    "SceneMetrics": ("Terraria.SceneMetrics.", "Terraria.SceneMetrics::", "Terraria.Player.UpdateSceneMetrics"),
}


def group(frame):
    for name, needles in GROUPS.items():
        if any(needle in frame for needle in needles):
            return name
    return None


def weighted_stacks(profile):
    if profile["type"] == "sampled":
        yield from zip(profile["samples"], profile["weights"])
    elif profile["type"] == "evented":
        # The dotnet-trace speedscope converter represents samples as
        # open/close frame events. Charge each interval to the active stack.
        stack = []
        previous = profile["startValue"]
        for event in profile["events"]:
            at = event["at"]
            if at > previous and stack:
                yield stack, at - previous
            if event["type"] == "O":
                stack.append(event["frame"])
            elif event["type"] == "C":
                if stack.pop() != event["frame"]:
                    raise ValueError("Mismatched speedscope stack")
            previous = at
        if stack and profile["endValue"] > previous:
            yield stack, profile["endValue"] - previous


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("trace", type=pathlib.Path)
    args = parser.parse_args()
    data = json.loads(args.trace.read_text(encoding="utf-8-sig"))
    frames = [entry["name"] for entry in data["shared"]["frames"]]
    inclusive = collections.Counter({name: 0.0 for name in GROUPS})
    exclusive = collections.Counter({name: 0.0 for name in GROUPS})
    methods = collections.Counter()
    leaves = collections.Counter()
    total = active = samples = 0
    threads = set()
    for profile in data["profiles"]:
        unit = profile.get("unit", "milliseconds")
        scale = {"milliseconds": 1, "microseconds": .001, "nanoseconds": .000001, "seconds": 1000}.get(unit)
        if scale is None:
            raise ValueError("Unexpected speedscope unit: " + unit)
        for stack, weight in weighted_stacks(profile):
            names = [frames[index] for index in stack]
            if not any("Terraria.Main.DedServ(" in name or "Terraria.Main::DedServ(" in name or
                       "Terraria.Main.terraria_runtime_hook_DedServ(" in name or
                       "NativeTrial.Tick(" in name for name in names):
                continue
            duration = weight * scale
            threads.add(profile["name"])
            total += duration
            samples += 1
            if any("DedicatedTickPacing.TryWait" in name or "Thread.Sleep(" in name or
                   "DedicatedTickPacing.TryWaitWindows" in name for name in names):
                continue
            active += duration
            categories = [category for name in names if (category := group(name))]
            for category in set(categories):
                inclusive[category] += duration
            if categories:
                exclusive[categories[-1]] += duration
            for name in set(names):
                if "Terraria." in name:
                    methods[name] += duration
            if names:
                leaf = names[-1]
                # Converter appends synthetic CPU_TIME/UNMANAGED_CODE_TIME
                # labels; retain the actual sampled method just beneath them.
                if leaf in ("CPU_TIME", "UNMANAGED_CODE_TIME") and len(names) > 1:
                    leaf = names[-2]
                leaves[leaf] += duration
    if active <= 0:
        raise RuntimeError("No active native dedicated-loop samples found")
    report = {
        "Profiles": sorted(threads), "WeightedStackIntervals": samples,
        "NativeLoopSampledMs": total, "NonPacingSampledMs": active,
        "Groups": [
            {"Name": name, "InclusiveSampledMs": inclusive[name], "ExclusiveSampledMs": exclusive[name],
             "InclusivePercentOfNonPacingSamples": 100 * inclusive[name] / active}
            for name in GROUPS
        ],
        "NativeInclusiveTop": methods.most_common(40),
        "LeafTop": leaves.most_common(30),
    }
    print(json.dumps(report, indent=2))


if __name__ == "__main__":
    main()
