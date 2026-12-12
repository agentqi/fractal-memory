using FractalMemory.Core.Application.Services;
using FractalMemory.Core.Domain.Models;
using FractalMemory.Core.Domain.Enums;

namespace FractalMemory.Core.Tests;

public sealed class ContinuityTests
{
    private const string Node = "projects/test";

    [Fact]
    public async Task BatchPreviewApplyAndUndoAreBoundToTheCurrentRevision()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        var service = repo.Get<IMemoryWorkflowService>();
        var original = await service.ReadAsync(repo.Root, Node, "state", null, repo.Token);
        var patch = new StatePatch("Ship v2", "Wait for audit", "Run checks");
        var preview = await service.CaptureAsync(repo.Root, Node, patch, original.Hash, false, true, repo.Token);
        Assert.False(preview.Applied);
        Assert.Equal(3, preview.Changes.Count);
        Assert.False(Directory.Exists(repo.FilePath(".undo")));
        Assert.Equal(original.Content, await repo.ReadAsync(Node + "/state.md"));

        var saved = await service.CaptureAsync(repo.Root, Node, patch, original.Hash, true, true, repo.Token);
        Assert.True(saved.UndoAvailable);
        Assert.Equal("*", (await repo.ReadAsync(".undo/.gitignore")).Trim());
        Assert.NotEqual(original.Hash, saved.Hash);
        var text = await repo.ReadAsync(Node + "/state.md");
        Assert.Contains("Ship v2", text, StringComparison.Ordinal);
        Assert.Contains("Wait for audit", text, StringComparison.Ordinal);
        Assert.Contains("Run checks", text, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UndoAsync(repo.Root, Node, original.Hash, true, repo.Token));
        Assert.False((await service.UndoAsync(repo.Root, Node, saved.Hash, false, repo.Token)).Applied);
        Assert.Equal(text, await repo.ReadAsync(Node + "/state.md"));
        var restored = await service.UndoAsync(repo.Root, Node, saved.Hash, true, repo.Token);
        Assert.Equal(original.Hash, restored.Hash);
        Assert.Equal(original.Content, await repo.ReadAsync(Node + "/state.md"));
    }

    [Fact]
    public async Task BadSecondFieldCannotPartiallyApplyAndUndoNeverOverwritesANewerEdit()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        var service = repo.Get<IMemoryWorkflowService>();
        var original = await service.ReadAsync(repo.Root, Node, "state", null, repo.Token);
        await Assert.ThrowsAsync<ArgumentException>(() => service.CaptureAsync(repo.Root, Node,
            new("New", "~~~"), original.Hash, true, true, repo.Token));
        Assert.Equal(original.Content, await repo.ReadAsync(Node + "/state.md"));
        var saved = await service.CaptureAsync(repo.Root, Node, new("Save"), original.Hash, true, true, repo.Token);
        var newer = await service.SetSectionAsync(repo.Root, Node, "state", "Current Objective", "Latest", saved.Hash, repo.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UndoAsync(repo.Root, Node, newer.Document.Hash, true, repo.Token));
        Assert.Equal(newer.Document.Content, await repo.ReadAsync(Node + "/state.md"));
    }

    [Theory]
    [InlineData("~~~")]
    [InlineData("<!-- hidden")]
    public async Task CaptureRejectsDamagedSourceWithoutRemovingHiddenHeadings(string fragment)
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        var service = repo.Get<IMemoryWorkflowService>();
        await repo.ReplaceAsync(Node + "/state.md", "## Active Constraints", fragment + "\n## Active Constraints");
        var source = await service.ReadAsync(repo.Root, Node, "state", null, repo.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CaptureAsync(repo.Root, Node,
            new("Retry"), source.Hash, true, false, repo.Token));
        Assert.Equal(source.Content, await repo.ReadAsync(Node + "/state.md"));
    }

    [Fact]
    public async Task ResumeReportsChangedSectionsDecisionPairAndWorkspace()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        var service = repo.Get<IMemoryWorkflowService>();
        var log = await service.ReadAsync(repo.Root, Node, "decisions", null, repo.Token);
        var old = await service.AppendAsync(repo.Root, Node, "decisions", "Old", log.Hash, null, repo.Token);
        var handoff = await repo.Get<IHandoffService>().CreateAsync(repo.Root, Node, repo.Token);
        Assert.Empty((await service.ResumeAsync(repo.Root, Node, 6000, repo.Token)).Changes);
        var current = await service.AppendAsync(repo.Root, Node, "decisions", "New", old.Document.Hash, old.DecisionId, repo.Token);
        var state = await service.ReadAsync(repo.Root, Node, "state", null, repo.Token);
        await service.CaptureAsync(repo.Root, Node, new("Ship v2"), state.Hash, true, false, repo.Token);
        var packet = await service.ResumeAsync(repo.Root, Node, 6000, repo.Token);
        Assert.True(packet.SectionComparisonAvailable);
        Assert.Equal(Node, packet.Workspace!.NodePath);
        Assert.Equal(Path.GetFileName(repo.Root), packet.Workspace.Repository);
        Assert.Contains("Added current objective", packet.Changes);
        Assert.Contains($"Decision {old.DecisionId} superseded by {current.DecisionId}", packet.Changes);
        var last = await service.AppendAsync(repo.Root, Node, "decisions", "Newest", current.Document.Hash, current.DecisionId, repo.Token);
        var chain = await service.ResumeAsync(repo.Root, Node, 6000, repo.Token);
        Assert.Contains($"Decision {current.DecisionId} superseded by {last.DecisionId}", chain.Changes);
        Assert.False(Directory.Exists(repo.FilePath(".undo")));
        Assert.DoesNotContain(repo.Root, handoff.RenderedContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CurrentSearchExcludesObsoleteHistoryAndArchivedNodes()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        await repo.CreateNodeAsync("projects/old");
        await repo.ReplaceAsync("projects/old/index.md", "status: active", "status: archived");
        await repo.WriteAsync("projects/old/state.md", "cobalt");
        var workflow = repo.Get<IMemoryWorkflowService>();
        var source = await workflow.ReadAsync(repo.Root, Node, "decisions", null, repo.Token);
        var old = await workflow.AppendAsync(repo.Root, Node, "decisions", "Use cobalt.", source.Hash, null, repo.Token);
        await workflow.AppendAsync(repo.Root, Node, "decisions", "Use citrine.", old.Document.Hash, old.DecisionId, repo.Token);
        var search = repo.Get<ISearchService>();
        Assert.NotEmpty(await search.SearchAsync(repo.Root, "cobalt", repo.Token));
        Assert.Empty(await search.SearchWithOptionsAsync(repo.Root, "cobalt", repo.Token, null, null, false, true, 1));
        var hit = Assert.Single(await search.SearchWithOptionsAsync(repo.Root, "citrine", repo.Token, null, null, false, true, 1));
        Assert.Equal("decisions.md", hit.MatchedFile);
        Assert.DoesNotContain("cobalt", hit.Snippet, StringComparison.Ordinal);
        Assert.Equal("memory://document/projects%2Ftest/decisions.md", hit.ResourceUri);
    }

    [Fact]
    public async Task PerNodeOptionReturnsMultipleRankedDocumentsWithinTotalLimit()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        await repo.WriteAsync(Node + "/artifacts/a.txt", "turquoise source");
        await repo.WriteAsync(Node + "/artifacts/b.md", "second turquoise");
        var search = repo.Get<ISearchService>();
        Assert.Single(await search.SearchArtifactsAsync(repo.Root, "turquoise", repo.Token));
        var hits = await search.SearchWithOptionsAsync(repo.Root, "turquoise", repo.Token, 2, Node, true, false, 2);
        Assert.Equal(2, hits.Select(hit => hit.MatchedFile).Distinct().Count());
        Assert.Single(await search.SearchWithOptionsAsync(repo.Root, "turquoise", repo.Token, 1, Node, true, false, 2));
    }
}
