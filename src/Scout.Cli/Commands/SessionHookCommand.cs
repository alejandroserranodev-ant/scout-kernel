using System.Text.Json;
using Scout.Cli.Install;

namespace Scout.Cli.Commands;

internal static class SessionHookCommand
{
    internal const string Verb = "session-hook";
    private const int MaxPromptChars = 2048;
    private const int MaxContextLineChars = 400;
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
                    await ContextForPromptAsync(prompt.GetString(), binding.Repository, binding.Kernel, cancellationToken).ConfigureAwait(false),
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
        const int siteLimit = 3;
        var code = await BriefCommand.RunAsync(
            [task, "--kernel", kernel, "--repository", repository, "--json", "--limit", siteLimit.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            brief, TextWriter.Null, cancellationToken).ConfigureAwait(false);
        var lines = new List<string>();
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
                .Select(site =>
                {
                    var line = site.GetProperty("Line");
                    var address = site.GetProperty("RelativePath").GetString() + (line.ValueKind == JsonValueKind.Number ? ":" + line : "");
                    return Quote(address) + (site.GetProperty("Stale").GetBoolean() ? " (changed since indexing)" : "");
                }).ToArray();
            if (sites.Length > 0)
            {
                lines.Add("Scout source pointers: " + string.Join(", ", sites));
            }
            else
            {
                lines.Add("Scout found no source pointers. Search the repository and inspect project instructions.");
            }

            var rules = root.GetProperty("Rules").EnumerateArray().Select(rule => Quote(rule.GetProperty("Id").GetString())).ToArray();
            if (rules.Length > 0)
            {
                lines.Add("Scout applicable rule ids: " + string.Join(", ", rules) + ". Read the rules before editing.");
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
