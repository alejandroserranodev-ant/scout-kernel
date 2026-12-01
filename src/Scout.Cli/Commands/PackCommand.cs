using System.Globalization;
using Scout.Cli.Workspace;

namespace Scout.Cli.Commands;

/// <summary>
/// <c>scout pack "&lt;task&gt;"</c> prints the plan of a task (where to edit, precedent, what to reuse, rules, contracts, how to verify, a digest);
/// <c>scout digest &lt;file&gt;</c> prints one file reduced to its declarations with line numbers.
/// </summary>
internal static class PackCommand
{
    internal const string PackVerb = "pack";
    internal const string DigestVerb = "digest";

    private const int DigestEntries = 80;
    private const int DigestChars = 6000;

    internal static async Task<int> RunPackAsync(IReadOnlyList<string> arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        string? task = null, kernel = null, repository = null, exclude = null;
        var budget = PackBuilder.DefaultBudgetTokens;
        for (var index = 0; index < arguments.Count; index++)
        {
            switch (arguments[index])
            {
                case "--kernel" when index + 1 < arguments.Count: kernel = arguments[++index]; break;
                case "--repository" when index + 1 < arguments.Count: repository = arguments[++index]; break;
                case "--exclude-commit" when index + 1 < arguments.Count: exclude = arguments[++index]; break;
                case "--budget" when index + 1 < arguments.Count && int.TryParse(arguments[index + 1], CultureInfo.InvariantCulture, out var parsed) && parsed > 0:
                    budget = parsed;
                    index++;
                    break;
                default: task ??= arguments[index]; break;
            }
        }

        if (task is null || kernel is null || repository is null)
        {
            await error.WriteLineAsync("usage: scout pack \"<task>\" --kernel <path> --repository <path> [--budget <tokens>]").ConfigureAwait(false);
            return ExitCodes.Usage;
        }

        repository = Path.GetFullPath(repository);
        kernel = Path.GetFullPath(kernel);
        var search = WorkspaceSearch.Open(kernel);
        if (search is null)
        {
            await WorkspaceIndexBuilder.BuildAsync(repository, kernel, cancellationToken: cancellationToken).ConfigureAwait(false);
            BackgroundIndex.StartEmbeddings(repository, kernel);
            search = WorkspaceSearch.Open(kernel)!;
        }

        using (search)
        {
            var query = await WorkspaceVectors.EmbedQueryAsync(kernel, task, cancellationToken).ConfigureAwait(false);
            await output.WriteLineAsync(PackBuilder.Build(repository, kernel, search, task, budget, exclude, query)).ConfigureAwait(false);
        }

        return ExitCodes.Success;
    }

    internal static async Task<int> RunDigestAsync(IReadOnlyList<string> arguments, TextWriter output, TextWriter error)
    {
        string? file = null, repository = null;
        for (var index = 0; index < arguments.Count; index++)
        {
            if (arguments[index] == "--repository" && index + 1 < arguments.Count)
            {
                repository = arguments[++index];
            }
            else
            {
                file ??= arguments[index];
            }
        }

        if (file is null)
        {
            await error.WriteLineAsync("usage: scout digest <file> [--repository <path>]").ConfigureAwait(false);
            return ExitCodes.Usage;
        }

        var root = Path.GetFullPath(repository ?? Directory.GetCurrentDirectory());
        var text = PackBuilder.DigestOf(root, file.Replace('\\', '/'), DigestEntries, DigestChars);
        await output.WriteLineAsync(text.Length > 0 ? text : $"{file}: no outline (file not found or no recognised declarations).").ConfigureAwait(false);
        return text.Length > 0 ? ExitCodes.Success : ExitCodes.Failure;
    }
}
