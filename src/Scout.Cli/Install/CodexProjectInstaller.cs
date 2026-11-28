using System.Text.Json;
using System.Text.Json.Nodes;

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
            $"Scout runs on session start and each prompt. Use its context automatically. If context is absent for a project task, run `scout brief \"<task>\" --kernel \"{relative}\" --repository . --format compact`.",
            "Use tree for layout, read for exact source, knowledge query for project records, neighbors and impact for dependencies, and check to verify edits.",
            $"The kernel index is `{relative}/KERNEL.md`.",
            $"Use `scout git --kernel \"{relative}\"` followed by the Git operation and arguments to refresh the kernel.",
            End);
        var updated = start >= 0
            ? original[..start] + section + original[(end + End.Length)..]
            : kernelPath is null ? original : original + (original.Length == 0 ? string.Empty : newline + newline) + section + newline;
        var configDirectory = Path.Combine(root, ".codex");
        var hooksPath = Path.Combine(configDirectory, "hooks.json");
        var hooks = File.Exists(hooksPath)
            ? JsonNode.Parse(File.ReadAllText(hooksPath)) as JsonObject
                ?? throw new InvalidOperationException("Expected a JSON object in the project hooks file.")
            : new JsonObject();
        var touched = new List<string>();
        if (ScoutSessionHooks.Configure(hooks, "codex", install: kernelPath is not null))
        {
            touched.Add(hooksPath);
            if (!dryRun)
            {
                Directory.CreateDirectory(configDirectory);
                File.WriteAllText(hooksPath, hooks.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            }
        }

        touched.AddRange(ScoutSessionHooks.SaveBinding(configDirectory, kernelPath, dryRun));
        if (updated != original)
        {
            touched.Add(file);
            if (!dryRun)
            {
                File.WriteAllText(file, updated);
            }
        }

        return touched.ToArray();
    }
}
