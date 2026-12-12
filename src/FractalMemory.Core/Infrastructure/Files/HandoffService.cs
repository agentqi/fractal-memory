using System.Globalization;
using System.Text;
using FractalMemory.Core.Application.Services;
using FractalMemory.Core.Domain.Enums;
using FractalMemory.Core.Domain.Models;
using FractalMemory.Core.Infrastructure.Parsing;

namespace FractalMemory.Core.Infrastructure.Files;

public sealed class HandoffService(
    IRepositoryService repositoryService,
    IReadService readService,
    INodeService nodeService,
    IFileSystemService fileSystemService,
    IClock clock,
    IStructuredMemoryService structuredMemoryService) : IHandoffService
{
    public async Task<HandoffPacket> CreateAsync(string workingDirectory, string nodePath, CancellationToken cancellationToken)
    {
        var repositoryRoot = repositoryService.FindRepositoryRoot(workingDirectory)
            ?? throw new InvalidOperationException("No FractalMemory repository found.");
        var config = await repositoryService.LoadConfigAsync(repositoryRoot, cancellationToken);
        var node = await nodeService.GetNodeAsync(workingDirectory, nodePath, cancellationToken);
        var opened = await ReadService.ProjectSnapshotAsync(readService, repositoryRoot, node, RetrievalDepth.Deep, cancellationToken);
        var evidence = FractalMemory.Core.Infrastructure.Search.SearchService.BuildNodeEvidence(node, config.Retrieval.MaxSnippetLines);
        var answerContext = structuredMemoryService.BuildAnswerContext(
            node,
            evidence,
            config.Retrieval.AnswerTopK,
            config.Retrieval.DiagnosticTopK);
        var structuredState = structuredMemoryService.Parse(node.StateContent, node.RelativePath);

        var currentGoal = answerContext.CurrentObjective ?? "No objective recorded.";
        var currentState = MemoryMarkdown.Knowledge(node.StateContent).Trim();
        if (currentState.Length == 0) currentState = "No current state captured.";
        var openQuestions = structuredState.OpenQuestions.Count > 0
            ? structuredState.OpenQuestions
            : ExtractQuestions(currentState);
        var nextActions = answerContext.NextBestActions.Count > 0 ? answerContext.NextBestActions : BuildNextActions(opened);
        var readFirst = answerContext.SupportingSources.Select(source => source.SourcePath).Distinct(StringComparer.Ordinal).Concat(new[]
        {
            $"{opened.RelativePath}/{node.IndexFileName}",
            $"{opened.RelativePath}/{node.StateFileName}",
            $"{opened.RelativePath}/{node.DecisionsFileName}",
        }).Distinct(StringComparer.Ordinal).ToArray();
        var sourceReferences = answerContext.SupportingSources
            .Select(source =>
            {
                var range = source.StartLine is not null && source.EndLine is not null ? $"#L{source.StartLine}-{source.EndLine}" : string.Empty;
                return $"- `{source.SourcePath}{range}`";
            })
            .ToArray();
        var freshness = node.Metadata.LastUpdated?.ToString("O", CultureInfo.InvariantCulture) ?? "Unknown";

        var timestamp = clock.UtcNow.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture);
        var safeName = opened.RelativePath.Replace('/', '-');
        var storageRoot = repositoryService.GetStorageRoot(repositoryRoot);
        var handoffDirectory = RepositoryPathGuard.ResolveContainedPath(storageRoot, config.Handoffs.Directory);
        RepositoryPathGuard.CreateContainedDirectory(storageRoot, config.Handoffs.Directory, fileSystemService);
        var fileName = $"{timestamp}-{safeName}-{Guid.NewGuid():N}.md";
        var fullPath = RepositoryPathGuard.ResolveContainedPath(handoffDirectory, fileName);

        var content = new StringBuilder()
            .AppendLine($"# Handoff: {opened.Title}")
            .AppendLine()
            .AppendLine("## Project / Branch")
            .AppendLine()
            .AppendLine(answerContext.ProjectBranch)
            .AppendLine()
            .AppendLine("## Current Objective")
            .AppendLine()
            .AppendLine(currentGoal)
            .AppendLine()
            .AppendLine("## Current State")
            .AppendLine()
            .AppendLine(currentState)
            .AppendLine()
            .AppendLine("## Key Decisions in Force")
            .AppendLine()
            .AppendLine(string.Join(Environment.NewLine, answerContext.KeyPriorDecisions.DefaultIfEmpty("- None recorded.")))
            .AppendLine()
            .AppendLine("## Active Constraints")
            .AppendLine()
            .AppendLine(string.Join(Environment.NewLine, answerContext.ActiveConstraints.DefaultIfEmpty("- None captured.")))
            .AppendLine()
            .AppendLine("## Open Questions")
            .AppendLine()
            .AppendLine(string.Join(Environment.NewLine, openQuestions.DefaultIfEmpty("- No explicit open questions extracted.")))
            .AppendLine()
            .AppendLine("## Next Best Actions")
            .AppendLine()
            .AppendLine(string.Join(Environment.NewLine, nextActions))
            .AppendLine()
            .AppendLine("## Last Updated / Freshness")
            .AppendLine()
            .AppendLine(freshness)
            .AppendLine()
            .AppendLine("## Source References")
            .AppendLine()
            .AppendLine(string.Join(Environment.NewLine, sourceReferences.DefaultIfEmpty("- No explicit supporting sources.")))
            .AppendLine()
            .AppendLine("## Read First Files")
            .AppendLine()
            .AppendLine(string.Join(Environment.NewLine, readFirst.Select(path => $"- `{path}`")))
            .ToString();

        content = MemoryMarkdown.SetMetadata(content, new Dictionary<string, object?>
        {
            ["node_path"] = node.RelativePath,
            ["created_at"] = clock.UtcNow.ToString("O"),
            ["source_hashes"] = node.SourceHashes,
        });
        await fileSystemService.WriteAllTextAsync(fullPath, content, cancellationToken);

        return new HandoffPacket
        {
            RelativePath = opened.RelativePath,
            HandoffFilePath = Path.GetRelativePath(repositoryRoot, fullPath).Replace(Path.DirectorySeparatorChar, '/'),
            ProjectBranch = answerContext.ProjectBranch,
            CurrentGoal = currentGoal,
            CurrentState = currentState,
            RecentDecisions = answerContext.KeyPriorDecisions,
            ActiveConstraints = answerContext.ActiveConstraints,
            OpenQuestions = openQuestions,
            NextBestActions = nextActions,
            ReadFirstFiles = readFirst,
            SourceReferences = sourceReferences,
            RenderedContent = content,
        };
    }

    private static IReadOnlyList<string> ExtractQuestions(string content)
    {
        var questions = content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Contains('?', StringComparison.Ordinal))
            .Select(line => $"- {line.TrimStart('-', '*', ' ')}")
            .ToArray();

        return questions;
    }

    private static IReadOnlyList<string> BuildNextActions(OpenNodeResult opened)
    {
        var actions = new List<string>
        {
            "- Review `state.md` and confirm it still reflects current truth.",
        };

        if (opened.RecentDecisions.Count == 0)
        {
            actions.Add("- Capture any implicit decisions in `decisions.md`.");
        }

        if (opened.Children.Count > 0)
        {
            actions.Add("- Inspect the most relevant child node before making changes.");
        }

        return actions;
    }
}
