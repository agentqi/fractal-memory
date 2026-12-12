using FractalMemory.Core.Application.Services;
using FractalMemory.Core.Domain.Enums;
using FractalMemory.Core.Domain.Models;

namespace FractalMemory.Core.Infrastructure.Files;

public sealed class ExportService(
    IReadService readService,
    IRepositoryService repositoryService,
    INodeService nodeService,
    IStructuredMemoryService structuredMemoryService) : IExportService
{
    public async Task<ExportDocument> ExportAsync(
        string workingDirectory,
        string nodePath,
        ExportMode? mode,
        CancellationToken cancellationToken)
    {
        var repositoryRoot = repositoryService.FindRepositoryRoot(workingDirectory)
            ?? throw new InvalidOperationException("No FractalMemory repository found.");
        var config = await repositoryService.LoadConfigAsync(repositoryRoot, cancellationToken);
        mode ??= config.DefaultExportMode;
        if (!Enum.IsDefined(mode.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), "Export mode must be Compact, Standard, or Verbose.");
        }

        var depth = mode switch
        {
            ExportMode.Compact => RetrievalDepth.Orientation,
            ExportMode.Standard => RetrievalDepth.Deep,
            ExportMode.Verbose => RetrievalDepth.Deep,
            _ => RetrievalDepth.Orientation,
        };

        var node = await nodeService.GetNodeAsync(repositoryRoot, nodePath, cancellationToken);
        var opened = await ReadService.ProjectSnapshotAsync(readService, repositoryRoot, node, depth, cancellationToken);
        var evidence = FractalMemory.Core.Infrastructure.Search.SearchService.BuildNodeEvidence(node, config.Retrieval.MaxSnippetLines);
        var answerContext = structuredMemoryService.BuildAnswerContext(
            node,
            evidence,
            config.Retrieval.AnswerTopK,
            config.Retrieval.DiagnosticTopK);

        return new ExportDocument
        {
            RelativePath = opened.RelativePath,
            Title = opened.Title,
            Mode = mode.Value,
            Summary = opened.Summary,
            CurrentState = opened.CurrentState ?? string.Empty,
            Children = opened.Children,
            TimelineHighlights = opened.RecentTimeline,
            DecisionHighlights = opened.RecentDecisions,
            AnswerContext = answerContext,
        };
    }
}
