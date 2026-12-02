using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Scout.Cli.Workspace;

/// <summary>
/// Builds the plan of a task: everything the agent would otherwise spend searching and reading to learn — where to edit, how the project did
/// something like it last time, what already exists to reuse, the rules and conventions that apply, what other code depends on the files, how to
/// verify — plus a digest of the key files, so it can act without opening them. Every line comes from the repository, its history or the kernel.
/// </summary>
internal static class PackBuilder
{
    internal const int DefaultBudgetTokens = 1800;

    private const int CharsPerToken = 4;
    // Each section may use this share of the budget, so no one of them can push the others out; what is left goes to the digest of the files.
    private const double EditShare = 0.12;
    private const double LayoutShare = 0.14;
    private const double HistoryShare = 0.14;
    private const double ReuseShare = 0.14;
    private const double RulesShare = 0.26;
    private const double ProtectShare = 0.07;
    private const double VerifyShare = 0.04;
    private const int EditFiles = 8;
    private const int ReuseItems = 8;
    private const int DocumentFiles = 2;
    private const int PlaybookCandidates = 4;
    private const int LayoutFiles = 16;
    private const int DigestFiles = 3;
    private const int DigestEntriesPerFile = 24;
    private const int DigestCharsPerFile = 1500;
    private const int TaskTitleChars = 140;
    private const int ScaffoldFileLimit = 12;
    private const int SimilarTasks = 2;
    private const int ScaffoldPrecedents = 2;

    internal static string Build(string repository, string kernel, WorkspaceSearch search, string task, int budgetTokens, string? excludeHash = null, float[]? query = null)
    {
        var location = search.Locate(task, EditFiles * 2, excludeHash, query);
        var words = QueryWords.From(task);
        var known = search.KnownFiles();
        var code = location.Files.Where(file => !IsDocument(file.Path)).Take(EditFiles).ToArray();
        var documents = location.Files.Where(file => IsDocument(file.Path) && !ProjectGuidance.IsGuidanceFile(file.Path)).Take(DocumentFiles).ToArray();
        var editPaths = code.Select(file => file.Path).ToArray();
        var budget = budgetTokens * CharsPerToken;

        var sections = new List<string>
        {
            Titled("Edit here (ranked)", Fit(string.Join('\n', code.Select((file, index) => $"{index + 1}. {file.Path}  — {WhyShort(file.Why)}")), Share(budget, EditShare)))
        };
        AddIfAny(sections, "Layout to mirror", Fit(Layout(search, known, editPaths), Share(budget, LayoutShare)));
        AddIfAny(sections, "Documents to read or update", string.Join('\n', documents.Select(file => $"- {file.Path}")));
        AddIfAny(sections, "How this project did similar work", Fit(History(search, location, task, excludeHash, query), Share(budget, HistoryShare)));
        AddIfAny(sections, "Reuse, do not rewrite", Fit(string.Join('\n', search.Reuse(task, ReuseItems, query)
            .Select(item => $"- {item.Name} ({item.Kind}) {item.Path}:{item.Line}  `{item.Signature}`")), Share(budget, ReuseShare)));
        AddIfAny(sections, "Rules", Fit(Rules(repository, kernel, known, words, editPaths, MeaningPlaybook(repository, search, query)), Share(budget, RulesShare)));
        AddIfAny(sections, "Protect (others depend on these)", Fit(string.Join('\n', ProjectGuidance.Contracts(kernel, editPaths)
            .Select(contract => $"- {contract.Name} {contract.Path}: {contract.BlastRadius} dependents in {contract.ConsumerModules} module(s); read `scout impact {contract.Name}` before changing its shape")), Share(budget, ProtectShare)));
        AddIfAny(sections, "Verify", Fit(string.Join('\n', ProjectGuidance.VerifyCommands(repository, editPaths).Select(command => "- " + command)), Share(budget, VerifyShare)));

        var header = $"# Scout plan: {Truncate(task.Replace('\n', ' ').Trim(), TaskTitleChars)}\n";
        var used = header.Length + sections.Sum(section => section.Length + 1);
        var digest = Digest(repository, editPaths.Take(DigestFiles), Math.Max(0, budget - used));
        if (digest.Length > 0)
        {
            sections.Add(Titled("Digest (read this instead of opening the files; `scout digest <file>` for others)", digest));
        }

        return Truncate(header + string.Join('\n', sections), budget);
    }

    private static string Layout(WorkspaceSearch search, IReadOnlyList<string> known, IReadOnlyList<string> editPaths)
    {
        var slice = WorkspaceSearch.SliceOf(editPaths, known);
        if (slice is null)
        {
            return string.Empty;
        }

        var listed = slice.Files.Take(LayoutFiles).Select(file => "- " + Templated(file, slice.Token));
        var more = slice.Files.Count > LayoutFiles ? new[] { $"- … (+{slice.Files.Count - LayoutFiles})" } : [];
        return $"A `{slice.Token}` feature spans {slice.Folders} folders here; a new one is expected to have a file in each layer (replace the name):\n" + string.Join('\n', listed.Concat(more));
    }

    /// <summary>The file with the feature's name replaced by a placeholder, so the list reads as what a new feature needs: a lowercase placeholder in folders, a capitalised one in file names.</summary>
    private static string Templated(string file, string token) =>
        Regex.Replace(file, Regex.Escape(token), match => char.IsUpper(match.Value[0]) ? "<Name>" : "<name>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsDocument(string path) => Path.GetExtension(path).ToLowerInvariant() is ".md" or ".mdx" or ".txt" or ".rst";

    private static string History(WorkspaceSearch search, Location location, string task, string? excludeHash, float[]? query)
    {
        var lines = new List<string>();
        foreach (var scaffold in search.Scaffolds(task, ScaffoldPrecedents, excludeHash, query))
        {
            lines.Add($"- Precedent \"{scaffold.Subject}\" ({scaffold.Hash[..8]}) created {Join(scaffold.Created, ScaffoldFileLimit)}" +
                (scaffold.Changed.Count > 0 ? $" and changed {Join(scaffold.Changed, ScaffoldFileLimit)}" : string.Empty));
        }

        foreach (var similar in location.Tasks.Take(SimilarTasks))
        {
            lines.Add($"- Similar work \"{similar.Subject}\" ({similar.Hash[..8]}) touched {Join(similar.Files, ScaffoldFileLimit)}");
        }

        return string.Join('\n', lines);
    }

    /// <summary>The procedure whose file means what the task says, for a task that shares no word with it (written in another language).</summary>
    private static Playbook? MeaningPlaybook(string repository, WorkspaceSearch search, float[]? query) =>
        query is null ? null : search.Dense(query, WorkspaceVectors.FileKind, PlaybookCandidates).Select(card => ProjectGuidance.PlaybookAt(repository, card.Key)).FirstOrDefault(playbook => playbook is not null);

    private static string Rules(string repository, string kernel, IReadOnlyList<string> known, IReadOnlyList<string> words, IReadOnlyList<string> editPaths, Playbook? byMeaning)
    {
        var parts = new List<string>();
        if ((ProjectGuidance.MatchingPlaybook(repository, known, words) ?? byMeaning) is { } playbook)
        {
            parts.Add($"Playbook to follow: {playbook.Name} ({playbook.Path}) — {playbook.Description}" +
                (playbook.Steps.Count > 0 ? "\n" + string.Join('\n', playbook.Steps.Select(step => "  - " + step)) : string.Empty));
        }

        var conventions = ProjectGuidance.Conventions(kernel, editPaths);
        if (conventions.Count > 0)
        {
            parts.Add("Conventions where you edit:\n" + string.Join('\n', conventions.Take(6).Select(convention => $"  - {convention.Rule} ({convention.Scope})")));
        }

        var standing = ProjectGuidance.StandingRules(repository, known, words);
        if (standing.Length > 0)
        {
            parts.Add("Standing rules of the project:\n" + standing);
        }

        return string.Join('\n', parts);
    }

    private static string Digest(string repository, IEnumerable<string> paths, int budgetChars)
    {
        var parts = new List<string>();
        foreach (var path in paths)
        {
            if (budgetChars <= 0)
            {
                break;
            }

            var section = DigestOf(repository, path, DigestEntriesPerFile, Math.Min(DigestCharsPerFile, budgetChars));
            if (section.Length > 0)
            {
                parts.Add(section);
                budgetChars -= section.Length;
            }
        }

        return string.Join('\n', parts);
    }

    /// <summary>A file reduced to what an agent needs to decide whether and where to open it: its size and, per declaration, line and signature.</summary>
    internal static string DigestOf(string repository, string path, int maxEntries, int maxChars)
    {
        var full = Path.Combine(repository, path);
        if (!File.Exists(full))
        {
            return string.Empty;
        }

        var text = File.ReadAllText(full);
        var entries = FileOutline.Of(path, text)
            .Where(entry => entry.Exported && entry.Kind is not "key" && (!entry.Kind.StartsWith("heading", StringComparison.Ordinal) || entry.Kind.Length == "heading".Length + 1 && entry.Kind[^1] <= '3'))
            .Take(maxEntries).ToArray();
        var builder = new StringBuilder($"{path} ({text.Count(character => character == '\n') + 1} lines)");
        foreach (var entry in entries)
        {
            builder.Append("\n  L").Append(entry.Line.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(entry.Signature);
        }

        return Truncate(builder.ToString(), maxChars);
    }

    private static void AddIfAny(List<string> sections, string title, string body)
    {
        if (body.Length > 0)
        {
            sections.Add(Titled(title, body));
        }
    }

    private static string Titled(string title, string body) => $"\n## {title}\n{body}";

    private static string WhyShort(IReadOnlyList<string> why) =>
        why.Any(reason => reason.StartsWith("text match", StringComparison.Ordinal) || reason.StartsWith("covers", StringComparison.Ordinal))
            ? "matches the task's words" + (why.Any(reason => reason.StartsWith("changed by similar", StringComparison.Ordinal)) ? " and changed by similar work" : string.Empty)
            : why.Any(reason => reason.StartsWith("changed by similar", StringComparison.Ordinal)) ? "changed by similar past work" : "usually changes with these";

    private static string Join(IReadOnlyList<string> files, int limit) =>
        string.Join(", ", files.Take(limit)) + (files.Count > limit ? $", … (+{files.Count - limit})" : string.Empty);

    private static int Share(int budget, double share) => (int)(budget * share);

    /// <summary>The leading whole lines of a section that fit in the characters it may use.</summary>
    private static string Fit(string body, int maxChars)
    {
        if (body.Length <= maxChars)
        {
            return body;
        }

        var kept = new List<string>();
        var used = 0;
        foreach (var line in body.Split('\n'))
        {
            if (used + line.Length + 1 > maxChars && kept.Count > 0)
            {
                break;
            }

            kept.Add(line.Length > maxChars ? line[..Math.Max(0, maxChars - 1)] + "…" : line);
            used += line.Length + 1;
        }

        return string.Join('\n', kept);
    }

    private static string Truncate(string text, int maxChars) => text.Length <= maxChars ? text : text[..Math.Max(0, maxChars - 1)] + "…";
}
