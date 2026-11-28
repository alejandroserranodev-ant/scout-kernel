using System.Globalization;
using System.Text.Json;
using Scout.Core.Kernel;

namespace Scout.Cli.Commands;

internal static class TreeCommand
{
    internal const string Verb = "tree";
    private const int DefaultDepth = 2;
    private const int MaxDepth = 16;
    private const int DefaultLimit = 40;
    private const int MaxLimit = 200;

    internal static async Task<int> RunAsync(
        IReadOnlyList<string> arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        string? kernel = null;
        string? directory = null;
        var depth = DefaultDepth;
        var limit = DefaultLimit;
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            switch (argument)
            {
                case "--kernel" when index + 1 < arguments.Count:
                    kernel = arguments[++index];
                    break;
                case "--depth" when index + 1 < arguments.Count && TryReadNumber(arguments[index + 1], MaxDepth, out depth):
                    index++;
                    break;
                case "--limit" when index + 1 < arguments.Count && TryReadNumber(arguments[index + 1], MaxLimit, out limit):
                    index++;
                    break;
                default:
                    if (argument.StartsWith('-') || directory is not null)
                    {
                        return await UsageAsync(error).ConfigureAwait(false);
                    }

                    directory = argument;
                    break;
            }
        }

        directory = (directory ?? ".").Replace('\\', '/').TrimEnd('/');
        if (string.IsNullOrWhiteSpace(kernel) || directory.Length == 0 ||
            (directory != "." && directory.Split('/').Any(segment => segment is "" or "." or ".." || segment.Contains(':'))))
        {
            return await UsageAsync(error).ConfigureAwait(false);
        }

        var inventory = Path.Combine(Path.GetFullPath(kernel), KernelTree.RelativePath);
        if (!File.Exists(inventory))
        {
            await error.WriteLineAsync("error: this kernel has no file tree. Run scout update for the project.")
                .ConfigureAwait(false);
            return ExitCodes.Failure;
        }

        await using var stream = File.OpenRead(inventory);
        var paths = await JsonSerializer.DeserializeAsync<string[]>(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var prefix = directory == "." ? string.Empty : directory + "/";
        var entries = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in paths ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var relative = path[prefix.Length..];
            var slash = relative.IndexOf('/');
            for (var level = 1; level <= depth; level++)
            {
                entries.Add(slash < 0 ? relative : relative[..(slash + 1)]);
                if (slash < 0)
                {
                    break;
                }

                slash = relative.IndexOf('/', slash + 1);
            }
        }

        if (entries.Count == 0 && directory != ".")
        {
            await error.WriteLineAsync($"error: no indexed directory '{Display(directory)}'.").ConfigureAwait(false);
            return ExitCodes.Failure;
        }

        await output.WriteLineAsync(Display(directory) + "/").ConfigureAwait(false);
        foreach (var entry in entries.Take(limit))
        {
            var nameStart = entry.TrimEnd('/').LastIndexOf('/') + 1;
            var indentation = entry[..nameStart].Count(character => character == '/');
            await output.WriteLineAsync(new string(' ', indentation * 2 + 2) + Display(entry[nameStart..]))
                .ConfigureAwait(false);
        }

        if (entries.Count > limit)
        {
            await output.WriteLineAsync($"… {entries.Count - limit} more entries. Narrow the directory or raise --limit.")
                .ConfigureAwait(false);
        }

        return ExitCodes.Success;
    }

    private static string Display(string value) => string.Concat(value.Select(character => char.IsControl(character) ? '?' : character));

    private static bool TryReadNumber(string text, int maximum, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0 && value <= maximum;

    private static async Task<int> UsageAsync(TextWriter error)
    {
        await error.WriteLineAsync($"usage: scout tree [directory] --kernel <path> [--depth 1-{MaxDepth}] [--limit 1-{MaxLimit}]")
            .ConfigureAwait(false);
        return ExitCodes.Usage;
    }
}
