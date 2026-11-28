namespace Scout.Cli.Install;

internal static class CodexProjectInstaller
{
    private const string Begin = "<!-- scout:begin -->";
    private const string End = "<!-- scout:end -->";

    internal static string[] Apply(string root, string? kernelPath, bool dryRun)
    {
        var file = Path.Combine(root, "AGENTS.md");
        var original = File.Exists(file) ? File.ReadAllText(file) : string.Empty;
        var newline = original.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var start = original.IndexOf(Begin, StringComparison.Ordinal);
        var end = start < 0 ? -1 : original.IndexOf(End, start + Begin.Length, StringComparison.Ordinal);
        if (start >= 0 && end < 0)
        {
            throw new InvalidOperationException("The Scout section in AGENTS.md has no closing marker.");
        }

        var relative = kernelPath is null ? null : Path.GetRelativePath(root, kernelPath).Replace('\\', '/');
        var section = relative is null ? string.Empty : string.Join(newline,
            Begin,
            "## Scout kernel",
            $"From the repository root, run `scout brief \"<task>\" --kernel \"{relative}\" --repository . --format compact` for an unfamiliar task.",
            $"Use `scout tree --kernel \"{relative}\"` for layout and `{relative}/KERNEL.md` for active rules. Run `scout check` to verify edits.",
            "Search project workflows, schema notes and rules with `scout knowledge query \"<topic>\"`.",
            $"Use `scout git --kernel \"{relative}\"` followed by the Git operation and arguments to refresh the kernel.",
            End);
        var updated = start >= 0
            ? original[..start] + section + original[(end + End.Length)..]
            : kernelPath is null ? original : original + (original.Length == 0 ? string.Empty : newline + newline) + section + newline;
        if (updated == original)
        {
            return [];
        }

        if (!dryRun)
        {
            File.WriteAllText(file, updated);
        }

        return [file];
    }
}
