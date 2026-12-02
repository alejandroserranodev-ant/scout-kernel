namespace Scout.Cli.Workspace;

/// <summary>
/// Rebuilds the workspace index after a compile or update, which replaces the whole kernel directory: the words and history at once (seconds),
/// the vectors in a separate process (the cache of already embedded text makes that minutes, not the first-time hour).
/// </summary>
internal static class WorkspaceRefresh
{
    internal static async Task RunAsync(string repositoryRoot, string kernel, TextWriter output, CancellationToken cancellationToken)
    {
        try
        {
            var summary = await WorkspaceIndexBuilder.BuildAsync(repositoryRoot, kernel, cancellationToken: cancellationToken).ConfigureAwait(false);
            BackgroundIndex.StartEmbeddings(repositoryRoot, kernel);
            await output.WriteLineAsync($"Workspace index: {summary.Files} files, {summary.Commits} commits; vectors are being added in the background.").ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
        {
            await output.WriteLineAsync($"Workspace index skipped: {exception.Message}").ConfigureAwait(false);
        }
    }
}
