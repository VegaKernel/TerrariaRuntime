namespace TerrariaRuntime.SourceSetup;

// An explicit, ordered source profile for the pinned server version.
// The SoA profile feeds package qualification; it never writes to Vega's layout.
internal static class SourceCandidateBuild
{
    public static async Task<int> AssembleAsync(string server, string path, string patchDirectory, CancellationToken token, bool forVega = false, bool soa = false, bool hosted = false)
    {
        string[] sourceHooks =
        [
            "001-dedicated-lifecycle.patch",
            "002-shared-hook-contracts.patch",
            "003-server-connection-hooks.patch",
            "004-server-receive-hooks.patch",
            "005-server-entity-observers.patch",
            "007-server-send-routing.patch",
            "008-world-save-completion.patch",
            "011-world-save-buffer.patch",
            "012-console-command-hook.patch"
        ];
        string[] net11Hooks =
        [
            "006-server-send-hooks-net11.patch",
            "009-generated-send-hooks-net11.patch",
            "010-world-rle-span.patch",
            "020-dedicated-tick-pacing-net11.patch",
            "021-fast-parallel-wait-net11.patch",
            "030-npc-generated-hooks.patch",
            "031-npc-lifecycle-hooks.patch",
            "032-npc-strike-hooks.patch",
            "033-npc-loot-hooks.patch",
            "034-npc-network-strike-source.patch",
            "040-generated-main-tick-hooks.patch",
            "041-generated-main-input-path-hooks.patch",
            "042-generated-netplay-pass-hook.patch",
            "043-generated-main-status-hook.patch",
            "050-generated-world-file-hooks.patch",
            "060-worldgen-generation-hooks.patch",
            "061-worldgen-tile-hooks.patch",
            "062-projectile-powder-hook.patch",
            "080-source-continuation-hooks.patch",
            "081-source-entity-allocation-hooks.patch",
            "082-source-combat-continuation-hooks.patch",
            "083-source-bestiary-kill-hook.patch",
            "084-server-receive-readiness.patch",
            "085-vega-native-member-access.patch",
            "086-dedicated-console-platform.patch",
            "087-server-read-buffer-compaction.patch",
            "088-qualified-flat-rle-default.patch",
            "096-dedicated-item-visual-snapshot.patch",
            "097-qualified-windows-pacing-default.patch"
        ];
        if (forVega)
            net11Hooks = [.. net11Hooks, "070-native-provider-pilot-net11.patch"];
        string[] soaPatches = soa ?
        [
            "106-soa-integrated-profile.patch",
            "107-soa-world-owner-lifetime.patch",
            "108-soa-presence-publication.patch",
            "109-soa-explicit-world-collision.patch",
            "110-soa-explicit-world-movement.patch",
            "111-soa-explicit-section-source.patch",
            "112-soa-explicit-entity-targets.patch"
        ] : [];
        if (hosted)
        {
            if (!soa) throw new ArgumentException("The hosted experiment requires the source SoA profile.");
            soaPatches = [.. soaPatches, "113-soa-embedded-world-host.patch"];
        }
        if (soa)
            soaPatches = [.. soaPatches, "114-dedicated-jit-warmup.patch", "115-client-combat-text.patch", "116-server-player-actors.patch",
                hosted ? "118-hosted-server-player-actor-loop.patch" : "117-server-player-actor-loop.patch", "119-server-actor-item-use.patch", "120-actor-movement-coalescing.patch", "121-server-actor-ranged-sparring.patch", "122-server-actor-summons.patch", "123-server-actor-tick-diagnostics.patch", "124-player-update-and-movement-fanout.patch", "126-projectile-jit-warmup.patch", "128-first-join-jit-warmup.patch"];
        foreach (string patch in soaPatches)
            if (!File.Exists(Path.Combine(patchDirectory, "..", "experimental", patch)))
                throw new FileNotFoundException("Required SoA profile patch is missing.", patch);
        foreach (string patch in sourceHooks.Concat(net11Hooks))
            if (!File.Exists(Path.Combine(patchDirectory, patch)))
                throw new FileNotFoundException("Required candidate patch is missing.", patch);

        SourceWorkspace.Create(server, path, token);
        var workspace = SourceWorkspace.Open(path);
        foreach (string patch in sourceHooks)
            await SourcePatches.ApplyAsync(workspace, Path.Combine(patchDirectory, patch), token);
        Net11Candidate.Prepare(workspace, token);
        foreach (string patch in net11Hooks)
            await SourcePatches.ApplyAsync(workspace, Path.Combine(patchDirectory, patch), token);
        foreach (string patch in soaPatches)
            await SourcePatches.ApplyAsync(workspace, Path.Combine(patchDirectory, "..", "experimental", patch), token);
        if (soa)
        {
            IntegratedReLogic.Prepare(workspace, token);
            IntegratedXna.Prepare(workspace, token);
        }
        int code = await BuildAsync(workspace, token);
        if (code != 0)
            return code;
        if (!CandidateVerification.Check(workspace, verifyLifecycleHooks: true, verifyHostHooks: true, verifyVegaHooks: true,
            verifyProviderPilot: forVega && !soa, verifyContinuations: true, verifySoa: soa, verifyHosted: hosted))
            return 1;
        Console.WriteLine($"Experimental source-built server: {workspace.CandidateAssembly}");
        return 0;
    }

    public static async Task<int> BuildAsync(SourceWorkspace workspace, CancellationToken token)
    {
        var result = await LocalProcess.RunAsync("dotnet", workspace.Root,
            ["build", workspace.CandidateProject, "-c", "Release", "--artifacts-path", workspace.Build], token);
        return result.Code;
    }
}
