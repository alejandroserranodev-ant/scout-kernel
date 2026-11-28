using Scout.Cli.Commands;
using Scout.Tests.Support;

namespace Scout.Tests.Cli;

public sealed class KnowledgeCommandTests
{
    [Fact]
    public async Task FindsProjectKnowledgeBeforeAndAfterCompilation()
    {
        using var repository = TemporaryRepository.CopyFixture("MinimalMarkdownRepository", "project-knowledge");
        repository.WriteFile("docs/port.md", "Map the foreign keys before switching consumers.");
        var root = repository.RootPath;
        var kernel = Path.Combine(repository.WorkspacePath, "project.scout");
        using var output = new StringWriter();
        using var error = new StringWriter();

        var added = await KnowledgeCommand.RunAsync(
            ["add", "port-project", "--kind", "workflow", "--title", "Migración del proyecto",
                "--source", "docs/port.md", "--file", Path.Combine(root, "docs", "port.md"), "--repository", root],
            output, error, CancellationToken.None).ConfigureAwait(true);
        Assert.Equal(ExitCodes.Success, added);

        var live = await KnowledgeCommand.RunAsync(
            ["query", "migracion", "--kind", "workflow", "--repository", root],
            output, error, CancellationToken.None).ConfigureAwait(true);
        Assert.Equal(ExitCodes.Success, live);
        Assert.Contains("[workflow] port-project", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Map the foreign keys", output.ToString(), StringComparison.Ordinal);

        Assert.Equal(ExitCodes.Success, await CompileCommand.RunAsync(
            [root, "--output", kernel], output, error, CancellationToken.None).ConfigureAwait(true));
        using var unified = new StringWriter();
        Assert.Equal(ExitCodes.Success, await QueryCommand.RunAsync(
            ["foreign keys", "--kernel", kernel, "--kind", "knowledge", "--json"], unified, error)
            .ConfigureAwait(true));
        Assert.Contains("port-project", unified.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Map the foreign keys", unified.ToString(), StringComparison.Ordinal);
        var snapshot = await KnowledgeCommand.RunAsync(
            ["query", "foreign keys", "--kernel", kernel],
            output, error, CancellationToken.None).ConfigureAwait(true);
        Assert.Equal(ExitCodes.Success, snapshot);
        Assert.DoesNotContain("Map the foreign keys", output.ToString(), StringComparison.Ordinal);

        var show = await KnowledgeCommand.RunAsync(
            ["show", "port-project", "--kernel", kernel],
            output, error, CancellationToken.None).ConfigureAwait(true);
        Assert.Equal(ExitCodes.Success, show);
        Assert.Contains("Map the foreign keys", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, error.ToString());
    }

    [Fact]
    public async Task AddingKnowledgeRefreshesAnInstalledCustomKernel()
    {
        using var repository = TemporaryRepository.CopyFixture("MinimalMarkdownRepository", "refresh-knowledge");
        var root = repository.RootPath;
        var kernel = Path.Combine(repository.WorkspacePath, "custom.scout");
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(ExitCodes.Success, await InstallCommand.RunAsync(
            ["codex", "--root", root, "--kernel", kernel], output, error).ConfigureAwait(true));
        repository.WriteFile("unique-schema.txt", "A purple platypus references the archive table.");
        Assert.Equal(ExitCodes.Success, await KnowledgeCommand.RunAsync(
            ["add", "schema-note", "--kind", "schema", "--title", "Database notes", "--source", "schema",
                "--file", Path.Combine(root, "unique-schema.txt"), "--repository", root],
            output, error, CancellationToken.None).ConfigureAwait(true));
        using var answer = new StringWriter();
        Assert.Equal(ExitCodes.Success, await QueryCommand.RunAsync(
            ["purple platypus", "--kernel", kernel, "--json"], answer, error).ConfigureAwait(true));
        Assert.Contains("schema-note", answer.ToString(), StringComparison.Ordinal);
    }
}
