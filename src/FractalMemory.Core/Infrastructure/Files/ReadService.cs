using FractalMemory.Core.Application.Services;
using FractalMemory.Core.Domain.Enums;
using FractalMemory.Core.Domain.Models;
using FractalMemory.Core.Infrastructure.Parsing;

namespace FractalMemory.Core.Infrastructure.Files;

public sealed class ReadService(
    IRepositoryService repositoryService,
    INodeService nodeService,
    IStructuredMemoryService structuredMemoryService) : IReadService
{
    public async Task<OpenNodeResult> OpenAsync(
        string workingDirectory,
        string nodePath,
        RetrievalDepth? depth,
        NodeViewType view,
        CancellationToken cancellationToken)
    {
        var repositoryRoot = repositoryService.FindRepositoryRoot(workingDirectory)
            ?? throw new InvalidOperationException("No FractalMemory repository found.");
        depth ??= (await repositoryService.LoadConfigAsync(repositoryRoot, cancellationToken)).DefaultDepth;
        if (!Enum.IsDefined(depth.Value))
        {
            throw new ArgumentOutOfRangeException(nameof(depth), "Retrieval depth must be between 0 and 3.");
        }
        if (!Enum.IsDefined(view))
        {
            throw new ArgumentOutOfRangeException(nameof(view), "Unknown node view.");
        }

        var node = await nodeService.GetNodeAsync(repositoryRoot, nodePath, cancellationToken);
        return await ProjectAsync(repositoryRoot, node, depth.Value, view, cancellationToken);
    }

    internal static async Task<OpenNodeResult> ProjectSnapshotAsync(IReadService reader, string root, MemoryNode node,
        RetrievalDepth depth, CancellationToken ct)
    {
        if (reader is ReadService service) return await service.ProjectAsync(root, node, depth, NodeViewType.Index, ct);
        var result = await reader.OpenAsync(root, node.RelativePath, depth, NodeViewType.Index, ct);
        if (result.CurrentState != node.StateContent && depth == RetrievalDepth.Deep)
            throw new InvalidOperationException("State changed during retrieval. Retry the request.");
        return result;
    }

    private async Task<OpenNodeResult> ProjectAsync(string repositoryRoot, MemoryNode node, RetrievalDepth depth,
        NodeViewType view, CancellationToken cancellationToken)
    {
        var children = await nodeService.GetChildNodesAsync(repositoryRoot, node, cancellationToken);
        var structuredState = structuredMemoryService.Parse(node.StateContent, node.RelativePath);

        var title = node.Metadata.Title ?? Path.GetFileName(node.RelativePath);
        var summary = StructuredMemoryService.MeaningfulSummary(node)
            ?? structuredState.CurrentObjective
            ?? ExtractSummary(node.IndexContent)
            ?? ExtractSummary(node.StateContent)
            ?? "No summary available.";

        var showIndex = depth >= RetrievalDepth.Orientation && view is NodeViewType.Index or NodeViewType.Children;
        var showState = depth >= RetrievalDepth.Working || view == NodeViewType.State;
        var showTimeline = depth >= RetrievalDepth.Deep || view == NodeViewType.Timeline;
        var showDecisions = depth >= RetrievalDepth.Deep || view == NodeViewType.Decisions;
        var currentState = showState
            ? depth == RetrievalDepth.Deep || view == NodeViewType.State
                ? node.StateContent
                : SummarizeWorkingState(node.StateContent)
            : null;

        return new OpenNodeResult
        {
            RelativePath = node.RelativePath,
            Title = title,
            Summary = summary,
            Depth = depth,
            View = view,
            IndexSummary = showIndex
                ? TrimToParagraphs(node.IndexContent, depth == RetrievalDepth.Working ? 2 : 3)
                : null,
            CurrentState = currentState,
            StateTruncated = showState && currentState?.Trim() != node.StateContent.Trim(),
            Children = children.Select(child => $"{child.RelativePath} - {child.Metadata.Summary ?? ExtractSummary(child.IndexContent) ?? child.Metadata.Title ?? Path.GetFileName(child.RelativePath)}").ToArray(),
            SuggestedReads = BuildSuggestedReads(node, children),
            RecentTimeline = showTimeline ? ExtractHighlights(node.TimelineContent, 3) : [],
            RecentDecisions = showDecisions ? DecisionHighlights(node.DecisionsContent) : [],
        };
    }

    private static IReadOnlyList<string> DecisionHighlights(string text)
    {
        if (!DecisionLog.TryRead(text, out var entries)) return [];
        return entries.Count == 0
            ? ExtractHighlights(MemoryMarkdown.Knowledge(text), 3)
            : entries.Where(d => d.Status == "active").TakeLast(3).Select(d => d.Content).ToArray();
    }

    private static string SummarizeWorkingState(string content)
    {
        var sections = FractalMemory.Core.Infrastructure.Search.RetrievalPipeline.ParseSections(content);
        var priorities = new[] { "Current Objective", "Current Goal", "Current State", "Active Constraints",
            "Next Best Actions", "Key Decisions in Force", "Open Questions" };
        var selected = sections
            .Where(section => priorities.Contains(section.Heading, StringComparer.OrdinalIgnoreCase) &&
                section.Lines.Any(line => !string.IsNullOrWhiteSpace(line)))
            .OrderBy(section => Array.FindIndex(priorities, heading => heading.Equals(section.Heading, StringComparison.OrdinalIgnoreCase)))
            .Take(3)
            .Select(section => $"## {section.Heading}{Environment.NewLine}{Environment.NewLine}{string.Join(Environment.NewLine, section.Lines).Trim()}")
            .ToArray();
        return selected.Length == 0 ? TrimToParagraphs(content, 2) : string.Join(Environment.NewLine + Environment.NewLine, selected);
    }

    private static IReadOnlyList<string> BuildSuggestedReads(MemoryNode node, IReadOnlyList<MemoryNode> children)
    {
        var suggestions = new List<string> { $"{node.RelativePath}/{node.StateFileName}" };
        if (!string.IsNullOrWhiteSpace(node.DecisionsContent))
        {
            suggestions.Add($"{node.RelativePath}/{node.DecisionsFileName}");
        }

        suggestions.AddRange(children.Take(3).Select(child => child.RelativePath));
        return suggestions.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static string? ExtractSummary(string content) =>
        content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.TrimStart('#', '-', '*', ' '))
            .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));

    internal static string TrimToParagraphs(string content, int maxParagraphs)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var normalized = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var paragraphs = normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(Environment.NewLine + Environment.NewLine, paragraphs.Take(maxParagraphs)).Trim();
    }

    internal static IReadOnlyList<string> ExtractHighlights(string content, int maxItems)
    {
        var candidates = content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select((line, index) => (Line: line.Trim(), Index: index))
            .Where(item => !item.Line.StartsWith('#'))
            .ToArray();

        if (candidates.Length == 0)
        {
            return [];
        }

        var dated = candidates
            .Select(item => (item.Line, item.Index, Date: TryExtractFirstDate(item.Line)))
            .Where(item => item.Date is not null)
            .ToArray();

        if (dated.Length >= maxItems)
        {
            return dated
                .OrderByDescending(item => item.Date!.Value)
                .ThenByDescending(item => item.Index)
                .Take(maxItems)
                .Select(item => item.Line)
                .ToArray();
        }

        return candidates.TakeLast(maxItems).Select(item => item.Line).ToArray();
    }

    private static DateOnly? TryExtractFirstDate(string line)
    {
        foreach (var date in FractalMemory.Core.Infrastructure.Search.RetrievalPipeline.ExtractDatesForHighlight(line))
        {
            return date;
        }

        return null;
    }
}
