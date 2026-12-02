using Scout.Core.Retrieval;

namespace Scout.Cli.Workspace;

/// <summary>
/// Turns a task written in plain language into the distinct words worth searching for: identifier-aware, without the words
/// every sentence has (English and Spanish, because the person asking and the code are often in different languages).
/// </summary>
internal static class QueryWords
{
    private const int MinimumLength = 3;

    private static readonly HashSet<string> Common = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "from", "that", "this", "into", "when", "then", "than", "they", "them", "have", "been", "were",
        "what", "which", "while", "without", "about", "after", "before", "make", "makes", "made", "using", "used", "uses", "also",
        "each", "only", "same", "more", "most", "other", "some", "such", "their", "there", "these", "those", "will", "would",
        "should", "could", "want", "need", "needs", "please", "add", "new", "can", "you", "your", "are", "not", "but", "all",
        "que", "quiero", "como", "para", "por", "con", "una", "uno", "unos", "unas", "los", "las", "del", "debe", "deben", "puede",
        "pueden", "sea", "sean", "crees", "crea", "crear", "haz", "hacer", "hace", "usa", "usar", "esto", "esta", "este", "ese",
        "esa", "eso", "mas", "muy", "pero", "sin", "sobre", "desde", "hasta", "cuando", "donde", "tambien", "todo", "toda",
        "todos", "todas", "nuevo", "nueva", "ahora", "favor", "necesito", "necesita", "hay", "ser", "tiene", "tengo"
    };

    private static readonly HashSet<string> SpanishFiller = new(StringComparer.Ordinal)
    {
        "que", "quiero", "como", "para", "por", "con", "una", "uno", "unos", "unas", "los", "las", "del", "debe", "deben", "puede", "pueden",
        "sea", "sean", "crees", "crea", "crear", "haz", "hacer", "hace", "usa", "usar", "esto", "esta", "este", "ese", "esa", "eso", "mas",
        "muy", "pero", "sin", "sobre", "desde", "hasta", "cuando", "donde", "tambien", "todo", "toda", "todos", "todas", "nuevo", "nueva"
    };

    /// <summary>The Spanish filler words the task contains: a sign it is written in a different language than a repository of English code.</summary>
    internal static IReadOnlyList<string> SpanishFillerIn(string? task) =>
        IdentifierTokenizer.Tokenize(task).Where(SpanishFiller.Contains).Distinct(StringComparer.Ordinal).ToArray();

    internal static IReadOnlyList<string> From(string? task) =>
        IdentifierTokenizer.Tokenize(task)
            .Where(term => term.Length >= MinimumLength && !Common.Contains(term) && !term.All(char.IsAsciiDigit))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    /// <summary>An FTS5 expression matching any of the words; each is quoted so a word is never read as an operator.</summary>
    internal static string MatchAny(IEnumerable<string> words) =>
        string.Join(" OR ", words.Select(word => "\"" + word.Replace("\"", string.Empty, StringComparison.Ordinal) + "\""));
}
