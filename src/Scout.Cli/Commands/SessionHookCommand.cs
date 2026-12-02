using System.Text.Json;
using Scout.Cli.Install;

namespace Scout.Cli.Commands;

internal static class SessionHookCommand
{
    internal const string Verb = "session-hook";
    private const int MaxPromptChars = 2048;
    private const int MaxContextLineChars = 400;
    private const int SearchCandidateLimit = 8;
    private const int MaxDistinctPaths = 3;
    private const string ProjectTools = "Use Scout as part of normal project work. Use brief or query to locate code, tree for layout, read for exact source, knowledge for project records, neighbors and impact for dependencies, and check to verify changes. Open only relevant results.";

    internal static async Task<int> RunAsync(
        IReadOnlyList<string> arguments, TextReader input, TextWriter output, CancellationToken cancellationToken)
    {
        if (arguments.Count != 1 || arguments[0] is not ("codex" or "claude"))
        {
            return ExitCodes.Usage;
        }

        try
        {
            using var document = JsonDocument.Parse(await input.ReadToEndAsync(cancellationToken).ConfigureAwait(false));
            var payload = document.RootElement;
            var eventName = payload.GetProperty("hook_event_name").GetString();
            var cwd = payload.GetProperty("cwd").GetString();
            if (cwd is null || ScoutSessionHooks.Resolve(cwd, arguments[0]) is not { } binding)
            {
                return ExitCodes.Success;
            }

            var context = eventName switch
            {
                ScoutSessionHooks.SessionStart => SessionContext(binding.Kernel),
                ScoutSessionHooks.UserPromptSubmit when payload.TryGetProperty("prompt", out var prompt) =>
                    await ContextAndPlanAsync(prompt.GetString(), binding.Repository, binding.Kernel, cancellationToken).ConfigureAwait(false),
                ScoutSessionHooks.PostToolUse =>
                    await ReviewForEditAsync(payload, binding.Repository, binding.Kernel, cancellationToken).ConfigureAwait(false),
                _ => string.Empty
            };
            if (context.Length > 0)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    hookSpecificOutput = new { hookEventName = eventName, additionalContext = context }
                })).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Hook failures must leave the host free to continue the turn.
        }

        return ExitCodes.Success;
    }

    private const int MinimumPlanWords = 6;
    private const string KernelManifest = "manifest.json";
    private const string NoMatchesPointer = "Scout: no matches";

    /// <summary>The compact pointers of every prompt, and for a task-sized prompt the full plan after them.</summary>
    private static async Task<string> ContextAndPlanAsync(string? prompt, string repository, string kernel, CancellationToken cancellationToken)
    {
        var pointers = await ContextForPromptAsync(prompt, repository, kernel, cancellationToken).ConfigureAwait(false);
        var plan = string.Empty;
        try
        {
            plan = await PlanForPromptAsync(prompt, repository, kernel, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException or System.Text.Json.JsonException)
        {
            // A plan that cannot be built must not take the compact pointers down with it.
        }

        // "No matches" from the compact search would contradict a plan that found its answer through history and meaning.
        if (plan.Length > 0 && pointers.StartsWith(NoMatchesPointer, StringComparison.Ordinal))
        {
            return plan;
        }

        return plan.Length == 0 ? pointers : pointers.Length == 0 ? plan : pointers + "\n\n" + plan;
    }

    private const int PlanBudgetTokens = 1500;

    /// <summary>The plan of a task, pushed with the prompt so the agent starts with the files, precedent, reuse, rules and contracts instead of searching for them.</summary>
    private static async Task<string> PlanForPromptAsync(string? prompt, string repository, string kernel, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(prompt) || prompt.TrimStart().StartsWith('/') || !File.Exists(Path.Combine(kernel, KernelManifest))
            || prompt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length < MinimumPlanWords)
        {
            return string.Empty;
        }

        var task = prompt.Trim();
        task = task[..Math.Min(task.Length, MaxPromptChars)];
        using var search = Scout.Cli.Workspace.WorkspaceSearch.Open(kernel) ?? await BuildAndOpenAsync(repository, kernel, cancellationToken).ConfigureAwait(false);
        var query = await Scout.Cli.Workspace.WorkspaceVectors.EmbedQueryAsync(kernel, task, cancellationToken).ConfigureAwait(false);
        var plan = Scout.Cli.Workspace.PackBuilder.Build(repository, kernel, search, task, PlanBudgetTokens, null, query);
        await Scout.Cli.Workspace.Ledger.RecordAsync(kernel, "plan", plan.Length, cancellationToken).ConfigureAwait(false);
        return plan;
    }

    private static async Task<Scout.Cli.Workspace.WorkspaceSearch> BuildAndOpenAsync(string repository, string kernel, CancellationToken cancellationToken)
    {
        await Scout.Cli.Workspace.WorkspaceIndexBuilder.BuildAsync(repository, kernel, cancellationToken: cancellationToken).ConfigureAwait(false);
        Scout.Cli.Workspace.BackgroundIndex.StartEmbeddings(repository, kernel);
        return Scout.Cli.Workspace.WorkspaceSearch.Open(kernel) ?? throw new InvalidOperationException("The workspace index could not be built.");
    }

    /// <summary>What matters about the file the agent just edited; nothing at all when the edit raises no concern.</summary>
    private static async Task<string> ReviewForEditAsync(JsonElement payload, string repository, string kernel, CancellationToken cancellationToken)
    {
        if (!payload.TryGetProperty("tool_input", out var input) || !input.TryGetProperty("file_path", out var file) || file.GetString() is not { Length: > 0 } path)
        {
            return string.Empty;
        }

        var relative = Path.GetRelativePath(repository, Path.GetFullPath(path, repository)).Replace('\\', '/');
        if (relative.StartsWith("..", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        var findings = await Scout.Cli.Workspace.ReviewEngine.ReviewFileAsync(repository, kernel, relative, cancellationToken).ConfigureAwait(false);
        if (findings.Count == 0)
        {
            return string.Empty;
        }

        await Scout.Cli.Workspace.Ledger.RecordAsync(kernel, "review:" + string.Join(',', findings.Select(finding => finding.Kind).Distinct()), findings.Sum(finding => finding.Message.Length), cancellationToken).ConfigureAwait(false);
        return "Scout review of your last edit:\n" + string.Join('\n', findings.Select(finding => "- " + finding.Message));
    }

    private static string SessionContext(string kernel)
    {
        var context = $"Scout project kernel: {Quote(kernel)}. {ProjectTools}";
        return File.Exists(Path.Combine(kernel, "conventions", "reference.md"))
            ? context + " When project conventions are unavailable, consult conventions/reference.md in the kernel for suggested practices."
            : context;
    }

    private static async Task<string> ContextForPromptAsync(
        string? prompt, string repository, string kernel, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return string.Empty;
        }

        var task = prompt.Trim();
        task = task[..Math.Min(task.Length, MaxPromptChars)];
        if (task.StartsWith('-'))
        {
            task = "Task: " + task;
        }

        using var brief = new StringWriter();
        using var briefError = new StringWriter();
        var code = await BriefCommand.RunAsync(
            [task, "--kernel", kernel, "--repository", repository, "--json", "--limit",
                SearchCandidateLimit.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            brief, briefError, cancellationToken).ConfigureAwait(false);
        var lines = new List<string>();
        if (briefError.ToString().Contains("notice:", StringComparison.Ordinal))
        {
            lines.Add("Scout semantic search unavailable; results use lexical search.");
        }
        if (code != ExitCodes.Success)
        {
            return "Scout search is unavailable. Inspect project instructions and source directly, and refresh the kernel.";
        }

        if (code == ExitCodes.Success)
        {
            using var result = JsonDocument.Parse(brief.ToString());
            var root = result.RootElement;
            var sites = root.GetProperty("Sites").EnumerateArray()
                .Where(site => !string.IsNullOrEmpty(site.GetProperty("RelativePath").GetString()))
                .GroupBy(site => site.GetProperty("RelativePath").GetString()!, StringComparer.Ordinal)
                .Take(MaxDistinctPaths)
                .Select(group =>
                {
                    var site = group.First();
                    var line = site.GetProperty("Line");
                    var address = site.GetProperty("RelativePath").GetString() + (line.ValueKind == JsonValueKind.Number ? ":" + line : "");
                    return Quote(address) + (group.Any(item => item.GetProperty("Stale").GetBoolean()) ? " (stale)" : "");
                }).ToArray();
            if (sites.Length > 0)
            {
                lines.Add("Scout: " + string.Join(", ", sites));
            }
            else
            {
                lines.Add("Scout: no matches. Search source and project instructions.");
            }

            var rules = root.GetProperty("Rules").EnumerateArray().Select(rule => Quote(rule.GetProperty("Id").GetString())).ToArray();
            if (rules.Length > 0)
            {
                lines.Add("Rules: " + string.Join(", ", rules) + ". Read before editing.");
            }
            else if (root.GetProperty("RulesStatus").GetString() is { } status &&
                (status.StartsWith("Rules could not be read", StringComparison.Ordinal) ||
                 status.StartsWith("Repository unavailable", StringComparison.Ordinal)))
            {
                lines.Add("Scout could not determine applicable rules. Inspect project instructions.");
            }
        }

        return string.Join('\n', lines.Select(line =>
            line.Length <= MaxContextLineChars ? line : line[..(MaxContextLineChars - 1)] + "…"));
    }

    private static string Quote(string? value) => JsonSerializer.Serialize(value ?? string.Empty);
}
