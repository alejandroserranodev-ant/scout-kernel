using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Scout.Cli.Workspace;

/// <summary>A file the task most likely touches, with the evidence that put it there.</summary>
internal sealed record LocatedFile(string Path, double Score, IReadOnlyList<string> Why);

/// <summary>A past piece of work that resembles the task, and the files it changed.</summary>
internal sealed record SimilarTask(string Hash, string Subject, IReadOnlyList<string> Files);

internal sealed record Location(IReadOnlyList<LocatedFile> Files, IReadOnlyList<SimilarTask> Tasks);

/// <summary>
/// Answers "which files does this task touch" from the workspace index: ranked full text over every file, and a vote of the files that
/// resembling past commits changed, fused by reciprocal rank so neither signal has to be calibrated against the other.
/// </summary>
internal sealed class WorkspaceSearch : IDisposable
{
    private const int FusionConstant = 60;
    // Tuned on the project's own history (tooling/bench/history-recall.mjs): full-text and word coverage carry the ranking; similar past work,
    // co-change and the project's habits complete it without displacing a direct match.
    private const double ContentWeight = 2.0;
    private const double HistoryWeight = 1.0;
    private const double CoverageWeight = 2.0;
    private const double CoChangeWeight = 0.3;
    private const double HabitWeight = 0.05;
    private const double HabitMinimumShare = 0.08;
    private const int CoChangeAnchors = 3;
    private const double CommonTermShare = 0.4;
    private const double NameFieldWeight = 10.0;
    private const double BodyFieldWeight = 1.0;
    private const double SubjectFieldWeight = 4.0;
    private const int ContentCandidates = 60;
    private const int HistoryCandidates = 10;
    private const int BulkCommitFiles = 60;

    private readonly SqliteConnection connection;

    private WorkspaceSearch(SqliteConnection connection) => this.connection = connection;

    internal static WorkspaceSearch? Open(string kernel)
    {
        var path = Path.Combine(kernel, WorkspaceIndexBuilder.RelativePath);
        if (!File.Exists(path))
        {
            return null;
        }

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        return new WorkspaceSearch(connection);
    }

    internal Location Locate(string task, int limit, string? excludeHash = null)
    {
        var words = QueryWords.From(task);
        if (words.Count == 0)
        {
            return new Location([], []);
        }

        var expression = QueryWords.MatchAny(words);
        var content = Ranked(
            $"SELECT path FROM files WHERE files MATCH $q ORDER BY bm25(files, 0.0, {Fmt(NameFieldWeight)}, {Fmt(BodyFieldWeight)}) LIMIT {ContentCandidates}",
            expression);
        var coverage = Coverage(words);
        var (tasks, votes) = History(expression, excludeHash);

        var fused = new Dictionary<string, (double Score, List<string> Why)>(StringComparer.Ordinal);
        Fuse(fused, content, ContentWeight, rank => $"text match, rank {rank}");
        Fuse(fused, coverage, CoverageWeight, rank => $"covers many of the task's words, rank {rank}");
        Fuse(fused, votes, HistoryWeight, rank => $"changed by similar past work, rank {rank}");
        var anchors = fused.OrderByDescending(entry => entry.Value.Score).Take(CoChangeAnchors).Select(entry => entry.Key).ToArray();
        Fuse(fused, CoChange(anchors, excludeHash), CoChangeWeight, rank => $"usually changes together with the files above, rank {rank}");
        Fuse(fused, Habit(excludeHash), HabitWeight, rank => $"touched by most changes in this project, rank {rank}");
        var files = fused
            .OrderByDescending(entry => entry.Value.Score).ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .Take(limit)
            .Select(entry => new LocatedFile(entry.Key, entry.Value.Score, entry.Value.Why))
            .ToArray();
        return new Location(files, tasks);
    }

    /// <summary>Files ranked by how many of the task's distinct words they contain, each word weighted by how rare it is in this repository.</summary>
    private List<string> Coverage(IReadOnlyList<string> words)
    {
        var total = Scalar("SELECT COUNT(*) FROM known_files");
        var score = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var word in words)
        {
            var matching = Ranked($"SELECT path FROM files WHERE files MATCH $q", QueryWords.MatchAny([word]));
            if (matching.Count == 0 || matching.Count > total * CommonTermShare)
            {
                continue;
            }

            var weight = Math.Log(1 + total / (double)matching.Count);
            foreach (var path in matching)
            {
                score[path] = score.GetValueOrDefault(path) + weight;
            }
        }

        return score.OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key, StringComparer.Ordinal)
            .Take(ContentCandidates).Select(entry => entry.Key).ToList();
    }

    /// <summary>Files that changed in the same commits as the anchors, scored by how often (share of the anchor's commits).</summary>
    private List<string> CoChange(IReadOnlyList<string> anchors, string? excludeHash)
    {
        var score = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var anchor in anchors)
        {
            var commits = CommitsOf(anchor, excludeHash);
            foreach (var hash in commits)
            {
                foreach (var file in FilesOf(hash))
                {
                    if (file != anchor && !anchors.Contains(file))
                    {
                        score[file] = score.GetValueOrDefault(file) + 1.0 / commits.Count;
                    }
                }
            }
        }

        return score.OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key, StringComparer.Ordinal).Take(ContentCandidates).Select(entry => entry.Key).ToList();
    }

    /// <summary>Files that most commits of this project touch (a handoff file, a task board): the project's own habit of what a change updates.</summary>
    private List<string> Habit(string? excludeHash)
    {
        var commits = Scalar("SELECT COUNT(DISTINCT hash) FROM commit_files");
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT cf.path FROM commit_files cf JOIN known_files k ON k.path = cf.path WHERE cf.hash <> $x
            GROUP BY cf.path HAVING COUNT(*) >= {Fmt(HabitMinimumShare)} * {Fmt(commits)} ORDER BY COUNT(*) DESC, cf.path LIMIT {ContentCandidates}
            """;
        command.Parameters.AddWithValue("$x", excludeHash ?? string.Empty);
        using var reader = command.ExecuteReader();
        var paths = new List<string>();
        while (reader.Read())
        {
            paths.Add(reader.GetString(0));
        }

        return paths;
    }

    private List<string> CommitsOf(string path, string? excludeHash)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT hash FROM commit_files WHERE path = $p AND hash <> $x
            AND hash IN (SELECT hash FROM commit_files GROUP BY hash HAVING COUNT(*) <= {BulkCommitFiles})
            """;
        command.Parameters.AddWithValue("$p", path);
        command.Parameters.AddWithValue("$x", excludeHash ?? string.Empty);
        using var reader = command.ExecuteReader();
        var hashes = new List<string>();
        while (reader.Read())
        {
            hashes.Add(reader.GetString(0));
        }

        return hashes;
    }

    private double Scalar(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToDouble(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static string Fmt(double value) => value.ToString(CultureInfo.InvariantCulture);

    private static void Fuse(Dictionary<string, (double Score, List<string> Why)> fused, IReadOnlyList<string> ranking, double weight, Func<int, string> why)
    {
        for (var index = 0; index < ranking.Count; index++)
        {
            var entry = fused.TryGetValue(ranking[index], out var found) ? found : (0.0, []);
            entry.Score += weight / (FusionConstant + index + 1);
            entry.Why.Add(why(index + 1));
            fused[ranking[index]] = entry;
        }
    }

    private List<string> Ranked(string sql, string expression)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$q", expression);
        using var reader = command.ExecuteReader();
        var paths = new List<string>();
        while (reader.Read())
        {
            paths.Add(reader.GetString(0));
        }

        return paths;
    }

    private (IReadOnlyList<SimilarTask> Tasks, IReadOnlyList<string> Votes) History(string expression, string? excludeHash)
    {
        var commits = new List<(string Hash, string Subject, double Similarity)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"""
                SELECT hash, original, -bm25(commits, {Fmt(SubjectFieldWeight)}, 1.0, 0.0, 0.0) AS similarity FROM commits
                WHERE commits MATCH $q AND hash <> $x ORDER BY similarity DESC LIMIT {HistoryCandidates}
                """;
            command.Parameters.AddWithValue("$q", expression);
            command.Parameters.AddWithValue("$x", excludeHash ?? string.Empty);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                commits.Add((reader.GetString(0), reader.GetString(1), reader.GetDouble(2)));
            }
        }

        var votes = new Dictionary<string, double>(StringComparer.Ordinal);
        var tasks = new List<SimilarTask>();
        var best = commits.Count == 0 ? 1.0 : Math.Max(commits[0].Similarity, double.Epsilon);
        foreach (var (hash, subject, similarity) in commits)
        {
            var files = FilesOf(hash);
            if (files.Count == 0 || files.Count > BulkCommitFiles)
            {
                continue;
            }

            tasks.Add(new SimilarTask(hash, subject, files));
            foreach (var file in files)
            {
                votes[file] = votes.GetValueOrDefault(file) + similarity / best / Math.Sqrt(files.Count);
            }
        }

        var ranking = votes.OrderByDescending(vote => vote.Value).ThenBy(vote => vote.Key, StringComparer.Ordinal).Select(vote => vote.Key).ToArray();
        return (tasks, ranking);
    }

    private List<string> FilesOf(string hash)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT cf.path FROM commit_files cf JOIN known_files k ON k.path = cf.path WHERE cf.hash = $h ORDER BY cf.path";
        command.Parameters.AddWithValue("$h", hash);
        using var reader = command.ExecuteReader();
        var files = new List<string>();
        while (reader.Read())
        {
            files.Add(reader.GetString(0));
        }

        return files;
    }

    public void Dispose() => connection.Dispose();
}
