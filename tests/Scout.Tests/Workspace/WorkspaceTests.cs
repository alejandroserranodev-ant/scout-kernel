using System.Text.Json.Nodes;
using Scout.Cli.Install;
using Scout.Cli.Workspace;
using Scout.Core.Retrieval;

namespace Scout.Tests.Workspace;

public sealed class WorkspaceTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "Scout.Tests", Guid.NewGuid().ToString("N"));
    private readonly string kernel;

    public WorkspaceTests()
    {
        Directory.CreateDirectory(root);
        kernel = Path.Combine(root, ".kernel");
        Directory.CreateDirectory(kernel);
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void OutlineOfScriptListsExportedDeclarationsWithTheirLine()
    {
        var entries = FileOutline.Of("src/a.ts", "const hidden = 1;\nexport function issueInvoice(id: string) {\n}\nexport const total = (a: number) => a;\nexport class Repo {}\n");

        Assert.Equal(["issueInvoice", "total", "Repo"], entries.Select(entry => entry.Name));
        Assert.Equal(2, entries[0].Line);
        Assert.All(entries, entry => Assert.True(entry.Exported));
    }

    [Fact]
    public void OutlineOfMarkdownListsHeadingsAndOfJsonKeepsShortWording()
    {
        Assert.Equal(["Title", "Part"], FileOutline.Of("README.md", "# Title\ntext\n## Part\n").Select(entry => entry.Name));
        var texts = FileOutline.Of("copy.json", "{\n  \"pay\": \"Pay now\",\n  \"cancel\": \"Cancel\"\n}");
        Assert.Contains(texts, entry => entry.Kind == "text" && entry.Signature == "pay: Pay now");
    }

    [Fact]
    public void QueryWordsDropFillerInBothLanguagesAndSplitIdentifiers()
    {
        var words = QueryWords.From("quiero que crees un modulo para coolingDownUnlessRetried with the invoices");

        Assert.Contains("cooling", words);
        Assert.Contains("retried", words);
        Assert.Contains("invoices", words);
        Assert.DoesNotContain("quiero", words);
        Assert.DoesNotContain("para", words);
        Assert.DoesNotContain("the", words);
    }

    [Fact]
    public async Task LocateFindsTheFileByWordsAndByWhatSimilarPastWorkChanged()
    {
        await BuildRepositoryAsync();
        using var search = WorkspaceSearch.Open(kernel)!;

        var found = search.Locate("issue an invoice", 5);

        Assert.Contains(found.Files.Take(3), file => file.Path == "src/billing/invoiceService.ts");
        Assert.Contains(found.Tasks, task => task.Subject.Contains("invoice issuing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocateLeavesOutTheCommitItIsTold()
    {
        await BuildRepositoryAsync();
        using var search = WorkspaceSearch.Open(kernel)!;
        var first = search.Locate("add invoice issuing endpoint", 5).Tasks.First(task => task.Subject.Contains("invoice issuing", StringComparison.Ordinal));

        var without = search.Locate("add invoice issuing endpoint", 5, first.Hash);

        Assert.DoesNotContain(without.Tasks, task => task.Hash == first.Hash);
    }

    [Fact]
    public async Task ScaffoldsShowWhatTheProjectCreatedLastTimeForSomethingSimilar()
    {
        await BuildRepositoryAsync();
        using var search = WorkspaceSearch.Open(kernel)!;

        var scaffold = Assert.Single(search.Scaffolds("add a new invoice issuing endpoint", 1));

        Assert.Contains("src/billing/invoiceService.ts", scaffold.Created);
        Assert.Contains("src/billing/invoiceRoutes.json", scaffold.Created);
    }

    [Fact]
    public async Task ReviewFlagsAnImportThatResolvesToNothingAndANewDeclarationThatLooksLikeAnExistingOne()
    {
        await BuildRepositoryAsync();
        File.AppendAllText(Path.Combine(root, "src/billing/invoiceService.ts"),
            "\nimport { gone } from './missing';\nexport function buildInvoiceSummaryReportFull(id: string) { return id; }\n");

        var findings = await ReviewEngine.ReviewFileAsync(root, kernel, "src/billing/invoiceService.ts", CancellationToken.None);

        Assert.Contains(findings, finding => finding.Kind == "import" && finding.Message.Contains("'./missing'", StringComparison.Ordinal));
        Assert.Contains(findings, finding => finding.Kind == "duplicate" && finding.Message.Contains("buildInvoiceSummaryReport", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReviewSaysNothingAboutACleanEditAndDoesNotRepeatItself()
    {
        await BuildRepositoryAsync();
        Assert.Empty(await ReviewEngine.ReviewFileAsync(root, kernel, "src/billing/invoiceService.ts", CancellationToken.None));

        File.AppendAllText(Path.Combine(root, "src/billing/invoiceService.ts"), "\nimport { gone } from './missing';\n");
        Assert.Single(await ReviewEngine.ReviewFileAsync(root, kernel, "src/billing/invoiceService.ts", CancellationToken.None));
        Assert.Empty(await ReviewEngine.ReviewFileAsync(root, kernel, "src/billing/invoiceService.ts", CancellationToken.None));
    }

    [Fact]
    public async Task PackNamesTheFilesToEditThePrecedentAndTheRulesOfTheProject()
    {
        await BuildRepositoryAsync();
        using var search = WorkspaceSearch.Open(kernel)!;

        var plan = PackBuilder.Build(root, kernel, search, "add a new invoice issuing endpoint", 1500);

        Assert.Contains("src/billing/invoiceService.ts", plan, StringComparison.Ordinal);
        Assert.Contains("Precedent", plan, StringComparison.Ordinal);
        Assert.Contains("Never log secrets", plan, StringComparison.Ordinal);
        Assert.Contains("L1 export function issueInvoice", plan, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VectorsLetMeaningFindWhatWordsCannot()
    {
        await BuildRepositoryAsync();
        var cache = new InMemoryCache();
        var count = await WorkspaceVectors.BuildAsync(root, kernel, new KeywordModel(), null, CancellationToken.None, cache);
        using var search = WorkspaceSearch.Open(kernel)!;

        var query = (await new KeywordModel().EmbedAsync(["facturar"])).Select(WorkspaceVectors.Normalize).Single();
        var ranked = search.Dense(query, WorkspaceVectors.FileKind, 3);

        Assert.True(count > 0);
        Assert.DoesNotContain(ranked, card => card.Key == "docs/notes.md");
        Assert.Contains(ranked, card => card.Key == "src/billing/invoiceService.ts");
    }

    [Fact]
    public async Task LedgerCountsPlansAndFindingsWithoutKeepingAnyText()
    {
        await Ledger.RecordAsync(kernel, "plan", 4000, CancellationToken.None);
        await Ledger.RecordAsync(kernel, "review:impact,duplicate", 300, CancellationToken.None);

        var summary = Ledger.Summarize(kernel);

        Assert.Equal(1, summary.Plans);
        Assert.Equal(1, summary.Reviews);
        Assert.Equal(1075, Ledger.Tokens(summary.InjectedChars));
        Assert.Equal(1, summary.FindingKinds["impact"]);
    }

    [Fact]
    public void InstallingTheSessionHooksAddsThePlanAndTheEditReviewAndUninstallRemovesThem()
    {
        var settings = new JsonObject();

        Assert.True(ScoutSessionHooks.Configure(settings, "claude", install: true));
        var post = settings["hooks"]!["PostToolUse"]!.AsArray()[0]!;
        Assert.Equal("Edit|Write|MultiEdit", (string?)post["matcher"]);
        Assert.NotNull(settings["hooks"]!["UserPromptSubmit"]);

        Assert.True(ScoutSessionHooks.Configure(settings, "claude", install: false));
        Assert.Null(settings["hooks"]);
    }

    [Fact]
    public void PackedVectorsKeepTheirDirectionAndUnitLength()
    {
        var restored = WorkspaceVectors.Unpack(WorkspaceVectors.Pack([3f, 4f]));

        Assert.Equal(0.6f, restored[0], 3);
        Assert.Equal(0.8f, restored[1], 3);
    }

    private async Task BuildRepositoryAsync()
    {
        Write("AGENTS.md", "# Rules that never change\n- Never log secrets or personal data.\n- Reuse before writing.\n");
        Write("src/billing/invoiceService.ts", "export function issueInvoice(id: string) { return id; }\nexport function buildInvoiceSummaryReport(id: string) { return id; }\n");
        Write("src/billing/invoiceRoutes.json", "{\n  \"issue\": \"/invoices\"\n}\n");
        Write("src/billing/invoiceService.test.ts", "import { issueInvoice } from './invoiceService';\n");
        await GitProcess.RunAsync(root, ["init", "--quiet"]);
        await Commit("add invoice issuing endpoint");
        Write("docs/notes.md", "# Notes\nunrelated text about holidays\n");
        await Commit("write notes about holidays");
        await WorkspaceIndexBuilder.BuildAsync(root, kernel, cancellationToken: CancellationToken.None);
    }

    private async Task Commit(string subject)
    {
        await GitProcess.RunAsync(root, ["add", "-A"]);
        await GitProcess.RunAsync(root, ["-c", "user.name=Scout Tests", "-c", "user.email=scout-tests@example.invalid", "commit", "--quiet", "-m", subject]);
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>A stand-in model: the words "invoice", "factura" and "facturar" share one axis, everything else another.</summary>
    private sealed class KeywordModel : IDenseEmbeddingModel
    {
        public string ModelId => "test:keyword";

        public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<float[]>>(texts.Select(text =>
                text.Contains("invoice", StringComparison.OrdinalIgnoreCase) || text.Contains("factur", StringComparison.OrdinalIgnoreCase)
                    ? AboutInvoices()
                    
                    : AboutAnythingElse()).ToArray());

        private static float[] AboutInvoices() => [1f, 0f];

        private static float[] AboutAnythingElse() => [0f, 1f];
    }

    private sealed class InMemoryCache : IDenseEmbeddingCache
    {
        private readonly Dictionary<string, float[]> store = [];

        public IReadOnlyDictionary<string, float[]> GetMany(string modelId, IReadOnlyCollection<string> textHashes) =>
            textHashes.Where(store.ContainsKey).ToDictionary(hash => hash, hash => store[hash], StringComparer.Ordinal);

        public void PutMany(string modelId, IReadOnlyDictionary<string, float[]> vectors)
        {
            foreach (var (hash, vector) in vectors)
            {
                store[hash] = vector;
            }
        }
    }
}
