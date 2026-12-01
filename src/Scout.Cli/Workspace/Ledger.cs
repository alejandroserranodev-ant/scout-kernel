using System.Globalization;
using System.Text.Json;

namespace Scout.Cli.Workspace;

/// <summary>What Scout summed up for a kernel: how often it pushed a plan or raised a finding, and how much text that cost the agent.</summary>
internal sealed record LedgerSummary(int Plans, int Reviews, long InjectedChars, IReadOnlyDictionary<string, int> FindingKinds);

/// <summary>
/// An append-only record of what Scout's hooks did (<c>retrieval/ledger.jsonl</c>): never the prompt or the code, only the kind of event and its size,
/// so the cost of Scout is measurable instead of assumed.
/// </summary>
internal static class Ledger
{
    private const string RelativePath = "retrieval/ledger.jsonl";
    private const string ReviewPrefix = "review:";
    private const int CharsPerToken = 4;

    internal static async Task RecordAsync(string kernel, string eventName, int chars, CancellationToken cancellationToken)
    {
        try
        {
            var path = Path.Combine(kernel, RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var line = JsonSerializer.Serialize(new { at = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture), @event = eventName, chars });
            await File.AppendAllTextAsync(path, line + "\n", cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // A ledger that cannot be written must never disturb the session it measures.
        }
    }

    internal static LedgerSummary Summarize(string kernel)
    {
        var path = Path.Combine(kernel, RelativePath);
        var plans = 0;
        var reviews = 0;
        long chars = 0;
        var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
        if (File.Exists(path))
        {
            foreach (var line in File.ReadLines(path))
            {
                using var entry = JsonDocument.Parse(line);
                var name = entry.RootElement.GetProperty("event").GetString() ?? string.Empty;
                chars += entry.RootElement.GetProperty("chars").GetInt64();
                if (name == "plan")
                {
                    plans++;
                }
                else if (name.StartsWith(ReviewPrefix, StringComparison.Ordinal))
                {
                    reviews++;
                    foreach (var kind in name[ReviewPrefix.Length..].Split(','))
                    {
                        kinds[kind] = kinds.GetValueOrDefault(kind) + 1;
                    }
                }
            }
        }

        return new LedgerSummary(plans, reviews, chars, kinds);
    }

    internal static long Tokens(long chars) => chars / CharsPerToken;
}
