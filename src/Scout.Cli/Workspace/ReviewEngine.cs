using System.Globalization;
using System.Text.RegularExpressions;
using Scout.Cli.Commands;

namespace Scout.Cli.Workspace;

/// <summary>One thing worth the agent's attention about an edit it just made.</summary>
internal sealed record Finding(string Kind, string Message);

/// <summary>
/// Looks at one edited file and says only what matters: a declaration whose signature changed while other code depends on it, a new declaration
/// that looks like one the project already has, an import that points at nothing. A clean file yields nothing, so the hook costs no tokens when
/// there is nothing to say. What is already said once is not repeated until the index is rebuilt.
/// </summary>
internal static class ReviewEngine
{
    private const int MaxFindings = 5;
    private const int MaxDeclarationsChecked = 8;
    private const int ImpactLines = 4;
    private const int MaxMessageChars = 260;
    private const string SeenFile = "retrieval/review-seen.txt";

    private static readonly Regex ScriptImport = new(@"(?:from\s+|import\s*\(\s*|import\s+|require\s*\(\s*)['""](?<path>\.{1,2}/[^'""]+)['""]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly string[] ScriptExtensions = [".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".json", ".css"];

    internal static async Task<IReadOnlyList<Finding>> ReviewFileAsync(string repository, string kernel, string relativePath, CancellationToken cancellationToken)
    {
        var full = Path.Combine(repository, relativePath);
        if (!File.Exists(full))
        {
            return [];
        }

        var text = await File.ReadAllTextAsync(full, cancellationToken).ConfigureAwait(false);
        var findings = new List<Finding>();
        findings.AddRange(UnresolvedImports(repository, relativePath, text));
        using var search = WorkspaceSearch.Open(kernel);
        if (search is not null)
        {
            findings.AddRange(await DeclarationFindingsAsync(search, kernel, relativePath, text, cancellationToken).ConfigureAwait(false));
        }

        return Unseen(kernel, findings).Take(MaxFindings).ToArray();
    }

    private static IEnumerable<Finding> UnresolvedImports(string repository, string relativePath, string text)
    {
        if (!ScriptExtensions.Contains(Path.GetExtension(relativePath).ToLowerInvariant()) || Path.GetExtension(relativePath) == ".json")
        {
            yield break;
        }

        var directory = Path.GetDirectoryName(Path.Combine(repository, relativePath))!;
        foreach (var target in ScriptImport.Matches(text).Select(match => match.Groups["path"].Value).Distinct(StringComparer.Ordinal))
        {
            var resolved = Path.GetFullPath(Path.Combine(directory, target.Split('?')[0]));
            var exists = File.Exists(resolved)
                || ScriptExtensions.Any(extension => File.Exists(resolved + extension))
                || ScriptExtensions.Any(extension => File.Exists(Path.Combine(resolved, "index" + extension)));
            if (!exists)
            {
                yield return new Finding("import", $"{relativePath}: import '{target}' does not resolve to any file. Check the path before using it.");
            }
        }
    }

    private static async Task<IEnumerable<Finding>> DeclarationFindingsAsync(
        WorkspaceSearch search, string kernel, string relativePath, string text, CancellationToken cancellationToken)
    {
        var findings = new List<Finding>();
        var known = search.SymbolsOf(relativePath);
        foreach (var entry in FileOutline.Of(relativePath, text).Where(entry => entry.Exported && entry.Kind is not ("key" or "text" or "style") && !entry.Kind.StartsWith("heading", StringComparison.Ordinal)).Take(MaxDeclarationsChecked))
        {
            if (known.TryGetValue(entry.Name, out var before))
            {
                if (before != entry.Signature)
                {
                    var impact = await ImpactOfAsync(kernel, relativePath, entry.Name, cancellationToken).ConfigureAwait(false);
                    if (impact is not null)
                    {
                        findings.Add(new Finding("impact", $"{relativePath}:{entry.Line} `{entry.Name}` changed its signature and other code depends on it. {impact}"));
                    }
                }
            }
            else if (search.NearDuplicates(entry.Name, entry.Kind, relativePath) is [var near, ..])
            {
                findings.Add(new Finding("duplicate", $"{relativePath}:{entry.Line} new `{entry.Name}` looks like existing `{near.Name}` ({near.Path}:{near.Line}). Reuse or extend it instead of adding a second one."));
            }
        }

        return findings;
    }

    private static async Task<string?> ImpactOfAsync(string kernel, string relativePath, string name, CancellationToken cancellationToken)
    {
        // The contract of this very declaration (found by its file) is unambiguous even when other files reuse the name.
        if (ProjectGuidance.Contracts(kernel, [relativePath]).FirstOrDefault(contract => contract.Name == name) is { } contract)
        {
            return $"{contract.BlastRadius} dependents in {contract.ConsumerModules} module(s). Check them: `scout impact {name}`.";
        }

        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await ImpactCommand.RunAsync([name, "--kernel", kernel, "--limit", ImpactLines.ToString(CultureInfo.InvariantCulture)], output, error, cancellationToken).ConfigureAwait(false);
        if (code != ExitCodes.Success)
        {
            return null;
        }

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 || lines[0].Contains("0 dependent", StringComparison.Ordinal)
            ? null
            : string.Join(" ", lines.Take(ImpactLines + 1)).Replace("  ", " ", StringComparison.Ordinal) + " Check them: `scout impact " + name + "`.";
    }

    private static List<Finding> Unseen(string kernel, List<Finding> findings)
    {
        var path = Path.Combine(kernel, SeenFile);
        var seen = File.Exists(path) ? File.ReadAllLines(path).ToHashSet(StringComparer.Ordinal) : [];
        var fresh = new List<Finding>();
        foreach (var finding in findings)
        {
            var message = finding.Message.Length > MaxMessageChars ? finding.Message[..MaxMessageChars] + "…" : finding.Message;
            if (seen.Add(message))
            {
                fresh.Add(finding with { Message = message });
            }
        }

        if (fresh.Count > 0)
        {
            File.WriteAllLines(path, seen);
        }

        return fresh;
    }

    /// <summary>Forgets what was already reported, because the index it was compared with has just been rebuilt.</summary>
    internal static void ForgetSeen(string kernel)
    {
        var path = Path.Combine(kernel, SeenFile);
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
