using FractalMemory.Core.Application.Services;
using FractalMemory.Core.Domain.Enums;

namespace FractalMemory.Core.Tests;

public sealed class AnswerSafetyTests
{
    private const string Node = "projects/test";

    [Fact]
    public async Task MissingOptionalDocumentsStillAllowResume()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        await repo.ReplaceAsync("config.yaml", "require_state: true", "require_state: false");
        File.Delete(repo.FilePath(Node + "/decisions.md"));
        File.Delete(repo.FilePath(Node + "/state.md"));
        var packet = await repo.Get<IMemoryWorkflowService>().ResumeAsync(repo.Root, Node, 6000, repo.Token);
        Assert.Contains("Missing Key Prior Decision.", packet.Context.Warnings);
        Assert.DoesNotContain(packet.Context.Sources, s => s.File is "decisions.md" or "state.md");
    }

    [Fact]
    public async Task ContextRetainsNestedFacts()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        await repo.WriteAsync(Node + "/state.md", "## Current Objective\n### Milestones\nLaunch on Friday\n## Other\nPrivate notes.");
        var pack = await repo.Get<IMemoryWorkflowService>().ContextAsync(repo.Root, Node, 6000, null, repo.Token);
        Assert.Contains("Launch on Friday", pack.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Private notes.", pack.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("Missing Current Objective.", pack.Warnings);
    }

    [Fact]
    public async Task HighlightsOnlyIncludeActiveDecisionBodies()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        var service = repo.Get<IMemoryWorkflowService>();
        var original = await service.ReadAsync(repo.Root, Node, "decisions", null, repo.Token);
        var first = await service.AppendAsync(repo.Root, Node, "decisions", "Old", original.Hash, null, repo.Token);
        await service.AppendAsync(repo.Root, Node, "decisions", "New", first.Document.Hash, first.DecisionId, repo.Token);
        var result = await repo.Get<IExportService>().ExportAsync(repo.Root, Node, ExportMode.Standard, repo.Token);
        Assert.Equal("New", Assert.Single(result.DecisionHighlights));
    }

    [Fact]
    public async Task HandoffFiltersScaffoldAndOpenUsesRecordedGoal()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        var packet = await repo.Get<IHandoffService>().CreateAsync(repo.Root, Node, repo.Token);
        Assert.DoesNotContain("Summary for", packet.CurrentGoal, StringComparison.Ordinal);
        Assert.DoesNotContain("fractalmem-placeholder", packet.RenderedContent, StringComparison.Ordinal);
        await repo.WriteAsync(Node + "/state.md", "## Current Objective\nPrepare billing");
        Assert.Equal("Prepare billing", (await repo.Get<IReadService>().OpenAsync(repo.Root, Node, null, NodeViewType.Index, repo.Token)).Summary);
    }

    [Fact]
    public async Task DateAloneCannotMatchUnrelatedSubject()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        await repo.WriteAsync(Node + "/state.md", "Calendar release 2026-03-04.");
        var search = repo.Get<ISearchService>();
        Assert.Empty(await search.SearchAsync(repo.Root, "When did zebrapark deploy?", repo.Token));
        Assert.NotEmpty(await search.SearchAsync(repo.Root, "2026-03-04", repo.Token));
    }

    [Theory]
    [InlineData("東京出張")]
    [InlineData("été")]
    public async Task SearchPreservesUnicodeLetters(string term)
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        await repo.WriteAsync(Node + "/state.md", "Goal " + term);
        Assert.Single(await repo.Get<ISearchService>().SearchAsync(repo.Root, term, repo.Token));
    }

    [Theory]
    [InlineData(".md", false)]
    [InlineData(".md", true)]
    [InlineData(".txt", false)]
    [InlineData(".txt", true)]
    public async Task SearchShowsActualMatchInLongImportedSources(string extension, bool artifacts)
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.Get<IMemoryWorkflowService>().ImportAsync(repo.Root, Node, "sample" + extension,
            new string('x', 350) + "\n" + new string('y', 400) + " launchpad", null, true, repo.Token);
        var search = repo.Get<ISearchService>();
        var hit = Assert.Single(artifacts ? await search.SearchArtifactsAsync(repo.Root, "launchpad", repo.Token)
            : await search.SearchAsync(repo.Root, "launchpad", repo.Token));
        Assert.Contains("launchpad", hit.Snippet, StringComparison.Ordinal);
        Assert.Equal(2, hit.StartLine);
        Assert.Equal(2, hit.EndLine);
    }
}
