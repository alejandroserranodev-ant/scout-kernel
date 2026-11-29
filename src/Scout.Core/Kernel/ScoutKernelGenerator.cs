using Scout.Core.Intelligence;
using System.Text.Json;
using Scout.Core.Ir;
using Scout.Core.Repository;
using Scout.Core.Retrieval;

namespace Scout.Core.Kernel;

/// <summary>
/// Projects compiled facts and intelligence into a compact, atomically published Scout Kernel.
/// </summary>
public static class ScoutKernelGenerator
{
    /// <summary>
    /// Generates a Scout Kernel without performing additional source analysis or inference.
    /// </summary>
    /// <param name="repository">The discovered repository metadata.</param>
    /// <param name="structural">The structural source of truth.</param>
    /// <param name="intelligence">The intelligence previously derived from the structural graph.</param>
    /// <param name="outputPath">The kernel output directory.</param>
    /// <param name="scoutVersion">The Scout compiler version.</param>
    /// <param name="indexWriter">
    /// Serializes the retrieval index. When omitted, no index is published and the kernel is navigated by
    /// reading its index files, which costs the agent more tokens.
    /// </param>
    /// <param name="denseModel">
    /// An optional dense embedding model. When supplied, every card also gets a semantic vector and the index
    /// can answer paraphrases and abbreviations; when omitted the kernel is lexical and needs no model at all.
    /// </param>
    /// <param name="cancellationToken">A token that cancels generation before publication.</param>
    /// <returns>The generated kernel location and artifact catalog.</returns>
    public static Task<KernelGenerationResult> GenerateAsync(
        RepositoryDescriptor repository,
        StructuralSnapshot structural,
        IntelligenceSnapshot intelligence,
        string outputPath,
        string scoutVersion,
        IRetrievalIndexWriter? indexWriter = null,
        IDenseEmbeddingModel? denseModel = null,
        CancellationToken cancellationToken = default) =>
        GenerateAsync(repository, structural, intelligence, outputPath, scoutVersion, indexWriter, denseModel, null, null, cancellationToken);

    internal static async Task<KernelGenerationResult> GenerateAsync(
        RepositoryDescriptor repository,
        StructuralSnapshot structural,
        IntelligenceSnapshot intelligence,
        string outputPath,
        string scoutVersion,
        IRetrievalIndexWriter? indexWriter,
        IDenseEmbeddingModel? denseModel,
        string? rulesJson,
        string? knowledgeJson,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(structural);
        ArgumentNullException.ThrowIfNull(intelligence);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(scoutVersion);

        var fullOutputPath = Path.GetFullPath(outputPath);
        if (PathsEqual(fullOutputPath, repository.RootPath))
        {
            throw new InvalidOperationException("The Scout Kernel cannot replace the source repository.");
        }

        var retrieval = indexWriter is null
            ? null
            : await BuildRetrievalAsync(structural, intelligence, repository, indexWriter, denseModel, knowledgeJson, cancellationToken)
                .ConfigureAwait(false);

        var artifacts = KernelRenderer.Render(repository, structural, intelligence, scoutVersion, retrieval, rulesJson, knowledgeJson);
        await KernelFilePublisher.PublishAsync(fullOutputPath, artifacts, cancellationToken).ConfigureAwait(false);
        return new KernelGenerationResult(
            fullOutputPath,
            artifacts.Select(artifact => artifact.RelativePath).ToArray());
    }

    /// <summary>
    /// Refreshes an existing Scout Kernel in place, creating it when it does not yet exist.
    /// </summary>
    /// <remarks>
    /// This is the pipeline-friendly entry point for CI and scheduled refreshes: the output directory is
    /// replaced atomically when it already exists, so the agent still sees a valid kernel during the swap.
    /// </remarks>
    public static Task<KernelGenerationResult> UpdateAsync(
        RepositoryDescriptor repository,
        StructuralSnapshot structural,
        IntelligenceSnapshot intelligence,
        string outputPath,
        string scoutVersion,
        IRetrievalIndexWriter? indexWriter = null,
        IDenseEmbeddingModel? denseModel = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(structural);
        ArgumentNullException.ThrowIfNull(intelligence);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(scoutVersion);

        return GenerateAsync(
            repository,
            structural,
            intelligence,
            outputPath,
            scoutVersion,
            indexWriter,
            denseModel,
            cancellationToken);
    }

    private static async Task<RetrievalPublication> BuildRetrievalAsync(
        StructuralSnapshot structural,
        IntelligenceSnapshot intelligence,
        RepositoryDescriptor repository,
        IRetrievalIndexWriter indexWriter,
        IDenseEmbeddingModel? denseModel,
        string? knowledgeJson,
        CancellationToken cancellationToken)
    {
        var contents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in structural.SourceFiles)
        {
            try
            {
                contents[file.RelativePath] = await File
                    .ReadAllTextAsync(Scout.Core.Repository.RepositoryPath.Resolve(repository.RootPath, file.RelativePath), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (IOException)
            {
                // A file that vanished or is locked simply contributes no vocabulary; its declarations still index.
            }
        }

        var cards = RetrievalCardCompiler.Compile(structural, intelligence, FileVocabulary.Build(contents)).ToList();
        if (knowledgeJson is not null)
        {
            using var knowledge = JsonDocument.Parse(knowledgeJson);
            foreach (var entry in knowledge.RootElement.EnumerateArray())
            {
                var id = entry.GetProperty("id").GetString()!;
                var kind = entry.GetProperty("kind").GetString()!;
                var title = entry.GetProperty("title").GetString()!;
                var source = entry.GetProperty("source").GetString()!;
                var body = entry.GetProperty("body").GetString()!;
                var path = id.StartsWith("rule:", StringComparison.Ordinal)
                    ? ".scout/rules/" + id["rule:".Length..] + ".json"
                    : ".scout/knowledge/" + id + ".json";
                var terms = IdentifierTokenizer.Tokenize(body)
                    .Where(term => term.Length >= FileVocabulary.MinimumTermLength)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                cards.Add(new RetrievalCard("knowledge:" + id, KnownCardKinds.Knowledge, title, path,
                    $"{kind} ({id}), source: {source}", 0,
                    [new RetrievalFacet(KnownFacetNames.BodyTerms, string.Join(' ', terms))],
                    [id, kind, source], "knowledge/index.json"));
            }
        }
        var index = RetrievalIndex.Build(cards, new LexicalEmbeddingModel())
            .WithEdges(RetrievalEdges.Build(structural, intelligence, cards));
        if (denseModel is not null)
        {
            var linesByPath = contents.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<string>)pair.Value.Split('\n'),
                StringComparer.Ordinal);
            var vectors = await denseModel
                .EmbedAsync(cards.Select(card => DenseText.BuildWithSource(
                    card, linesByPath.GetValueOrDefault(card.RelativePath))).ToArray(), cancellationToken)
                .ConfigureAwait(false);
            index = index.WithDense(new DenseIndex(denseModel.ModelId, vectors));
        }

        var content = await indexWriter
            .SerializeAsync(index, repository.ContentFingerprint, cancellationToken)
            .ConfigureAwait(false);

        return new RetrievalPublication(
            indexWriter.RelativePath,
            indexWriter.FormatDescription,
            index.ModelId,
            cards.Count,
            index.Vocabulary.Count,
            content,
            index.Dense?.ModelId);
    }

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            comparison);
    }
}
