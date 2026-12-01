using System.Text.RegularExpressions;

namespace Scout.Cli.Workspace;

/// <summary>One declaration, heading or entry of a file: enough to know what is there without reading it.</summary>
internal sealed record OutlineEntry(string Name, string Kind, int Line, bool Exported, string Signature);

/// <summary>
/// A cheap, language-aware outline of a file, read from its text: declarations with their line and signature for code, headings for
/// documents, top-level keys for data files, and the short wording of copy files. It is what an agent reads instead of the whole file.
/// </summary>
internal static class FileOutline
{
    private const int MaxSignatureChars = 120;
    private const int MaxEntries = 400;
    private const int MaxTextValueChars = 90;

    private static readonly Regex Script = new(
        @"^(?<indent>\s*)(?<export>export\s+(default\s+)?)?(?<async>async\s+)?(?<kind>function\*?|class|interface|type|enum|const|let|var|abstract\s+class)\s+(?<name>[A-Za-z_$][\w$]*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CSharp = new(
        @"^\s*(?<access>public|internal|protected|private)\s+(?:(?:static|sealed|abstract|partial|readonly|async|override|virtual|record|class|interface|enum|struct)\s+)*(?:(?<kind>class|record|interface|enum|struct)\s+(?<name>\w+)|[\w<>\[\],.?]+\s+(?<method>\w+)\s*[(<=;{])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Python = new(@"^(?<indent>\s*)(?<kind>def|class)\s+(?<name>\w+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Heading = new(@"^(?<hashes>#{1,4})\s+(?<name>.+?)\s*#*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SqlObject = new(@"^\s*create\s+(?:or\s+replace\s+)?(?<kind>table|function|policy|index|view|type|trigger)\s+(?:if\s+not\s+exists\s+)?(?<name>[\w.""]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex YamlKey = new(@"^(?<indent> {0,2})(?<name>[\w/{}.\-:]+):\s*(?<rest>.*)$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex JsonEntry = new(@"^(?<indent>\s{2,6})""(?<name>[^""]{1,80})""\s*:\s*(?<rest>.*?),?\s*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex CssRule = new(@"^(?<name>[.#][\w-]+|--[\w-]+)\s*[{:]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    internal static IReadOnlyList<OutlineEntry> Of(string path, string text)
    {
        var lines = text.Split('\n');
        var entries = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".ts" or ".tsx" or ".js" or ".jsx" or ".mjs" or ".cjs" => Collect(lines, ScriptEntry),
            ".cs" => Collect(lines, CSharpEntry),
            ".py" => Collect(lines, PythonEntry),
            ".md" or ".mdx" => Collect(lines, HeadingEntry),
            ".sql" => Collect(lines, SqlEntry),
            ".yaml" or ".yml" => Collect(lines, YamlEntry),
            ".json" => Collect(lines, JsonEntryOf),
            ".css" or ".scss" => Collect(lines, CssEntry),
            _ => []
        };
        return entries;
    }

    private static List<OutlineEntry> Collect(string[] lines, Func<string, int, OutlineEntry?> read)
    {
        var entries = new List<OutlineEntry>();
        for (var index = 0; index < lines.Length && entries.Count < MaxEntries; index++)
        {
            if (read(lines[index].TrimEnd('\r'), index + 1) is { } entry)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    private static string Short(string line) => line.Trim() is { Length: > MaxSignatureChars } text ? text[..MaxSignatureChars] + "…" : line.Trim();

    private static OutlineEntry? ScriptEntry(string line, int number)
    {
        var match = Script.Match(line);
        if (!match.Success || match.Groups["indent"].Length > 0)
        {
            return null;
        }

        var kind = match.Groups["kind"].Value;
        var exported = match.Groups["export"].Success;
        var isValue = kind is "const" or "let" or "var";
        // A plain top-level constant is noise unless it is exported or is a function.
        return isValue && !exported && !line.Contains("=>", StringComparison.Ordinal) ? null : new OutlineEntry(match.Groups["name"].Value, kind, number, exported, Short(line));
    }

    private static OutlineEntry? CSharpEntry(string line, int number)
    {
        var match = CSharp.Match(line);
        if (!match.Success)
        {
            return null;
        }

        var name = match.Groups["name"].Success ? match.Groups["name"].Value : match.Groups["method"].Value;
        var exported = match.Groups["access"].Value is "public" or "internal";
        return new OutlineEntry(name, match.Groups["kind"].Success ? match.Groups["kind"].Value : "method", number, exported, Short(line));
    }

    private static OutlineEntry? PythonEntry(string line, int number)
    {
        var match = Python.Match(line);
        return match.Success && match.Groups["indent"].Length == 0
            ? new OutlineEntry(match.Groups["name"].Value, match.Groups["kind"].Value, number, !match.Groups["name"].Value.StartsWith('_'), Short(line))
            : null;
    }

    private static OutlineEntry? HeadingEntry(string line, int number)
    {
        var match = Heading.Match(line);
        return match.Success
            ? new OutlineEntry(match.Groups["name"].Value.Trim(), "heading" + match.Groups["hashes"].Length, number, true, line.Trim())
            : null;
    }

    private static OutlineEntry? SqlEntry(string line, int number)
    {
        var match = SqlObject.Match(line);
        return match.Success ? new OutlineEntry(match.Groups["name"].Value.Trim('"'), match.Groups["kind"].Value.ToLowerInvariant(), number, true, Short(line)) : null;
    }

    private static OutlineEntry? YamlEntry(string line, int number)
    {
        var match = YamlKey.Match(line);
        return match.Success && !line.TrimStart().StartsWith('#')
            ? new OutlineEntry(match.Groups["name"].Value, "key", number, true, Short(line))
            : null;
    }

    /// <summary>Keys of a data file; a short string value is kept as the entry's text, so copy files can be searched for wording to reuse.</summary>
    private static OutlineEntry? JsonEntryOf(string line, int number)
    {
        var match = JsonEntry.Match(line);
        if (!match.Success)
        {
            return null;
        }

        var rest = match.Groups["rest"].Value.Trim();
        var isText = rest.Length > 2 && rest[0] == '"' && rest.Length - 2 <= MaxTextValueChars;
        return new OutlineEntry(match.Groups["name"].Value, isText ? "text" : "key", number, true,
            isText ? $"{match.Groups["name"].Value}: {rest.Trim('"', ',')}" : Short(line));
    }

    private static OutlineEntry? CssEntry(string line, int number)
    {
        var match = CssRule.Match(line);
        return match.Success ? new OutlineEntry(match.Groups["name"].Value, "style", number, true, Short(line)) : null;
    }
}
