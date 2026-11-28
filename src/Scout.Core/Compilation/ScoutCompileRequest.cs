namespace Scout.Core.Compilation;

/// <summary>
/// Describes one repository-to-kernel compilation request.
/// </summary>
/// <param name="RepositoryPath">The source repository root.</param>
/// <param name="OutputPath">An optional kernel output directory.</param>
public sealed record ScoutCompileRequest(string RepositoryPath, string? OutputPath = null)
{
    /// <summary>A serialized snapshot of active rules validated by the caller.</summary>
    public string? RulesJson { get; init; }

    /// <summary>A serialized snapshot of project knowledge supplied by the caller.</summary>
    public string? KnowledgeJson { get; init; }

    /// <summary>Permit an inventory-only kernel when no loadable project was found.</summary>
    public bool AllowLayoutOnly { get; init; }
}
