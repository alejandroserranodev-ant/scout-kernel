using System.Text.Json;
using Scout.Analysis.CSharp;
using Scout.Cli.Commands;
using Scout.Core.Compilation;
using Scout.Retrieval.Sqlite;
using Scout.Tests.Support;

namespace Scout.Tests.Retrieval;

public sealed class BriefCommandTests
{
    private static async Task<string> CompileMinimalCSharpKernelAsync(TemporaryRepository repository, string name)
    {
        var kernel = Path.Combine(repository.WorkspacePath, name);
        await new ScoutCompiler([new CSharpLanguageAnalyzer()], indexWriter: new SqliteRetrievalIndexWriter())
            .CompileAsync(new ScoutCompileRequest(repository.RootPath, kernel))
            .ConfigureAwait(true);
        return kernel;
    }

    [Fact]
    public async Task ReturnsEditSitesWithALineAndNoActiveRules()
    {
        using var repository = TemporaryRepository.CopyFixture("MinimalCSharpRepository", "brief-basic");
        var kernel = await CompileMinimalCSharpKernelAsync(repository, "brief.scout").ConfigureAwait(true);

        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await BriefCommand
            .RunAsync(["invoice", "--kernel", kernel, "--repository", repository.RootPath, "--json", "--limit", "5"], output, error)
            .ConfigureAwait(true);

        Assert.Equal(ExitCodes.Success, exitCode);
        var answer = JsonDocument.Parse(output.ToString()).RootElement;
        var sites = answer.GetProperty("Sites");
        Assert.True(sites.GetArrayLength() > 0);
        Assert.Equal(
            "No active rules are defined for this repository.",
            answer.GetProperty("RulesStatus").GetString());
        Assert.Equal(0, answer.GetProperty("Rules").GetArrayLength());
    }

    [Fact]
    public async Task DropsLowerPrioritySitesToFitATightTokenBudget()
    {
        using var repository = TemporaryRepository.CopyFixture("MinimalCSharpRepository", "brief-budget");
        var kernel = await CompileMinimalCSharpKernelAsync(repository, "brief-budget.scout").ConfigureAwait(true);

        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await BriefCommand
            .RunAsync(["invoice", "--kernel", kernel, "--json", "--limit", "8", "--max-tokens", "15"], output, error)
            .ConfigureAwait(true);

        Assert.Equal(ExitCodes.Success, exitCode);
        var answer = JsonDocument.Parse(output.ToString()).RootElement;
        Assert.True(answer.GetProperty("TruncatedCount").GetInt32() > 0);
        Assert.True(answer.GetProperty("Sites").GetArrayLength() >= 1);
    }

    [Fact]
    public async Task RequiresAKernelOption()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exitCode = await BriefCommand.RunAsync(["a task"], output, error).ConfigureAwait(true);

        Assert.Equal(ExitCodes.Usage, exitCode);
    }

    [Fact]
    public async Task ReportsDeletedIndexedFilesAsStale()
    {
        using var repository = TemporaryRepository.CopyFixture("MinimalCSharpRepository", "brief-deleted");
        var kernel = await CompileMinimalCSharpKernelAsync(repository, "deleted.scout").ConfigureAwait(true);
        File.Delete(Path.Combine(repository.RootPath, "src", "Billing", "Domain", "Invoice.cs"));
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.Equal(ExitCodes.Success, await BriefCommand.RunAsync(
            ["Invoice", "--kernel", kernel, "--repository", repository.RootPath, "--json", "--limit", "10"],
            output, error).ConfigureAwait(true));
        var sites = JsonDocument.Parse(output.ToString()).RootElement.GetProperty("Sites").EnumerateArray();
        Assert.Contains(sites, site => site.GetProperty("RelativePath").GetString() == "src/Billing/Domain/Invoice.cs" &&
            site.GetProperty("Stale").GetBoolean());
    }

    [Fact]
    public async Task WarnsWhenTheRepositoryForRulesIsUnavailable()
    {
        using var repository = TemporaryRepository.CopyFixture("MinimalCSharpRepository", "brief-no-repo");
        var kernel = await CompileMinimalCSharpKernelAsync(repository, "brief-no-repo.scout").ConfigureAwait(true);
        using var output = new StringWriter();
        using var error = new StringWriter();

        Assert.Equal(ExitCodes.Success, await BriefCommand.RunAsync(
            ["invoice", "--kernel", kernel, "--repository", Path.Combine(repository.WorkspacePath, "missing"), "--json"],
            output, error).ConfigureAwait(true));
        var answer = JsonDocument.Parse(output.ToString()).RootElement;
        Assert.Contains("could not be determined", answer.GetProperty("RulesStatus").GetString(), StringComparison.Ordinal);
    }
}
