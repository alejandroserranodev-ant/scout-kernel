using Scout.Core.Repository;

namespace Scout.Core.Kernel;

/// <summary>The path inventory published with a kernel.</summary>
public static class KernelTree
{
    /// <summary>Repository-relative file paths as a JSON array.</summary>
    public const string RelativePath = "architecture/tree.json";

    internal static string Render(RepositoryDescriptor repository) =>
        KernelJson.Serialize((repository.InventoryPaths ?? repository.Files.Select(file => file.RelativePath))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
}
