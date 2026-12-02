using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Scout.Cli.Workspace;

/// <summary>A procedure the project wrote down for a kind of change (a skill, a playbook), chosen because the task resembles it.</summary>
internal sealed record Playbook(string Name, string Path, string Description, IReadOnlyList<string> Steps);

/// <summary>An inferred convention that applies where the task will edit.</summary>
internal sealed record ScopedConvention(string Rule, string Scope);

/// <summary>A public declaration the task's files hold that other code depends on.</summary>
internal sealed record ProtectedContract(string Name, string Path, int BlastRadius, int ConsumerModules);

/// <summary>
/// What the project already says about how to work in it, read from its own documents and from the kernel: its standing rules, the procedure
/// that matches the task, the conventions and contracts around the files to edit, and the commands that verify a change.
/// </summary>
internal static class ProjectGuidance
{
    private const int MaxStandingChars = 2600;
    private const int MaxBulletChars = 150;
    private const int MaxBulletsPerSection = 8;
    private const int MaxPlaybookSteps = 12;
    private const int MinimumPlaybookOverlap = 2;
    private const int MaxContracts = 5;

    private static readonly Regex GuidanceFile = new(@"(^|/)(agents|claude|contributing|conventions?|standards|guidelines|rules)[^/]*\.md$|(^|/)docs/[^/]*(conventions?|standards|guidelines)[^/]*\.md$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex RuleHeading = new(@"rule|never|must|convention|standard|principle|definition of done|where to change|working|quality|do not|don't|mandatory", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SkillFile = new(@"(^|/)skills/[^/]+/SKILL\.md$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Bullet = new(@"^\s*(?:[-*]|\d+[.)])\s+(?<text>.+)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static bool IsGuidanceFile(string path) => GuidanceFile.IsMatch(path);

    /// <summary>The rules every change must follow, taken from the project's guidance documents: the sections that state rules, most relevant to the task first.</summary>
    internal static string StandingRules(string repository, IEnumerable<string> knownFiles, IReadOnlyList<string> taskWords)
    {
        var sections = new List<(double Score, string Text)>();
        foreach (var file in knownFiles.Where(path => GuidanceFile.IsMatch(path)).OrderBy(path => path, StringComparer.Ordinal))
        {
            var text = ReadOrNull(Path.Combine(repository, file));
            if (text is null)
            {
                continue;
            }

            foreach (var (heading, bullets) in Sections(text))
            {
                if (bullets.Count == 0 || !RuleHeading.IsMatch(heading))
                {
                    continue;
                }

                var overlap = taskWords.Count(word => heading.Contains(word, StringComparison.OrdinalIgnoreCase)
                    || bullets.Any(bullet => bullet.Contains(word, StringComparison.OrdinalIgnoreCase)));
                var body = new StringBuilder($"{heading} ({file})");
                foreach (var bullet in bullets.Take(MaxBulletsPerSection))
                {
                    body.Append("\n  - ").Append(bullet.Length > MaxBulletChars ? bullet[..MaxBulletChars] + "…" : bullet);
                }

                sections.Add((overlap, body.ToString()));
            }
        }

        var chosen = new StringBuilder();
        foreach (var (_, section) in sections.OrderByDescending(item => item.Score))
        {
            if (chosen.Length + section.Length > MaxStandingChars)
            {
                continue;
            }

            chosen.Append(section).Append('\n');
        }

        return chosen.ToString().TrimEnd();
    }

    private static IEnumerable<(string Heading, List<string> Bullets)> Sections(string markdown)
    {
        string? heading = null;
        var bullets = new List<string>();
        foreach (var line in markdown.Split('\n'))
        {
            if (line.StartsWith('#'))
            {
                if (heading is not null)
                {
                    yield return (heading, bullets);
                }

                heading = line.TrimStart('#').Trim();
                bullets = [];
            }
            else if (heading is not null && Bullet.Match(line) is { Success: true } match)
            {
                bullets.Add(match.Groups["text"].Value.Trim().TrimEnd('\r'));
            }
        }

        if (heading is not null)
        {
            yield return (heading, bullets);
        }
    }

    /// <summary>The written procedure that best matches the task, when it shares enough of the task's words with the procedure's name and description.</summary>
    internal static Playbook? MatchingPlaybook(string repository, IEnumerable<string> knownFiles, IReadOnlyList<string> taskWords)
    {
        Playbook? best = null;
        var bestOverlap = 0;
        foreach (var file in knownFiles.Where(path => SkillFile.IsMatch(path)))
        {
            var text = ReadOrNull(Path.Combine(repository, file));
            if (text is null)
            {
                continue;
            }

            var name = Frontmatter(text, "name") ?? file;
            var description = Frontmatter(text, "description") ?? string.Empty;
            var searchable = (name + " " + description).ToLowerInvariant();
            var overlap = taskWords.Count(word => searchable.Contains(word, StringComparison.Ordinal));
            if (overlap > bestOverlap)
            {
                best = ReadPlaybook(text, file);
                bestOverlap = overlap;
            }
        }

        return bestOverlap >= MinimumPlaybookOverlap ? best : null;
    }

    /// <summary>The playbook a given skill file defines, read as a procedure: its name, what it is for and its numbered or bulleted steps.</summary>
    internal static Playbook? PlaybookAt(string repository, string file)
    {
        var text = SkillFile.IsMatch(file) ? ReadOrNull(Path.Combine(repository, file)) : null;
        return text is null ? null : ReadPlaybook(text, file);
    }

    private static Playbook ReadPlaybook(string text, string file)
    {
        var description = Frontmatter(text, "description") ?? string.Empty;
        var steps = text.Split('\n').Select(line => Bullet.Match(line)).Where(match => match.Success)
            .Select(match => match.Groups["text"].Value.Trim().TrimEnd('\r')).Take(MaxPlaybookSteps)
            .Select(step => step.Length > MaxBulletChars ? step[..MaxBulletChars] + "…" : step).ToArray();
        return new Playbook(Frontmatter(text, "name") ?? file, file, description.Length > MaxBulletChars ? description[..MaxBulletChars] + "…" : description, steps);
    }

    private static string? Frontmatter(string text, string key)
    {
        var match = Regex.Match(text, $@"^{key}:\s*(?<value>.+)$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["value"].Value.Trim().Trim('"').TrimEnd('\r') : null;
    }

    /// <summary>The kernel's inferred conventions whose scope covers any of the files to edit.</summary>
    internal static IReadOnlyList<ScopedConvention> Conventions(string kernel, IEnumerable<string> files)
    {
        var index = ReadItems(Path.Combine(kernel, "conventions", "index.json"));
        var paths = files.ToArray();
        return index
            .Select(item => new ScopedConvention(item.GetProperty("rule").GetString() ?? string.Empty, item.GetProperty("scope").GetString() ?? string.Empty))
            .Where(convention => convention.Rule.Length > 0 && paths.Any(path => ScopeCovers(convention.Scope, path)))
            .ToArray();
    }

    /// <summary>Public declarations in the files to edit that other code depends on, the most depended-on first.</summary>
    internal static IReadOnlyList<ProtectedContract> Contracts(string kernel, IEnumerable<string> files)
    {
        var paths = files.ToHashSet(StringComparer.Ordinal);
        return ReadItems(Path.Combine(kernel, "contracts", "index.json"))
            .Where(item => item.TryGetProperty("relativePath", out var path) && paths.Contains(path.GetString() ?? string.Empty))
            .Select(item => new ProtectedContract(
                item.GetProperty("name").GetString() ?? string.Empty,
                item.GetProperty("relativePath").GetString() ?? string.Empty,
                item.TryGetProperty("blastRadius", out var radius) ? radius.GetInt32() : 0,
                item.TryGetProperty("consumerModuleCount", out var modules) ? modules.GetInt32() : 0))
            .Where(contract => contract.BlastRadius > 0)
            .OrderByDescending(contract => contract.BlastRadius).ThenBy(contract => contract.Name, StringComparer.Ordinal)
            .Take(MaxContracts)
            .ToArray();
    }

    /// <summary>The scripts that type-check, test, lint or format the package that holds a file: how to verify a change there.</summary>
    internal static IReadOnlyList<string> VerifyCommands(string repository, IEnumerable<string> files)
    {
        var commands = new List<string>();
        foreach (var directory in files.Select(file => Path.GetDirectoryName(file)?.Replace('\\', '/') ?? string.Empty).Distinct(StringComparer.Ordinal))
        {
            var package = NearestPackage(repository, directory);
            if (package is null || commands.Any(command => command.StartsWith(package.Value.Folder + ":", StringComparison.Ordinal)))
            {
                continue;
            }

            var scripts = package.Value.Scripts.Where(name => Regex.IsMatch(name, @"^(test|types?|typecheck|lint|format:check|build)$")).ToArray();
            if (scripts.Length > 0)
            {
                commands.Add($"{package.Value.Folder}: " + string.Join(", ", scripts.Select(name => $"npm run {name}")));
            }
        }

        return commands;
    }

    private static (string Folder, string[] Scripts)? NearestPackage(string repository, string directory)
    {
        for (var current = directory; ; current = current.Contains('/', StringComparison.Ordinal) ? current[..current.LastIndexOf('/')] : string.Empty)
        {
            var package = Path.Combine(repository, current, "package.json");
            if (File.Exists(package))
            {
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(package));
                    var scripts = document.RootElement.TryGetProperty("scripts", out var found)
                        ? found.EnumerateObject().Select(property => property.Name).ToArray()
                        : [];
                    return (current.Length == 0 ? "." : current, scripts);
                }
                catch (JsonException)
                {
                    return null;
                }
            }

            if (current.Length == 0)
            {
                return null;
            }
        }
    }

    private static List<JsonElement> ReadItems(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty("items", out var items) ? items.EnumerateArray().Select(item => item.Clone()).ToList() : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static bool ScopeCovers(string scope, string path)
    {
        var pattern = "^" + Regex.Escape(scope).Replace(@"\*\*", ".*", StringComparison.Ordinal).Replace(@"\*", "[^/]*", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(path, pattern, RegexOptions.CultureInvariant);
    }

    private static string? ReadOrNull(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
