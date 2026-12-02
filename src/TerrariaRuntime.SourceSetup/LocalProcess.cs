using System.Diagnostics;
using System.Text;

namespace TerrariaRuntime.SourceSetup;

internal static class LocalProcess
{
    public static async Task<(int Code, string Output)> RunAsync(string executable, string workingDirectory,
        IEnumerable<string> args, CancellationToken token, bool capture = false)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = capture,
            RedirectStandardError = capture
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        // A caller's repository/worktree overrides must not leak into the
        // dedicated local patch context or the generated candidate build.
        foreach (string variable in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR" })
            info.Environment.Remove(variable);
        if (capture) { info.StandardOutputEncoding = Encoding.UTF8; info.StandardErrorEncoding = Encoding.UTF8; }

        using var process = Process.Start(info) ?? throw new IOException("Could not start " + executable);
        Task<string> output = capture ? process.StandardOutput.ReadToEndAsync(token) : Task.FromResult("");
        Task<string> error = capture ? process.StandardError.ReadToEndAsync(token) : Task.FromResult("");
        try
        {
            await process.WaitForExitAsync(token);
            string diagnostic = await error;
            if (!string.IsNullOrWhiteSpace(diagnostic)) Console.Error.Write(diagnostic);
            return (process.ExitCode, await output);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }
}
