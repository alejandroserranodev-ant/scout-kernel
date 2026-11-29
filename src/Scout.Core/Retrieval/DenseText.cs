using System.Text;

namespace Scout.Core.Retrieval;

/// <summary>
/// Builds the text a dense model reads for a card.
/// </summary>
/// <remarks>
/// A dense model reads prose, not a bag of terms. The text keeps the card's name, its summary and its neighbour
/// names, and spells an identifier out in words ("waLink" also reads "wa link"), because that is the form in which
/// a question mentions it. The length is bounded so a card with a long neighbour list cannot dominate the cost.
/// </remarks>
public static class DenseText
{
    private const int MaxLength = 500;
    private const int MaxSourceCharacters = 1500;

    /// <summary>
    /// Builds the text for a card.
    /// </summary>
    /// <param name="card">The card to describe.</param>
    /// <returns>The text to embed.</returns>
    public static string Build(RetrievalCard card)
    {
        ArgumentNullException.ThrowIfNull(card);

        var builder = new StringBuilder();
        builder.Append(card.Kind).Append(": ").Append(card.Name);
        if (!card.Name.Contains(' ', StringComparison.Ordinal))
        {
            builder.Append(" (").AppendJoin(' ', IdentifierTokenizer.Tokenize(card.Name)).Append(')');
        }

        builder.Append(". ").Append(card.Summary);
        if (card.Related.Count > 0)
        {
            builder.Append(" Related: ").AppendJoin(", ", card.Related);
        }

        return builder.Length <= MaxLength ? builder.ToString() : builder.ToString(0, MaxLength);
    }

    /// <summary>Builds bounded embedding input using a card's source range when available.</summary>
    /// <param name="card">The card to describe.</param>
    /// <param name="sourceLines">Lines from the live source file at compile time.</param>
    /// <returns>A description followed by a bounded source excerpt for the local model.</returns>
    public static string BuildWithSource(RetrievalCard card, IReadOnlyList<string>? sourceLines)
    {
        var description = Build(card);
        if (sourceLines is null || sourceLines.Count == 0 ||
            card.Kind is not (KnownCardKinds.Symbol or KnownCardKinds.Contract or KnownCardKinds.File))
        {
            return description;
        }

        var startText = card.Facets.FirstOrDefault(facet => facet.Name == KnownFacetNames.Line).Value;
        var endText = card.Facets.FirstOrDefault(facet => facet.Name == KnownFacetNames.EndLine).Value;
        var start = int.TryParse(startText, out var startLine) ? startLine - 1 : 0;
        var end = int.TryParse(endText, out var endLine) ? endLine : sourceLines.Count;
        if (start < 0 || start >= sourceLines.Count || end <= start)
        {
            return description;
        }

        var excerpt = new StringBuilder();
        for (var index = start; index < Math.Min(end, sourceLines.Count) && excerpt.Length < MaxSourceCharacters; index++)
        {
            excerpt.AppendLine(sourceLines[index]);
        }

        if (excerpt.Length > MaxSourceCharacters)
        {
            excerpt.Length = MaxSourceCharacters;
        }

        return description + "\nSource excerpt:\n" + excerpt;
    }
}
