using Scout.Cli.Commands;
using Scout.Core.Kernel;
using Scout.Tests.Support;

namespace Scout.Tests.Cli;

public sealed class TreeCommandTests
{
    [Fact]
    public async Task ShowsOnlyTheRequestedDirectoryAndHonorsDepthAndLimit()
    {
        using var kernel = TemporaryRepository.CopyFixture("MinimalCSharpRepository", "tree");
        kernel.WriteFile(KernelTree.RelativePath, """
            ["apps/web/AGENTS.md", "apps/web/src/main.ts", "apps/web/src/components/card.tsx", "apps/api/main.py"]
            """);
        using var output = new StringWriter();
        using var error = new StringWriter();

        var result = await TreeCommand.RunAsync(
            ["apps/web", "--kernel", kernel.RootPath, "--depth", "2", "--limit", "3"],
            output, error, CancellationToken.None).ConfigureAwait(true);

        Assert.Equal(ExitCodes.Success, result);
        Assert.Equal(string.Empty, error.ToString());
        Assert.Equal(["apps/web/", "  AGENTS.md", "  src/", "    components/"],
            output.ToString().Split(Environment.NewLine).Take(4));
        Assert.Contains("1 more entries", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("card.tsx", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("main.py", output.ToString(), StringComparison.Ordinal);
    }
}
