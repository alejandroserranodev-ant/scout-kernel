using System.Globalization;
using System.Text.Json;
using Scout.Cli.Workspace;

namespace Scout.Cli.Commands;

/// <summary>
/// <c>scout index &lt;repository&gt; --kernel &lt;path&gt;</c> builds the workspace index (every file's words, the repository's history);
/// <c>scout locate "&lt;task&gt;" --kernel &lt;path&gt;</c> answers which files the task touches, and which past work resembles it.
/// </summary>
internal static class WorkspaceCommand
{
    internal const string IndexVerb = "index";
    internal const string LocateVerb = "locate";
    internal const string ReviewVerb = "review";
    internal const string StatsVerb = "stats";

    private const int DefaultLimit = 10;

    internal static async Task<int> RunIndexAsync(
        IReadOnlyList<string> arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var parsed = Parse(arguments);
        if (parsed.Positional is not { } repository || parsed.Kernel is not { } kernel)
        {
            await error.WriteLineAsync("usage: scout index <repository> --kernel <path> [--embeddings auto|none|ollama[:<model>]]").ConfigureAwait(false);
            return ExitCodes.Usage;
        }

        var summary = await WorkspaceIndexBuilder.BuildAsync(
            Path.GetFullPath(repository), Path.GetFullPath(kernel), parsed.Embeddings, message => error.WriteLine(message), cancellationToken).ConfigureAwait(false);
        if (parsed.ReleaseLock)
        {
            BackgroundIndex.Release(Path.GetFullPath(kernel));
        }

        await output.WriteLineAsync(
            $"Workspace index: {summary.Files} files, {summary.Commits} commits{(summary.HasGit ? string.Empty : " (not a git repository: no history)")}; " +
            (summary.Vectors > 0 ? $"{summary.Vectors} vectors by {summary.Model}." : "no vectors (lexical and history only)."))
            .ConfigureAwait(false);
        return ExitCodes.Success;
    }

    internal static async Task<int> RunLocateAsync(
        IReadOnlyList<string> arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var parsed = Parse(arguments);
        if (parsed.Positional is not { } task || parsed.Kernel is not { } kernel)
        {
            await error.WriteLineAsync("usage: scout locate \"<task>\" --kernel <path> [--limit <n>] [--json] [--exclude-commit <hash>]").ConfigureAwait(false);
            return ExitCodes.Usage;
        }

        using var search = WorkspaceSearch.Open(Path.GetFullPath(kernel));
        if (search is null)
        {
            await error.WriteLineAsync("error: the kernel has no workspace index; run `scout index <repository> --kernel <path>`.").ConfigureAwait(false);
            return ExitCodes.Failure;
        }

        var query = parsed.NoEmbeddings ? null : await WorkspaceVectors.EmbedQueryAsync(Path.GetFullPath(kernel), task, cancellationToken).ConfigureAwait(false);
        var location = search.Locate(task, parsed.Limit, parsed.ExcludeCommit, query);
        if (parsed.Json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                Sites = location.Files.Select(file => new { RelativePath = file.Path, file.Score, file.Why }),
                SimilarTasks = location.Tasks.Select(similar => new { similar.Hash, similar.Subject, similar.Files })
            })).ConfigureAwait(false);
            return ExitCodes.Success;
        }

        foreach (var file in location.Files)
        {
            await output.WriteLineAsync($"{file.Path}  ({string.Join("; ", file.Why)})").ConfigureAwait(false);
        }

        foreach (var similar in location.Tasks.Take(3))
        {
            await output.WriteLineAsync($"similar: {similar.Hash[..8]} {similar.Subject} -> {string.Join(", ", similar.Files)}").ConfigureAwait(false);
        }

        return ExitCodes.Success;
    }

    internal static async Task<int> RunReviewAsync(
        IReadOnlyList<string> arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var parsed = Parse(arguments);
        if (parsed.Positional is not { } file || parsed.Kernel is not { } kernel || parsed.Repository is not { } repository)
        {
            await error.WriteLineAsync("usage: scout review <file> --kernel <path> --repository <path>").ConfigureAwait(false);
            return ExitCodes.Usage;
        }

        var root = Path.GetFullPath(repository);
        var relative = Path.GetRelativePath(root, Path.GetFullPath(file, root)).Replace('\\', '/');
        var findings = await ReviewEngine.ReviewFileAsync(root, Path.GetFullPath(kernel), relative, cancellationToken).ConfigureAwait(false);
        foreach (var finding in findings)
        {
            await output.WriteLineAsync($"[{finding.Kind}] {finding.Message}").ConfigureAwait(false);
        }

        return ExitCodes.Success;
    }

    internal static async Task<int> RunStatsAsync(IReadOnlyList<string> arguments, TextWriter output, TextWriter error)
    {
        if (Parse(arguments).Kernel is not { } kernel)
        {
            await error.WriteLineAsync("usage: scout stats --kernel <path>").ConfigureAwait(false);
            return ExitCodes.Usage;
        }

        var summary = Ledger.Summarize(Path.GetFullPath(kernel));
        await output.WriteLineAsync(
            $"plans pushed: {summary.Plans}; edit reviews with findings: {summary.Reviews}; text injected: ~{Ledger.Tokens(summary.InjectedChars)} tokens").ConfigureAwait(false);
        foreach (var (kind, count) in summary.FindingKinds)
        {
            await output.WriteLineAsync($"  {kind}: {count}").ConfigureAwait(false);
        }

        return ExitCodes.Success;
    }

    private sealed record Arguments(string? Positional, string? Kernel, int Limit, bool Json, string? ExcludeCommit, string? Repository, string Embeddings, bool ReleaseLock, bool NoEmbeddings);

    private static Arguments Parse(IReadOnlyList<string> arguments)
    {
        string? positional = null, kernel = null, exclude = null, repository = null;
        var embeddings = WorkspaceVectors.AutomaticModel;
        var releaseLock = false;
        var noEmbeddings = false;
        var limit = DefaultLimit;
        var json = false;
        for (var index = 0; index < arguments.Count; index++)
        {
            switch (arguments[index])
            {
                case "--kernel" when index + 1 < arguments.Count:
                    kernel = arguments[++index];
                    break;
                case "--repository" when index + 1 < arguments.Count:
                    repository = arguments[++index];
                    break;
                case "--exclude-commit" when index + 1 < arguments.Count:
                    exclude = arguments[++index];
                    break;
                case "--limit" when index + 1 < arguments.Count && int.TryParse(arguments[index + 1], CultureInfo.InvariantCulture, out var parsed) && parsed > 0:
                    limit = parsed;
                    index++;
                    break;
                case "--embeddings" when index + 1 < arguments.Count:
                    embeddings = arguments[++index];
                    break;
                case "--no-embeddings":
                    noEmbeddings = true;
                    break;
                case "--release-lock":
                    releaseLock = true;
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    positional ??= arguments[index];
                    break;
            }
        }

        return new Arguments(positional, kernel, limit, json, exclude, repository, embeddings, releaseLock, noEmbeddings);
    }
}
