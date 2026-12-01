using Microsoft.Data.Sqlite;

namespace Scout.Cli.Workspace;

/// <summary>The meaning side of the search: nearest vectors of files, commits and declarations to the vector of the task.</summary>
internal sealed partial class WorkspaceSearch
{
    // Tuned on the project's own history, in English and in Spanish (tooling/bench): meaning is a supporting signal for files (their cards are
    // paths and names) and a strong one for which past work resembles the task, whatever language the task is written in.
    private const double DenseFileWeight = 0.5;
    private const double DenseHistoryWeight = 2.0;
    private const double DenseReuseWeight = 1.0;
    private const double MinimumDenseSimilarity = 0.35;

    private readonly Dictionary<string, List<(string Key, float[] Vector)>> vectorCache = [];

    /// <summary>The closest cards of a kind by cosine similarity (vectors are stored normalized), best first.</summary>
    internal List<(string Key, double Similarity)> Dense(float[] query, string kind, int top)
    {
        if (!vectorCache.TryGetValue(kind, out var vectors))
        {
            vectors = [];
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT key, vec FROM vectors WHERE kind = $k";
            command.Parameters.AddWithValue("$k", kind);
            try
            {
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    vectors.Add((reader.GetString(0), WorkspaceVectors.Unpack((byte[])reader["vec"])));
                }
            }
            catch (SqliteException)
            {
                // An index built without a model has no vectors table: the search simply stays lexical.
            }

            vectorCache[kind] = vectors;
        }

        return vectors
            .Where(card => card.Vector.Length == query.Length)
            .Select(card => (card.Key, Similarity: Dot(query, card.Vector)))
            .Where(card => card.Similarity >= MinimumDenseSimilarity)
            .OrderByDescending(card => card.Similarity).ThenBy(card => card.Key, StringComparer.Ordinal)
            .Take(top)
            .ToList();
    }

    private static double Dot(float[] left, float[] right)
    {
        double sum = 0;
        for (var index = 0; index < left.Length; index++)
        {
            sum += left[index] * right[index];
        }

        return sum;
    }

    private string SubjectOf(string hash)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT original FROM commits WHERE hash = $h";
        command.Parameters.AddWithValue("$h", hash);
        return command.ExecuteScalar() as string ?? string.Empty;
    }

    private Reusable? SymbolByKey(string key)
    {
        var split = key.IndexOf('|', StringComparison.Ordinal);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name, kind, path, line, signature FROM symbols WHERE path = $p AND name = $n AND exported = 1 LIMIT 1";
        command.Parameters.AddWithValue("$p", key[..split]);
        command.Parameters.AddWithValue("$n", key[(split + 1)..]);
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new Reusable(reader.GetString(0), reader.GetString(1), reader.GetString(2), (int)reader.GetInt64(3), reader.GetString(4))
            : null;
    }
}
