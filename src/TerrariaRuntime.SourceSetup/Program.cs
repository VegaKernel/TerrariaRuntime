namespace TerrariaRuntime.SourceSetup;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        var token = cancellation.Token;
        try
        {
            switch (args)
            {
                case ["prepare", var server, var output]:
                    SourceWorkspace.Create(server, output, token);
                    return 0;
                case ["assemble", var server, var output, var patches]:
                    return await SourceCandidateBuild.AssembleAsync(server, output, patches, token);
                case ["assemble-vega", var server, var output, var patches]:
                    return await SourceCandidateBuild.AssembleAsync(server, output, patches, token, forVega: true);
                case ["assemble-vega-soa", var server, var output, var patches]:
                    return await SourceCandidateBuild.AssembleAsync(server, output, patches, token, forVega: true, soa: true);
                case ["assemble-vega-soa-hosted", var server, var output, var patches]:
                    return await SourceCandidateBuild.AssembleAsync(server, output, patches, token, forVega: true, soa: true, hosted: true);
                case ["retarget-net11", var path]:
                    Net11Candidate.Prepare(SourceWorkspace.Open(path), token);
                    return 0;
                case ["apply", var path, var patch]:
                    await SourcePatches.ApplyAsync(SourceWorkspace.Open(path), patch, token);
                    return 0;
                case ["diff", var path, var patch]:
                    await SourcePatches.DiffAsync(SourceWorkspace.Open(path), patch, token);
                    return 0;
                case ["build", var path]:
                    return await SourceCandidateBuild.BuildAsync(SourceWorkspace.Open(path), token);
                case ["verify", var path]:
                    return CandidateVerification.Check(SourceWorkspace.Open(path)) ? 0 : 1;
                case ["verify", var path, "--lifecycle-hooks"]:
                    return CandidateVerification.Check(SourceWorkspace.Open(path), verifyLifecycleHooks: true) ? 0 : 1;
                case ["verify", var path, "--host-hooks"]:
                    return CandidateVerification.Check(SourceWorkspace.Open(path), verifyLifecycleHooks: true, verifyHostHooks: true) ? 0 : 1;
                case ["verify", var path, "--vega-hooks"]:
                    return CandidateVerification.Check(SourceWorkspace.Open(path), verifyLifecycleHooks: true, verifyHostHooks: true, verifyVegaHooks: true) ? 0 : 1;
                case ["verify", var path, "--provider-pilot"]:
                    return CandidateVerification.Check(SourceWorkspace.Open(path), verifyLifecycleHooks: true, verifyHostHooks: true, verifyProviderPilot: true) ? 0 : 1;
                case ["verify", var path, "--vega-integration"]:
                    return CandidateVerification.Check(SourceWorkspace.Open(path), verifyLifecycleHooks: true, verifyHostHooks: true,
                        verifyProviderPilot: true, verifyVegaHooks: true, verifyContinuations: true) ? 0 : 1;
                case ["verify", var path, "--vega-soa"]:
                    return CandidateVerification.Check(SourceWorkspace.Open(path), verifyLifecycleHooks: true, verifyHostHooks: true,
                        verifyVegaHooks: true, verifyContinuations: true, verifySoa: true) ? 0 : 1;
                case ["verify", var path, "--vega-soa-hosted"]:
                    return CandidateVerification.Check(SourceWorkspace.Open(path), verifyLifecycleHooks: true, verifyHostHooks: true,
                        verifyVegaHooks: true, verifyContinuations: true, verifySoa: true, verifyHosted: true) ? 0 : 1;
                case ["compare-hooks", var path, var patchedRuntime]:
                    CandidateVerification.CompareHooks(SourceWorkspace.Open(path), patchedRuntime);
                    return 0;
                default:
                    Console.Error.WriteLine("Usage: assemble|assemble-vega|assemble-vega-soa|assemble-vega-soa-hosted <official-linux-server> <new-workspace> <patch-directory> | prepare <official-linux-server> <new-workspace> | retarget-net11 <workspace> | apply <workspace> <patch> | diff <workspace> <new-patch> | build <workspace> | verify <workspace> [--lifecycle-hooks|--host-hooks|--vega-hooks|--provider-pilot|--vega-integration|--vega-soa|--vega-soa-hosted] | compare-hooks <workspace> <patched-runtime.dll>");
                    return 2;
            }
        }
        catch (OperationCanceledException) { return 130; }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
