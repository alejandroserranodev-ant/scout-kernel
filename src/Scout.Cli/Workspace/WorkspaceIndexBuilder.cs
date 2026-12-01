using System.Globalization;
using Microsoft.Data.Sqlite;
using Scout.Core.Retrieval;

namespace Scout.Cli.Workspace;

/// <summary>What one build of the workspace index holds.</summary>
internal sealed record WorkspaceBuildSummary(int Files, int Commits, bool HasGit, int Vectors, string? Model);

/// <summary>
/// Builds <c>retrieval/workspace.db</c> inside a kernel: the words of every file of the repository, ranked full text, and the repository's own
/// history (each commit's subject and the files it touched). The history is what a plain search cannot see: which files changed together
/// for work like the task at hand. It is derived data, rebuilt from the repository, and it never changes the kernel's own index.
/// </summary>
internal static class WorkspaceIndexBuilder
{
    internal const string RelativePath = "retrieval/workspace.db";

    private const int MaxIndexedChars = 400_000;
    private const long MaxFileBytes = 2 * 1024 * 1024;
    private const int BinaryProbeBytes = 4096;
    private const int MaxCommits = 3000;
    private const int MaxCommitBodyChars = 600;
    private const char CommitStart = '\u0001';
    private const char FieldSeparator = '\u0002';
    private const char CommitEnd = '\u0003';
    private const string Tokenizer = "tokenize='porter unicode61 remove_diacritics 2'";

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", "dist", "build", ".next", ".venv", "__pycache__", "coverage"
    };

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".ico", ".pdf", ".zip", ".gz", ".tgz", ".7z", ".exe", ".dll", ".pdb", ".woff",
        ".woff2", ".ttf", ".otf", ".mp3", ".mp4", ".mov", ".db", ".sqlite", ".lock", ".map"
    };

    internal static async Task<WorkspaceBuildSummary> BuildAsync(
        string repository, string kernel, string embeddings = WorkspaceVectors.NoModel, Action<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var databasePath = Path.Combine(kernel, WorkspaceIndexBuilder.RelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        File.Delete(databasePath);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString());
        connection.Open();
        Execute(connection, $"""
            CREATE VIRTUAL TABLE files USING fts5(path UNINDEXED, name, body, {Tokenizer});
            CREATE VIRTUAL TABLE commits USING fts5(subject, body, hash UNINDEXED, original UNINDEXED, {Tokenizer});
            CREATE TABLE known_files(path TEXT PRIMARY KEY);
            CREATE VIRTUAL TABLE symbols USING fts5(words, name UNINDEXED, kind UNINDEXED, path UNINDEXED, line UNINDEXED, signature UNINDEXED, exported UNINDEXED, {Tokenizer});
            CREATE TABLE commit_files(hash TEXT NOT NULL, path TEXT NOT NULL, added INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX commit_files_path ON commit_files(path);
            CREATE INDEX commit_files_hash ON commit_files(hash);
            """);

        using var transaction = connection.BeginTransaction();
        var paths = await ListFilesAsync(repository, cancellationToken).ConfigureAwait(false);
        var files = 0;
        foreach (var relative in paths)
        {
            var text = ReadText(Path.Combine(repository, relative));
            var path = relative.Replace('\\', '/');
            using (var insert = connection.CreateCommand())
            {
                insert.CommandText = "INSERT INTO files(path, name, body) VALUES ($p, $n, $b)";
                insert.Parameters.AddWithValue("$p", path);
                insert.Parameters.AddWithValue("$n", Words(path));
                insert.Parameters.AddWithValue("$b", Words(text));
                insert.ExecuteNonQuery();
            }

            Insert(connection, "INSERT INTO known_files(path) VALUES ($a)", path, null);
            if (text is not null)
            {
                IndexOutline(connection, path, text);
            }
            files++;
        }

        var (commits, hasGit) = await IndexHistoryAsync(connection, repository, cancellationToken).ConfigureAwait(false);
        transaction.Commit();
        ReviewEngine.ForgetSeen(kernel);
        connection.Close();
        var model = await WorkspaceVectors.ChooseAsync(embeddings, cancellationToken).ConfigureAwait(false);
        var vectors = await WorkspaceVectors.BuildAsync(repository, kernel, model, progress, cancellationToken).ConfigureAwait(false);
        return new WorkspaceBuildSummary(files, commits, hasGit, vectors, vectors > 0 ? model?.ModelId : null);
    }

    private static void IndexOutline(SqliteConnection connection, string path, string text)
    {
        foreach (var entry in FileOutline.Of(path, text))
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO symbols(words, name, kind, path, line, signature, exported) VALUES ($w, $n, $k, $p, $l, $s, $e)";
            insert.Parameters.AddWithValue("$w", Words(entry.Kind == "text" ? entry.Signature : entry.Name));
            insert.Parameters.AddWithValue("$n", entry.Name);
            insert.Parameters.AddWithValue("$k", entry.Kind);
            insert.Parameters.AddWithValue("$p", path);
            insert.Parameters.AddWithValue("$l", entry.Line);
            insert.Parameters.AddWithValue("$s", entry.Signature);
            insert.Parameters.AddWithValue("$e", entry.Exported ? 1 : 0);
            insert.ExecuteNonQuery();
        }
    }

    private static string Words(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : string.Join(' ', IdentifierTokenizer.Tokenize(text));

    private static async Task<(int Commits, bool HasGit)> IndexHistoryAsync(
        SqliteConnection connection, string repository, CancellationToken cancellationToken)
    {
        var log = await GitProcess.RunAsync(
            repository,
            ["log", "--no-merges", "-n", MaxCommits.ToString(CultureInfo.InvariantCulture), "--name-status",
                $"--format={CommitStart}%H{FieldSeparator}%s{FieldSeparator}%b{CommitEnd}"],
            cancellationToken).ConfigureAwait(false);
        if (log is null)
        {
            return (0, false);
        }

        var commits = 0;
        foreach (var chunk in log.Split(CommitStart, StringSplitOptions.RemoveEmptyEntries))
        {
            var end = chunk.IndexOf(CommitEnd, StringComparison.Ordinal);
            var header = chunk[..(end < 0 ? chunk.Length : end)].Split(FieldSeparator);
            if (header.Length < 3)
            {
                continue;
            }

            var body = header[2].Length > MaxCommitBodyChars ? header[2][..MaxCommitBodyChars] : header[2];
            using (var insert = connection.CreateCommand())
            {
                insert.CommandText = "INSERT INTO commits(subject, body, hash, original) VALUES ($s, $b, $h, $o)";
                insert.Parameters.AddWithValue("$s", Words(header[1]));
                insert.Parameters.AddWithValue("$b", Words(body));
                insert.Parameters.AddWithValue("$h", header[0]);
                insert.Parameters.AddWithValue("$o", header[1]);
                insert.ExecuteNonQuery();
            }

            foreach (var change in (end < 0 ? string.Empty : chunk[(end + 1)..]).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                // "A<TAB>path", "M<TAB>path", "R087<TAB>old<TAB>new": the status letter first, the path last.
                var parts = change.Split('\t');
                if (parts.Length < 2)
                {
                    continue;
                }

                using var insertFile = connection.CreateCommand();
                insertFile.CommandText = "INSERT INTO commit_files(hash, path, added) VALUES ($h, $p, $a)";
                insertFile.Parameters.AddWithValue("$h", header[0]);
                insertFile.Parameters.AddWithValue("$p", parts[^1]);
                insertFile.Parameters.AddWithValue("$a", parts[0][0] == 'A' ? 1 : 0);
                insertFile.ExecuteNonQuery();
            }

            commits++;
        }

        return (commits, true);
    }

    private static async Task<IReadOnlyList<string>> ListFilesAsync(string repository, CancellationToken cancellationToken)
    {
        var listed = await GitProcess.RunAsync(repository, ["ls-files", "-z", "--cached", "--others", "--exclude-standard"], cancellationToken)
            .ConfigureAwait(false);
        var relative = listed is not null
            ? listed.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            : Directory.EnumerateFiles(repository, "*", SearchOption.AllDirectories)
                .Select(file => Path.GetRelativePath(repository, file))
                .Where(file => !file.Split(Path.DirectorySeparatorChar).Any(SkippedDirectories.Contains))
                .ToArray();
        return relative
            .Where(file => File.Exists(Path.Combine(repository, file)) && !BinaryExtensions.Contains(Path.GetExtension(file)))
            .OrderBy(file => file, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>The leading text of a file, or nothing when it is too large, binary or unreadable (its path is still indexed).</summary>
    private static string? ReadText(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxFileBytes)
            {
                return null;
            }

            var bytes = File.ReadAllBytes(path);
            if (bytes.AsSpan(0, Math.Min(BinaryProbeBytes, bytes.Length)).Contains((byte)0))
            {
                return null;
            }

            var text = System.Text.Encoding.UTF8.GetString(bytes);
            return text.Length > MaxIndexedChars ? text[..MaxIndexedChars] : text;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void Insert(SqliteConnection connection, string sql, string first, string? second)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$a", first);
        if (sql.Contains("$b", StringComparison.Ordinal))
        {
            command.Parameters.AddWithValue("$b", second ?? string.Empty);
        }

        command.ExecuteNonQuery();
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
