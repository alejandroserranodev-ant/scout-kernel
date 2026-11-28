using System.Globalization;
using System.Text.RegularExpressions;
using Scout.Cli.Knowledge;
using Scout.Cli.Install;
using Scout.Cli.Rules;

namespace Scout.Cli.Commands;

internal static partial class KnowledgeCommand
{
    internal const string Verb = "knowledge";
    private const int DefaultResults = 8;
    private const int MaxResults = 30;
    private const int DisplayChars = 4000;
    private const int MaxSearchTerms = 24;
    private const CompareOptions SearchOptions = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    [GeneratedRegex(@"[\p{L}\p{M}\p{Nd}]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    internal static async Task<int> RunAsync(
        IReadOnlyList<string> arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        if (arguments.Count < 2 || arguments[0] is not ("add" or "query" or "show"))
        {
            return await UsageAsync(error).ConfigureAwait(false);
        }

        var command = arguments[0];
        var target = arguments[1];
        var allowedOptions = command switch
        {
            "add" => new[] { "--repository", "--kind", "--title", "--source", "--file" },
            "query" => ["--repository", "--kernel", "--kind", "--limit"],
            _ => ["--repository", "--kernel", "--offset"]
        };
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var replace = false;
        for (var index = 2; index < arguments.Count; index++)
        {
            var option = arguments[index];
            if (command == "add" && option == "--replace")
            {
                replace = true;
                continue;
            }

            if (!allowedOptions.Contains(option, StringComparer.Ordinal) || ++index >= arguments.Count ||
                !options.TryAdd(option, arguments[index]))
            {
                return await UsageAsync(error).ConfigureAwait(false);
            }
        }

        var repository = Path.GetFullPath(options.GetValueOrDefault("--repository") ?? Directory.GetCurrentDirectory());
        if (command == "add")
        {
            if (!options.TryGetValue("--kind", out var kind) || !options.TryGetValue("--title", out var title) ||
                !options.TryGetValue("--source", out var source) || !options.TryGetValue("--file", out var file))
            {
                return await UsageAsync(error).ConfigureAwait(false);
            }

            if (!Directory.Exists(repository))
            {
                throw new DirectoryNotFoundException($"No project directory at '{repository}'.");
            }

            var body = await File.ReadAllTextAsync(file, cancellationToken).ConfigureAwait(false);
            KnowledgeStore.Save(repository, new KnowledgeEntry(target, kind, title, source, body), replace);
            await output.WriteLineAsync($"Saved {KnowledgeStore.DirectoryPath}/{target}.json.").ConfigureAwait(false);
            var configured = ScoutSessionHooks.Resolve(repository, "codex") ?? ScoutSessionHooks.Resolve(repository, "claude");
            var defaultKernel = Path.TrimEndingDirectorySeparator(repository) + ".scout";
            var refreshKernel = configured is { } binding && Path.GetFullPath(binding.Repository) == repository
                ? binding.Kernel : defaultKernel;
            if (File.Exists(Path.Combine(refreshKernel, "manifest.json")))
            {
                int update;
                try
                {
                    update = await UpdateCommand.RunAsync(
                        [repository, "--output", refreshKernel], output, error, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or InvalidOperationException or RuleSchemaException)
                {
                    await error.WriteLineAsync($"The entry was saved, but the kernel refresh failed: {exception.Message}")
                        .ConfigureAwait(false);
                    return ExitCodes.Failure;
                }
                if (update != ExitCodes.Success)
                {
                    await error.WriteLineAsync("The entry was saved, but the kernel refresh failed. Run scout update.")
                        .ConfigureAwait(false);
                    return update;
                }
            }
            return ExitCodes.Success;
        }

        var kernel = options.GetValueOrDefault("--kernel");
        if (kernel is not null && (options.ContainsKey("--repository") || !File.Exists(Path.Combine(kernel, "manifest.json"))))
        {
            await error.WriteLineAsync("error: give an existing kernel directory or a repository, one at a time.").ConfigureAwait(false);
            return ExitCodes.Failure;
        }

        var entries = kernel is null ? KnowledgeStore.Load(repository) : KnowledgeStore.ReadSnapshot(kernel);
        if (command == "show")
        {
            var entry = entries.FirstOrDefault(candidate => candidate.Id == target);
            if (entry is null)
            {
                await error.WriteLineAsync("error: no knowledge entry with that id.").ConfigureAwait(false);
                return ExitCodes.Failure;
            }

            if (!TryNumber(options.GetValueOrDefault("--offset"), 0, 0, entry.Body.Length, out var offset))
            {
                return await UsageAsync(error).ConfigureAwait(false);
            }

            var count = Math.Min(DisplayChars, entry.Body.Length - offset);
            await output.WriteLineAsync(Describe(entry)).ConfigureAwait(false);
            await output.WriteLineAsync(entry.Body.Substring(offset, count)).ConfigureAwait(false);
            if (offset + count < entry.Body.Length)
            {
                await output.WriteLineAsync($"More text: repeat with --offset {offset + count}.").ConfigureAwait(false);
            }

            return ExitCodes.Success;
        }

        var terms = Words().Matches(target).Select(match => match.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxSearchTerms).ToArray();
        if (terms.Length == 0 || !TryNumber(options.GetValueOrDefault("--limit"), DefaultResults, 1, MaxResults, out var limit))
        {
            return await UsageAsync(error).ConfigureAwait(false);
        }

        var filter = options.GetValueOrDefault("--kind");
        var matches = entries.Where(entry => filter is null || entry.Kind == filter)
            .Select(entry => (Entry: entry, Score: Score(entry, terms)))
            .Where(hit => hit.Score > 0)
            .OrderByDescending(hit => hit.Score)
            .ThenBy(hit => hit.Entry.Id, StringComparer.Ordinal)
            .Take(limit)
            .ToArray();
        if (matches.Length == 0)
        {
            await output.WriteLineAsync("No matching project knowledge.").ConfigureAwait(false);
        }

        foreach (var match in matches)
        {
            await output.WriteLineAsync(Describe(match.Entry)).ConfigureAwait(false);
        }

        return ExitCodes.Success;
    }

    private static int Score(KnowledgeEntry entry, string[] terms)
    {
        var labels = $"{entry.Id} {entry.Kind} {entry.Title} {entry.Source}";
        var compare = CultureInfo.InvariantCulture.CompareInfo;
        return terms.Sum(term => compare.IndexOf(labels, term, SearchOptions) >= 0 ? 3
            : compare.IndexOf(entry.Body, term, SearchOptions) >= 0 ? 1 : 0);
    }

    private static string Describe(KnowledgeEntry entry) =>
        $"[{entry.Kind}] {entry.Id}  {entry.Title}  ({entry.Source})";

    private static bool TryNumber(string? text, int fallback, int min, int max, out int value)
    {
        value = fallback;
        return text is null ||
            (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value >= min && value <= max);
    }

    private static async Task<int> UsageAsync(TextWriter error)
    {
        await error.WriteLineAsync("usage: scout knowledge add <id> --kind <kind> --title <title> --source <reference> --file <path> [--repository <path>] [--replace]")
            .ConfigureAwait(false);
        await error.WriteLineAsync("       scout knowledge query \"<terms>\" [--kind <kind>] [--limit <n>] [--repository <path> | --kernel <path>]")
            .ConfigureAwait(false);
        await error.WriteLineAsync("       scout knowledge show <id> [--offset <characters>] [--repository <path> | --kernel <path>]")
            .ConfigureAwait(false);
        return ExitCodes.Usage;
    }
}
