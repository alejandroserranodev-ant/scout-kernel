using System.Text.Json;
using System.Text.Json.Nodes;
using Scout.Cli.Commands;
using Scout.Cli.Install;
using Scout.Cli.Knowledge;
using Scout.Tests.Support;

namespace Scout.Tests.Cli;

public sealed class SessionHookTests
{
    [Theory]
    [InlineData("codex")]
    [InlineData("claude")]
    public async Task EmitsScopedContextForStartupAndAnOrdinaryPrompt(string client)
    {
        using var project = TemporaryRepository.CopyFixture("MinimalMarkdownRepository", "session-hook");
        var root = project.RootPath;
        var kernel = Path.Combine(project.WorkspacePath, "custom kernel.scout");
        ScoutSessionHooks.SaveBinding(Path.Combine(root, "." + client), kernel, dryRun: false);
        KnowledgeStore.Save(root, new KnowledgeEntry("port-project", "workflow", "Migration workflow", "docs/port.md",
            "Copy the schema before switching clients."), replace: false);
        using var compileOutput = new StringWriter();
        using var compileError = new StringWriter();
        Assert.Equal(ExitCodes.Success, await CompileCommand.RunAsync(
            [root, "--output", kernel], compileOutput, compileError, CancellationToken.None).ConfigureAwait(true));
        var nested = Path.Combine(root, "src");
        Directory.CreateDirectory(nested);

        var start = await InvokeAsync(client, "SessionStart", nested, null).ConfigureAwait(true);
        Assert.Contains(JsonSerializer.Serialize(kernel), start, StringComparison.Ordinal);
        Assert.Contains("impact", start, StringComparison.Ordinal);
        var context = await InvokeAsync(client, "UserPromptSubmit", nested, "find the migration workflow").ConfigureAwait(true);
        Assert.Contains(".scout/knowledge/port-project.json", context, StringComparison.Ordinal);
        Assert.DoesNotContain("Copy the schema", context, StringComparison.Ordinal);
        Assert.DoesNotContain("find the migration workflow", context, StringComparison.Ordinal);
    }

    [Fact]
    public void ReinstallAndUninstallPreserveOtherHandlers()
    {
        var settings = JsonNode.Parse("""
            {"hooks":{"UserPromptSubmit":[{"hooks":[{"type":"command","command":"other-hook"}]}]}}
            """)!.AsObject();
        var original = settings.ToJsonString();
        Assert.True(ScoutSessionHooks.Configure(settings, "codex", install: true));
        Assert.False(ScoutSessionHooks.Configure(settings, "codex", install: true));
        Assert.True(ScoutSessionHooks.Configure(settings, "codex", install: false));
        Assert.Equal(original, settings.ToJsonString());
    }

    [Fact]
    public async Task MissingKernelProducesAnActionableFallback()
    {
        using var project = TemporaryRepository.CopyFixture("MinimalMarkdownRepository", "session-missing");
        ScoutSessionHooks.SaveBinding(Path.Combine(project.RootPath, ".codex"),
            Path.Combine(project.WorkspacePath, "missing.scout"), dryRun: false);
        var context = await InvokeAsync("codex", "UserPromptSubmit", project.RootPath, "find the checkout")
            .ConfigureAwait(true);
        Assert.Contains("search is unavailable", context, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartupPointsToReferencePracticesWhenNoConventionsWereDetected()
    {
        using var project = TemporaryRepository.CopyFixture("MinimalMarkdownRepository", "session-reference");
        var kernel = Path.Combine(project.WorkspacePath, "reference.scout");
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(ExitCodes.Success, await CompileCommand.RunAsync(
            [project.RootPath, "--output", kernel], output, error, CancellationToken.None).ConfigureAwait(true));
        var reference = Path.Combine(kernel, "conventions", "reference.md");
        Assert.True(File.Exists(reference));
        Assert.Contains("not detected project conventions", File.ReadAllText(reference), StringComparison.Ordinal);
        ScoutSessionHooks.SaveBinding(Path.Combine(project.RootPath, ".codex"), kernel, dryRun: false);

        var context = await InvokeAsync("codex", "SessionStart", project.RootPath, null).ConfigureAwait(true);
        Assert.Contains("conventions/reference.md", context, StringComparison.Ordinal);
        Assert.DoesNotContain("Identify the normal entry point", context, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PromptReturnsEachMatchingFileOnlyOnce()
    {
        using var project = TemporaryRepository.CopyFixture("MinimalCSharpRepository", "session-distinct");
        var kernel = Path.Combine(project.WorkspacePath, "distinct.scout");
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(ExitCodes.Success, await CompileCommand.RunAsync(
            [project.RootPath, "--output", kernel], output, error, CancellationToken.None).ConfigureAwait(true));
        ScoutSessionHooks.SaveBinding(Path.Combine(project.RootPath, ".codex"), kernel, dryRun: false);
        var context = await InvokeAsync("codex", "UserPromptSubmit", project.RootPath, "invoice")
            .ConfigureAwait(true);
        const string path = "src/Billing/Domain/Invoice.cs";
        Assert.Contains(path, context, StringComparison.Ordinal);
        Assert.Equal(context.IndexOf(path, StringComparison.Ordinal), context.LastIndexOf(path, StringComparison.Ordinal));
    }

    private static async Task<string> InvokeAsync(string client, string eventName, string cwd, string? prompt)
    {
        using var input = new StringReader(JsonSerializer.Serialize(new { cwd, hook_event_name = eventName, prompt }));
        using var output = new StringWriter();
        Assert.Equal(ExitCodes.Success, await SessionHookCommand.RunAsync([client], input, output, CancellationToken.None)
            .ConfigureAwait(true));
        using var result = JsonDocument.Parse(output.ToString());
        var hook = result.RootElement.GetProperty("hookSpecificOutput");
        Assert.Equal(eventName, hook.GetProperty("hookEventName").GetString());
        return hook.GetProperty("additionalContext").GetString()!;
    }
}
