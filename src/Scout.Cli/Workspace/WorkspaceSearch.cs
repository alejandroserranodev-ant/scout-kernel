using System.Globalization;
using Microsoft.Data.Sqlite;
using Scout.Core.Retrieval;

namespace Scout.Cli.Workspace;

/// <summary>A file the task most likely touches, with the evidence that put it there.</summary>
internal sealed record LocatedFile(string Path, double Score, IReadOnlyList<string> Why);

/// <summary>A past piece of work that resembles the task, and the files it changed.</summary>
internal sealed record SimilarTask(string Hash, string Subject, IReadOnlyList<string> Files);

/// <summary>An existing declaration, heading or wording that the task could reuse instead of writing again.</summary>
internal sealed record Reusable(string Name, string Kind, string Path, int Line, string Signature);

/// <summary>The last time the project added something like the task: what that work created and what it changed.</summary>
internal sealed record Scaffold(string Hash, string Subject, IReadOnlyList<string> Created, IReadOnlyList<string> Changed);

/// <summary>Files that share a name across several folders: the layout a feature has in this project, one file per layer.</summary>
internal sealed record Slice(string Token, IReadOnlyList<string> Files, int Folders);

internal sealed record Location(IReadOnlyList<LocatedFile> Files, IReadOnlyList<SimilarTask> Tasks);

/// <summary>
/// Answers "which files does this task touch" from the workspace index: ranked full text over every file, and a vote of the files that
/// resembling past commits changed, fused by reciprocal rank so neither signal has to be calibrated against the other.
/// </summary>
internal sealed partial class WorkspaceSearch : IDisposable
{
    private const int FusionConstant = 60;
    private const double ForeignTaskShare = 0.6;
    private const int MismatchMinimumFiller = 2;
    private const double MismatchRepositoryShare = 0.08;
    private const double ForeignWordsDamping = 2.0;
    private const double ForeignMeaningBoost = 4.0;
    private const string Never = "zzzneverwordzzz";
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
    private const int PerFileReuseLimit = 2;
    private const int MinimumWordingMatches = 2;
    private const int ScaffoldMinimumFiles = 3;
    private const int ScaffoldDenseOverfetch = 6;
    private const int SliceMinimumTokenLength = 4;
    private const double NearDuplicateSimilarity = 0.6;
    private const int NearDuplicateSharedParts = 3;
    private const int NearDuplicateLimit = 2;
    private const int SliceMinimumFiles = 4;
    private const int SliceMaximumFiles = 60;
    private const int SliceMinimumFolders = 3;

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

    internal Location Locate(string task, int limit, string? excludeHash = null, float[]? query = null)
    {
        var words = QueryWords.From(task);
        if (words.Count == 0 && query is null)
        {
            return new Location([], []);
        }

        var expression = QueryWords.MatchAny(words.Count == 0 ? [Never] : words);
        var content = Ranked(
            $"SELECT path FROM files WHERE files MATCH $q ORDER BY bm25(files, 0.0, {Fmt(NameFieldWeight)}, {Fmt(BodyFieldWeight)}) LIMIT {ContentCandidates}",
            expression);
        var coverage = Coverage(words);
        var (tasks, votes) = History(expression, excludeHash, query);

        var fused = new Dictionary<string, (double Score, List<string> Why)>(StringComparer.Ordinal);
        // When the repository hardly knows the words of the task (another language), words say little and meaning carries the search.
        var foreign = query is not null && (KnownShare(words) < ForeignTaskShare || LanguageMismatch(task));
        Fuse(fused, content, foreign ? ContentWeight / ForeignWordsDamping : ContentWeight, rank => $"text match, rank {rank}");
        Fuse(fused, coverage, foreign ? CoverageWeight / ForeignWordsDamping : CoverageWeight, rank => $"covers many of the task's words, rank {rank}");
        if (query is not null)
        {
            Fuse(fused, Dense(query, WorkspaceVectors.FileKind, ContentCandidates).Select(card => card.Key).ToList(), foreign ? DenseFileWeight * ForeignMeaningBoost : DenseFileWeight, rank => $"means what the task says, rank {rank}");
        }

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

    /// <summary>True when the task uses Spanish filler words that hardly occur in this repository: the task and the code are in different languages.</summary>
    private bool LanguageMismatch(string task)
    {
        var filler = QueryWords.SpanishFillerIn(task);
        if (filler.Count < MismatchMinimumFiller)
        {
            return false;
        }

        var total = Scalar("SELECT COUNT(*) FROM known_files");
        var share = filler.Average(word => Ranked("SELECT path FROM files WHERE files MATCH $q", QueryWords.MatchAny([word])).Count / total);
        return share < MismatchRepositoryShare;
    }

    /// <summary>The share of the task's words that appear in at least one file of the repository.</summary>
    private double KnownShare(IReadOnlyList<string> words)
    {
        if (words.Count == 0)
        {
            return 0;
        }

        var known = words.Count(word => Ranked("SELECT path FROM files WHERE files MATCH $q LIMIT 1", QueryWords.MatchAny([word])).Count > 0);
        return known / (double)words.Count;
    }

    private double Scalar(string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToDouble(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Exported declarations and wording that match the task's words, at most a few per file so one file cannot fill the list.</summary>
    internal IReadOnlyList<Reusable> Reuse(string task, int limit, float[]? query = null)
    {
        var words = QueryWords.From(task);
        var candidates = new Dictionary<string, (Reusable Item, double Score)>(StringComparer.Ordinal);
        if (words.Count > 0)
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"""
                SELECT name, kind, path, line, signature FROM symbols
                WHERE symbols MATCH $q AND exported = 1 AND kind NOT LIKE 'heading%' AND kind <> 'key' AND length(name) > 3
                ORDER BY bm25(symbols) LIMIT {limit * PerFileReuseLimit * 4}
                """;
            command.Parameters.AddWithValue("$q", QueryWords.MatchAny(words));
            using var reader = command.ExecuteReader();
            for (var rank = 1; reader.Read(); rank++)
            {
                var item = new Reusable(reader.GetString(0), reader.GetString(1), reader.GetString(2), (int)reader.GetInt64(3), reader.GetString(4));
                candidates[item.Path + "|" + item.Name] = (item, 1.0 / (FusionConstant + rank));
            }
        }

        if (query is not null)
        {
            var rank = 1;
            foreach (var (key, _) in Dense(query, WorkspaceVectors.SymbolKind, limit * PerFileReuseLimit * 4))
            {
                if (SymbolByKey(key) is { Name.Length: > 3 } item)
                {
                    var score = DenseReuseWeight / (FusionConstant + rank);
                    candidates[key] = candidates.TryGetValue(key, out var existing) ? (existing.Item, existing.Score + score) : (item, score);
                }

                rank++;
            }
        }

        var found = new List<Reusable>();
        var perFile = new Dictionary<string, int>(StringComparer.Ordinal);
        // A piece of wording is worth reusing only when it says something about the task: at least two of the task's words, or the meaning of the whole.
        bool IsRelevantWording(Reusable item) => item.Kind != "text" || words.Count(word => item.Signature.Contains(word, StringComparison.OrdinalIgnoreCase)) >= MinimumWordingMatches;
        foreach (var (item, _) in candidates.Values.Where(entry => IsRelevantWording(entry.Item)).OrderByDescending(entry => entry.Score).ThenBy(entry => entry.Item.Path, StringComparer.Ordinal).ThenBy(entry => entry.Item.Line))
        {
            perFile[item.Path] = perFile.GetValueOrDefault(item.Path) + 1;
            if (perFile[item.Path] <= PerFileReuseLimit && found.Count < limit)
            {
                found.Add(item);
            }
        }

        return found;
    }

    /// <summary>Past commits that resemble the task and created several files: the project's own precedent for how such a thing is laid out.</summary>
    internal IReadOnlyList<Scaffold> Scaffolds(string task, int limit, string? excludeHash = null, float[]? query = null)
    {
        var words = QueryWords.From(task);
        if (words.Count == 0 && query is null)
        {
            return [];
        }

        var candidates = new List<(string Hash, string Subject)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = $"""
                SELECT hash, original FROM commits
                WHERE commits MATCH $q AND hash <> $x
                AND hash IN (SELECT hash FROM commit_files WHERE added = 1 GROUP BY hash HAVING COUNT(*) BETWEEN {ScaffoldMinimumFiles} AND {BulkCommitFiles})
                ORDER BY bm25(commits, {Fmt(SubjectFieldWeight)}, 1.0, 0.0, 0.0) LIMIT {limit}
                """;
            command.Parameters.AddWithValue("$q", QueryWords.MatchAny(words.Count == 0 ? [Never] : words));
            command.Parameters.AddWithValue("$x", excludeHash ?? string.Empty);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                candidates.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        if (query is not null)
        {
            foreach (var (hash, _) in Dense(query, WorkspaceVectors.CommitKind, limit * ScaffoldDenseOverfetch).Where(card => card.Key != excludeHash && IsScaffold(card.Key)))
            {
                if (candidates.All(candidate => candidate.Hash != hash))
                {
                    candidates.Add((hash, SubjectOf(hash)));
                }
            }
        }

        return candidates.Take(limit).Select(candidate =>
        {
            var created = ChangedFiles(candidate.Hash, added: true);
            var changed = ChangedFiles(candidate.Hash, added: false);
            return new Scaffold(candidate.Hash, candidate.Subject, created, changed);
        }).ToArray();
    }

    /// <summary>
    /// The feature layout the anchors belong to: the name token (from the anchors' file names) shared by the most files that sit in the most
    /// different folders. Listing those files shows which layers a feature of this project touches, without the project having to say so.
    /// </summary>
    internal static Slice? SliceOf(IEnumerable<string> anchors, IReadOnlyList<string> known)
    {
        var byToken = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var file in known.Where(file => !IsTestPath(file)))
        {
            foreach (var token in IdentifierTokenizer.Tokenize(Path.GetFileNameWithoutExtension(file)).Where(token => token.Length >= SliceMinimumTokenLength).Distinct(StringComparer.Ordinal))
            {
                if (!byToken.TryGetValue(token, out var files))
                {
                    byToken[token] = files = [];
                }

                files.Add(file);
            }
        }

        var anchorTokens = anchors.Where(anchor => !IsTestPath(anchor)).SelectMany(anchor => IdentifierTokenizer.Tokenize(Path.GetFileNameWithoutExtension(anchor))).ToHashSet(StringComparer.Ordinal);
        return anchorTokens
            .Where(token => byToken.TryGetValue(token, out var files) && files.Count is >= SliceMinimumFiles and <= SliceMaximumFiles)
            .Select(token => new Slice(token, byToken[token], byToken[token].Select(file => Path.GetDirectoryName(file)).Distinct().Count()))
            .Where(slice => slice.Folders >= SliceMinimumFolders)
            .OrderByDescending(slice => slice.Folders).ThenByDescending(slice => slice.Files.Count).ThenBy(slice => slice.Token, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    /// <summary>The declarations the index recorded for a file (name and signature), as they were when the index was built.</summary>
    internal IReadOnlyDictionary<string, string> SymbolsOf(string path)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name, signature FROM symbols WHERE path = $p AND exported = 1";
        command.Parameters.AddWithValue("$p", path);
        using var reader = command.ExecuteReader();
        var symbols = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            symbols[reader.GetString(0)] = reader.GetString(1);
        }

        return symbols;
    }

    /// <summary>Exported declarations of other files whose name says nearly the same as `name`: candidates for "this already exists".</summary>
    internal IReadOnlyList<Reusable> NearDuplicates(string name, string kind, string excludePath)
    {
        var parts = IdentifierTokenizer.Tokenize(name).Where(term => term.Length >= SliceMinimumTokenLength - 1).Distinct(StringComparer.Ordinal).ToArray();
        var own = SplitParts(name);
        if (own.Count < 2)
        {
            return [];
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name, kind, path, line, signature FROM symbols WHERE symbols MATCH $q AND exported = 1 AND NOT (path = $p AND name = $n) AND kind NOT LIKE 'heading%' ORDER BY bm25(symbols) LIMIT 40";
        command.Parameters.AddWithValue("$q", QueryWords.MatchAny(parts));
        command.Parameters.AddWithValue("$p", excludePath);
        command.Parameters.AddWithValue("$n", name);
        using var reader = command.ExecuteReader();
        var near = new List<Reusable>();
        while (reader.Read())
        {
            var other = SplitParts(reader.GetString(0));
            var shared = own.Intersect(other, StringComparer.Ordinal).Count();
            var union = own.Union(other, StringComparer.Ordinal).Count();
            var contained = shared == Math.Min(own.Count, other.Count);
            if (reader.GetString(0) != name && reader.GetString(1) == kind && (shared >= NearDuplicateSharedParts && shared / (double)union >= NearDuplicateSimilarity || shared >= 2 && contained))
            {
                near.Add(new Reusable(reader.GetString(0), reader.GetString(1), reader.GetString(2), (int)reader.GetInt64(3), reader.GetString(4)));
            }
        }

        return near.Take(NearDuplicateLimit).ToArray();
    }

    private static bool IsTestPath(string path) =>
        path.Contains("test", StringComparison.OrdinalIgnoreCase) || path.Contains("spec", StringComparison.OrdinalIgnoreCase) || path.Contains("fixture", StringComparison.OrdinalIgnoreCase) || path.Contains("e2e", StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> SplitParts(string identifier) =>
        IdentifierTokenizer.Tokenize(identifier).Where(term => !string.Equals(term, identifier, StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.Ordinal);

    internal IReadOnlyList<string> KnownFiles()
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT path FROM known_files ORDER BY path";
        using var reader = command.ExecuteReader();
        var files = new List<string>();
        while (reader.Read())
        {
            files.Add(reader.GetString(0));
        }

        return files;
    }

    private bool IsScaffold(string hash)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM commit_files WHERE hash = $h AND added = 1";
        command.Parameters.AddWithValue("$h", hash);
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) is >= ScaffoldMinimumFiles and <= BulkCommitFiles;
    }

    private List<string> ChangedFiles(string hash, bool added)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT path FROM commit_files WHERE hash = $h AND added = $a ORDER BY path";
        command.Parameters.AddWithValue("$h", hash);
        command.Parameters.AddWithValue("$a", added ? 1 : 0);
        using var reader = command.ExecuteReader();
        var files = new List<string>();
        while (reader.Read())
        {
            files.Add(reader.GetString(0));
        }

        return files;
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

    private (IReadOnlyList<SimilarTask> Tasks, IReadOnlyList<string> Votes) History(string expression, string? excludeHash, float[]? query)
    {
        // Each resembling commit is scored 0..1 against the best of its own signal (words or meaning); the better of the two counts.
        var scored = new Dictionary<string, (string Subject, double Similarity)>(StringComparer.Ordinal);
        var lexical = new List<(string Hash, string Subject, double Similarity)>();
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
                lexical.Add((reader.GetString(0), reader.GetString(1), reader.GetDouble(2)));
            }
        }

        var bestLexical = lexical.Count == 0 ? 1.0 : Math.Max(lexical[0].Similarity, double.Epsilon);
        foreach (var (hash, subject, similarity) in lexical)
        {
            scored[hash] = (subject, similarity / bestLexical);
        }

        if (query is not null)
        {
            var dense = Dense(query, WorkspaceVectors.CommitKind, HistoryCandidates).Where(card => card.Key != excludeHash).ToList();
            var bestDense = dense.Count == 0 ? 1.0 : Math.Max(dense[0].Similarity, double.Epsilon);
            foreach (var (hash, similarity) in dense)
            {
                var normalized = DenseHistoryWeight * similarity / bestDense;
                scored[hash] = scored.TryGetValue(hash, out var existing)
                    ? (existing.Subject, Math.Max(existing.Similarity, normalized))
                    : (SubjectOf(hash), normalized);
            }
        }

        var votes = new Dictionary<string, double>(StringComparer.Ordinal);
        var tasks = new List<SimilarTask>();
        foreach (var (hash, (subject, similarity)) in scored.OrderByDescending(entry => entry.Value.Similarity).ThenBy(entry => entry.Key, StringComparer.Ordinal).Take(HistoryCandidates))
        {
            var files = FilesOf(hash);
            if (files.Count == 0 || files.Count > BulkCommitFiles)
            {
                continue;
            }

            tasks.Add(new SimilarTask(hash, subject, files));
            foreach (var file in files)
            {
                votes[file] = votes.GetValueOrDefault(file) + similarity / Math.Sqrt(files.Count);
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
