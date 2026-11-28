using Scout.Core.Repository;
using Scout.Tests.Support;

namespace Scout.Tests.Repository;

public sealed class GitIgnoreDiscoveryTests
{
    [Fact]
    public async Task FilesIgnoredByGitAreNotDiscovered()
    {
        using var repository = TemporaryRepository.CopyFixture("MinimalCSharpRepository", "gitignore-filter");
        repository.WriteFile(".gitignore", "generated-output/\n");
        repository.WriteFile("generated-output/Bundle.cs", "class Bundle { }");
        repository.WriteFile("generated-output/result.bin", "ignored");
        repository.WriteFile("config/service.toml", "enabled = true");
        await repository.InitializeWorkspaceGitRepositoryAsync().ConfigureAwait(true);

        var descriptor = await new RepositoryDiscovery([".cs"]).DiscoverAsync(repository.RootPath).ConfigureAwait(true);

        Assert.DoesNotContain(descriptor.Files, file => file.RelativePath.StartsWith("generated-output/", StringComparison.Ordinal));
        Assert.Contains(descriptor.Files, file => file.RelativePath.EndsWith("Invoice.cs", StringComparison.Ordinal));
        Assert.Contains(descriptor.Diagnostics, message => message.Contains(".gitignore", StringComparison.Ordinal));
        Assert.Contains("config/service.toml", descriptor.InventoryPaths!);
        Assert.DoesNotContain(descriptor.Files, file => file.RelativePath == "config/service.toml");
        Assert.DoesNotContain("generated-output/result.bin", descriptor.InventoryPaths!);
    }

    [Fact]
    public async Task OutsideAGitRepositoryNothingIsFiltered()
    {
        using var repository = TemporaryRepository.CopyFixture("MinimalCSharpRepository", "gitignore-none");
        repository.WriteFile(".gitignore", "generated-output/\n");
        repository.WriteFile("generated-output/Bundle.cs", "class Bundle { }");

        var descriptor = await new RepositoryDiscovery([".cs"]).DiscoverAsync(repository.RootPath).ConfigureAwait(true);

        Assert.Contains(descriptor.Files, file => file.RelativePath == "generated-output/Bundle.cs");
    }
}
