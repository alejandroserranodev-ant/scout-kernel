using System.Text.Json;
using Microsoft.Data.Sqlite;
using Scout.Core.Retrieval;
using Scout.Embeddings.Ollama;
using Scout.Retrieval.Sqlite;

namespace Scout.Cli.Workspace;

/// <summary>
/// The meaning side of the workspace index: one vector per file, per commit and per exported declaration, so a task written in another language
/// or in other words still finds them. Built through the local Ollama when it is there (the model that reads Spanish and English alike is preferred)
/// and skipped without complaint when it is not: the index then answers by words and history alone. Vectors of text already embedded are reused.
/// </summary>
internal static class WorkspaceVectors
{
    internal const string FileKind = "file";
    internal const string CommitKind = "commit";
    internal const string SymbolKind = "symbol";
    internal const string AutomaticModel = "auto";
    internal const string NoModel = "none";

    private const string ModelMetaKey = "dense_model";
    private const int MaxFileCardChars = 1200;
    private const int FileCardNames = 30;
    private const int FileCardHeadChars = 300;
    private const int CommitCardFiles = 6;
    private const int QueryTimeoutSeconds = 8;
    private const int ProbeTimeoutSeconds = 2;
    private const string DefaultEndpoint = "http://127.0.0.1:11434";
    private static readonly string[] PreferredModels = [OllamaEmbeddingModel.DefaultModel, "nomic-embed-text"];
    private static readonly string[] CodeKinds = ["function", "class", "interface", "type", "enum", "record", "method", "const", "struct", "def", "table", "view", "style"];

    /// <summary>The model to use for a specification: a named one, or the best the local Ollama has when it is automatic; null when there is none.</summary>
    internal static async Task<IDenseEmbeddingModel?> ChooseAsync(string specification, CancellationToken cancellationToken)
    {
        if (specification == NoModel)
        {
            return null;
        }

        if (specification != AutomaticModel)
        {
            return OllamaEmbeddingModel.TryParse(specification);
        }

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(Environment.GetEnvironmentVariable("OLLAMA_HOST") is { Length: > 0 } host ? (host.Contains("://", StringComparison.Ordinal) ? host : "http://" + host) : DefaultEndpoint), Timeout = TimeSpan.FromSeconds(ProbeTimeoutSeconds) };
            using var tags = JsonDocument.Parse(await client.GetStringAsync("/api/tags", cancellationToken).ConfigureAwait(false));
            var installed = tags.RootElement.GetProperty("models").EnumerateArray().Select(model => model.GetProperty("name").GetString() ?? string.Empty).ToArray();
            var chosen = PreferredModels.FirstOrDefault(name => installed.Any(have => have == name || have.StartsWith(name + ":", StringComparison.Ordinal)));
            return chosen is null ? null : new OllamaEmbeddingModel(chosen);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or UriFormatException)
        {
            return null;
        }
    }

    /// <summary>Embeds the files, commits and exported declarations of the workspace index; returns how many vectors it holds, or zero without a model.</summary>
    internal static async Task<int> BuildAsync(
        string repository, string kernel, IDenseEmbeddingModel? model, Action<string>? progress, CancellationToken cancellationToken, IDenseEmbeddingCache? cache = null)
    {
        if (model is null)
        {
            return 0;
        }

        var path = Path.Combine(kernel, WorkspaceIndexBuilder.RelativePath);
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        Execute(connection, "CREATE TABLE IF NOT EXISTS vectors(kind TEXT NOT NULL, key TEXT NOT NULL, vec BLOB NOT NULL, PRIMARY KEY(kind, key)); CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT); DELETE FROM vectors;");

        var cards = Cards(connection, repository);
        var cached = new CachedDenseEmbeddingModel(model, cache ?? new SqliteDenseEmbeddingCache(SqliteDenseEmbeddingCache.DefaultPath()), (done, total) => progress?.Invoke($"Embedding workspace cards with '{model.ModelId}': {done}/{total}"));
        try
        {
            var vectors = await cached.EmbedAsync(cards.Select(card => card.Text).ToArray(), cancellationToken).ConfigureAwait(false);
            using var transaction = connection.BeginTransaction();
            for (var index = 0; index < cards.Count; index++)
            {
                using var insert = connection.CreateCommand();
                insert.CommandText = "INSERT OR REPLACE INTO vectors(kind, key, vec) VALUES ($k, $key, $v)";
                insert.Parameters.AddWithValue("$k", cards[index].Kind);
                insert.Parameters.AddWithValue("$key", cards[index].Key);
                insert.Parameters.AddWithValue("$v", Pack(vectors[index]));
                insert.ExecuteNonQuery();
            }

            using var meta = connection.CreateCommand();
            meta.CommandText = "INSERT OR REPLACE INTO meta(key, value) VALUES ($k, $v)";
            meta.Parameters.AddWithValue("$k", ModelMetaKey);
            meta.Parameters.AddWithValue("$v", model.ModelId);
            meta.ExecuteNonQuery();
            transaction.Commit();
            return cards.Count;
        }
        catch (DenseEmbeddingUnavailableException exception)
        {
            progress?.Invoke("Semantic vectors skipped: " + exception.Message);
            return 0;
        }
    }

    private sealed record Card(string Kind, string Key, string Text);

    private static List<Card> Cards(SqliteConnection connection, string repository)
    {
        var cards = new List<Card>();
        var names = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (path, name, kind) in Rows(connection, "SELECT path, name, kind FROM symbols WHERE exported = 1 AND kind NOT LIKE 'heading%' AND kind <> 'key'"))
        {
            if (!names.TryGetValue(path, out var list))
            {
                names[path] = list = [];
            }

            if (list.Count < FileCardNames && kind is not ("text" or "style"))
            {
                list.Add(name);
            }
        }

        foreach (var (path, _, _) in Rows(connection, "SELECT path, '', '' FROM known_files ORDER BY path"))
        {
            var head = ReadHead(Path.Combine(repository, path));
            var text = $"{path}\n{string.Join(' ', names.GetValueOrDefault(path) ?? [])}\n{head}";
            cards.Add(new Card(FileKind, path, text.Length > MaxFileCardChars ? text[..MaxFileCardChars] : text));
        }

        foreach (var (hash, subject, _) in Rows(connection, "SELECT hash, original, '' FROM commits ORDER BY hash"))
        {
            var files = Rows(connection, $"SELECT path, '', '' FROM commit_files WHERE hash = '{hash}' ORDER BY path LIMIT {CommitCardFiles}").Select(row => row.A);
            cards.Add(new Card(CommitKind, hash, $"{subject} | {string.Join(", ", files)}"));
        }

        var kinds = string.Join(',', CodeKinds.Select(kind => $"'{kind}'"));
        foreach (var (path, name, signature) in Rows(connection, $"SELECT path, name, signature FROM symbols WHERE exported = 1 AND kind IN ({kinds}) ORDER BY path, line"))
        {
            cards.Add(new Card(SymbolKind, path + "|" + name, $"{name} ({path}): {signature}"));
        }

        return cards;
    }

    private static List<(string A, string B, string C)> Rows(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<(string, string, string)>();
        while (reader.Read())
        {
            rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }

        return rows;
    }

    private static string ReadHead(string path)
    {
        try
        {
            using var reader = new StreamReader(path);
            var buffer = new char[FileCardHeadChars];
            var read = reader.Read(buffer, 0, buffer.Length);
            return new string(buffer, 0, read).Replace('\r', ' ').Replace('\n', ' ');
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    /// <summary>Embeds a task with the model the index was built with; null when the index has no vectors or the model does not answer.</summary>
    internal static async Task<float[]?> EmbedQueryAsync(string kernel, string task, CancellationToken cancellationToken)
    {
        var modelId = ModelOf(kernel);
        if (modelId is null || OllamaEmbeddingModel.TryParse(modelId, null, TimeSpan.FromSeconds(QueryTimeoutSeconds)) is not { } model)
        {
            return null;
        }

        try
        {
            // The same question is not asked twice: its vector is kept in the machine's embedding cache.
            var cached = new CachedDenseEmbeddingModel(model, new SqliteDenseEmbeddingCache(SqliteDenseEmbeddingCache.DefaultPath()));
            var vectors = await cached.EmbedAsync([task], cancellationToken).ConfigureAwait(false);
            return Normalize(vectors[0]);
        }
        catch (Exception exception) when (exception is DenseEmbeddingUnavailableException or HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    internal static string? ModelOf(string kernel)
    {
        var path = Path.Combine(kernel, WorkspaceIndexBuilder.RelativePath);
        if (!File.Exists(path))
        {
            return null;
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM meta WHERE key = $k";
        command.Parameters.AddWithValue("$k", ModelMetaKey);
        try
        {
            return command.ExecuteScalar() as string;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    internal static byte[] Pack(float[] vector)
    {
        var normalized = Normalize(vector);
        var bytes = new byte[normalized.Length * sizeof(float)];
        Buffer.BlockCopy(normalized, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    internal static float[] Unpack(byte[] bytes)
    {
        var vector = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, vector, 0, bytes.Length);
        return vector;
    }

    internal static float[] Normalize(float[] vector)
    {
        var length = Math.Sqrt(vector.Sum(value => (double)value * value));
        return length == 0 ? vector : vector.Select(value => (float)(value / length)).ToArray();
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
