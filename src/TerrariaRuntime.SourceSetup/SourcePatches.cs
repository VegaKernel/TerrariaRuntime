using System.Text;

namespace TerrariaRuntime.SourceSetup;

internal static class SourcePatches
{
    private static string Git => Environment.GetEnvironmentVariable("TERRARIARUNTIME_GIT") ?? "git";

    public static async Task ApplyAsync(SourceWorkspace workspace, string patch, CancellationToken token)
    {
        string absolute = Path.GetFullPath(patch);
        // When a workspace lives below the real TerrariaRuntime checkout, Git
        // otherwise discovers that checkout and can silently skip every hunk.
        // An empty, local Git context anchors the worktree at candidate/ only.
        string context = Path.Combine(workspace.Root, ".patch-context");
        if (!Directory.Exists(context))
        {
            var initialized = await LocalProcess.RunAsync(Git, workspace.Root,
                ["init", "--bare", "--quiet", context], token);
            if (initialized.Code != 0) throw new IOException("Could not initialize local patch context.");
        }
        // Git checkouts on Windows may deliver CRLF even though the generated
        // source is always LF. Normalize the input outside the working tree.
        string text = File.ReadAllText(absolute);
        string normalized = absolute;
        if (text.Contains('\r'))
        {
            normalized = Path.Combine(context, "input-" + Guid.NewGuid().ToString("N") + ".patch");
            File.WriteAllText(normalized, text.ReplaceLineEndings("\n"), new UTF8Encoding(false));
        }
        try
        {
            // Git checks every path and hunk before applying; no fuzz or unsafe paths.
            foreach (bool check in new[] { true, false })
            {
                string[] prefix = ["--git-dir=" + context, "--work-tree=" + workspace.Candidate,
                    "-c", "core.autocrlf=false", "-c", "core.longpaths=true", "apply"];
                string[] args = check ? [.. prefix, "--check", "-p2", "--whitespace=nowarn", normalized] :
                    [.. prefix, "-p2", "--whitespace=nowarn", normalized];
                var result = await LocalProcess.RunAsync(Git, workspace.Candidate, args, token);
                if (result.Code != 0) throw new IOException("Patch failed to apply cleanly.");
            }
        }
        finally { if (normalized != absolute) File.Delete(normalized); }
    }

    public static async Task DiffAsync(SourceWorkspace workspace, string patch, CancellationToken token)
    {
        var paths = GetSourcePaths(workspace.Original).Union(GetSourcePaths(workspace.Candidate), StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal);
        string target = Path.GetFullPath(patch);
        var text = new StringBuilder();

        foreach (string path in paths)
        {
            token.ThrowIfCancellationRequested();
            string original = "original/" + path.Replace(Path.DirectorySeparatorChar, '/');
            string candidate = "candidate/" + path.Replace(Path.DirectorySeparatorChar, '/');
            string left = Path.Combine(workspace.Root, original);
            string right = Path.Combine(workspace.Root, candidate);
            bool hasLeft = File.Exists(left), hasRight = File.Exists(right);
            if (hasLeft && hasRight && File.ReadAllBytes(left).AsSpan().SequenceEqual(File.ReadAllBytes(right))) continue;

            var result = await LocalProcess.RunAsync(Git, workspace.Root,
                ["-c", "core.autocrlf=false", "-c", "core.longpaths=true", "diff", "--no-index", "--no-ext-diff", "--no-color",
                    "--abbrev=7", "--src-prefix=a/", "--dst-prefix=b/", "--no-renames", "--diff-algorithm=myers",
                    "--unified=3", "--indent-heuristic", "--", hasLeft ? original : "/dev/null", hasRight ? candidate : "/dev/null"],
                token, capture: true);
            if (result.Code is not (0 or 1)) throw new IOException("Could not generate source patch: " + path);
            text.Append(result.Output);
        }
        using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(text.ToString().ReplaceLineEndings("\n"));
    }

    private static IEnumerable<string> GetSourcePaths(string root) => Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
        .Select(file => Path.GetRelativePath(root, file)).Where(path =>
            Path.GetExtension(path) is ".cs" or ".csproj" &&
            !path.Split(Path.DirectorySeparatorChar).Any(segment => segment is "bin" or "obj"))
        .Select(path => path.Replace(Path.DirectorySeparatorChar, '/'));
}
