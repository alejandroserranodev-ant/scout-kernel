using System.Text.Json;
using System.Text.RegularExpressions;
using Scout.Cli.Rules;

namespace Scout.Cli.Knowledge;

internal sealed record KnowledgeEntry(string Id, string Kind, string Title, string Source, string Body);

internal static partial class KnowledgeStore
{
    internal const string DirectoryPath = ".scout/knowledge";
    internal const string SnapshotPath = "knowledge/index.json";
    internal const int MaxBodyLength = 64_000;
    private const int MaxLabelLength = 240;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,79}$", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    internal static void Save(string repository, KnowledgeEntry entry, bool replace)
    {
        Validate(entry);
        var directory = Path.Combine(repository, DirectoryPath);
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, entry.Id + ".json");
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(entry, JsonOptions) + "\n");
            File.Move(temporary, destination, overwrite: replace);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static List<KnowledgeEntry> Load(string repository)
    {
        var entries = new List<KnowledgeEntry>();
        var directory = Path.Combine(repository, DirectoryPath);
        if (Directory.Exists(directory))
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal))
            {
                try
                {
                    var entry = JsonSerializer.Deserialize<KnowledgeEntry>(File.ReadAllText(file), JsonOptions)
                        ?? throw new InvalidOperationException("Expected a knowledge entry.");
                    Validate(entry);
                    if (Path.GetFileNameWithoutExtension(file) != entry.Id)
                    {
                        throw new InvalidOperationException("The file name must match the entry id.");
                    }

                    entries.Add(entry);
                }
                catch (Exception exception) when (exception is JsonException or InvalidOperationException)
                {
                    throw new InvalidOperationException($"Invalid knowledge entry '{Path.GetFileName(file)}': {exception.Message}", exception);
                }
            }
        }

        entries.AddRange(RuleStore.LoadAll(repository)
            .Where(rule => rule.State == RuleVocabulary.Active)
            .Select(rule => new KnowledgeEntry("rule:" + rule.Id, "rule", rule.Id, rule.Quote.Source,
                $"{rule.Quote.Text}\n\nScope: {string.Join(", ", rule.Scope)}\nCheck: {rule.Check.Type}\nModality: {rule.Modality}")));
        return entries;
    }

    internal static string? Snapshot(string repository)
    {
        var entries = Load(repository);
        return entries.Count == 0 ? null : JsonSerializer.Serialize(entries, JsonOptions) + "\n";
    }

    internal static IReadOnlyList<KnowledgeEntry> ReadSnapshot(string kernel)
    {
        var path = Path.Combine(kernel, SnapshotPath);
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<KnowledgeEntry[]>(File.ReadAllText(path), JsonOptions) ?? [];
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("The kernel knowledge index is invalid. Run scout update.", exception);
        }
    }

    private static void Validate(KnowledgeEntry entry)
    {
        if (entry.Id is null || entry.Kind is null || !Identifier().IsMatch(entry.Id) || !Identifier().IsMatch(entry.Kind))
        {
            throw new InvalidOperationException("The id and kind must be lowercase letters, digits or hyphens, up to 80 characters.");
        }

        if (!IsLabel(entry.Title) || !IsLabel(entry.Source))
        {
            throw new InvalidOperationException("Title and source must each be a single line up to 240 characters.");
        }

        if (string.IsNullOrWhiteSpace(entry.Body) || entry.Body.Length > MaxBodyLength)
        {
            throw new InvalidOperationException($"Body must contain between 1 and {MaxBodyLength} characters.");
        }
    }

    private static bool IsLabel(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.Length <= MaxLabelLength && !text.Any(char.IsControl);
}
