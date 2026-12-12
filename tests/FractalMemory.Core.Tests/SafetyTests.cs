using System.Text.Json.Nodes;
using FractalMemory.Core.Application;
using FractalMemory.Core.Application.Services;
using FractalMemory.Core.Application.UseCases;
using FractalMemory.Core.Domain.Enums;
using FractalMemory.Core.Domain.Models;
using FractalMemory.Core.Infrastructure.Files;
using FractalMemory.Core.Infrastructure.Parsing;
using Microsoft.Extensions.DependencyInjection;

namespace FractalMemory.Core.Tests;

public sealed class SafetyTests
{
    private const string Node = "projects/test";

    [Theory]
    [InlineData("~~~code")]
    [InlineData("Example\n```python\nprint(1)")]
    [InlineData("<!-- unfinished")]
    [InlineData("<!-- done --> <!-- unfinished")]
    public async Task InvalidPasteCannotConsumeLaterSections(string text)
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        var service = repo.Get<IMemoryWorkflowService>();
        var original = await service.ReadAsync(repo.Root, Node, "state", null, repo.Token);
        Task<MemoryWriteResult> Edit(string value) => service.SetSectionAsync(repo.Root, Node, "state", "Current Objective", value, original.Hash, repo.Token);
        await Assert.ThrowsAsync<ArgumentException>(() => Edit(text));
        Assert.Equal(original.Content, await repo.ReadAsync(Node + "/state.md"));
        Assert.Contains("## Active Constraints", (await Edit("Retry")).Document.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReplacementRetainsPrivateMode()
    {
        if (OperatingSystem.IsWindows()) return;
        using var repo = await RegressionRepository.CreateAsync();
        var path = repo.FilePath("root/state.md");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await repo.Get<IFileSystemService>().WriteAllTextAsync(path, "Updated", repo.Token);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public async Task BrokenDecisionHistoryIsNeverActiveEvidence()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        var workflow = repo.Get<IMemoryWorkflowService>();
        var source = await workflow.ReadAsync(repo.Root, Node, "decisions", null, repo.Token);
        var first = await workflow.AppendAsync(repo.Root, Node, "decisions", "- Old policy", source.Hash, null, repo.Token);
        await workflow.AppendAsync(repo.Root, Node, "decisions", "New policy", first.Document.Hash, first.DecisionId, repo.Token);
        await repo.ReplaceAsync(Node + "/decisions.md", "\"active\"", "\"invalid\"");
        var context = await workflow.ContextAsync(repo.Root, Node, 6000, null, repo.Token);
        Assert.DoesNotContain("## Key Decisions In Force", context.Text, StringComparison.Ordinal);
        var export = await repo.Get<IExportService>().ExportAsync(repo.Root, Node, ExportMode.Standard, repo.Token);
        Assert.Empty(export.AnswerContext!.KeyPriorDecisions);
        Assert.Empty(export.DecisionHighlights);
        Assert.DoesNotContain(export.AnswerContext.SupportingSources, s => s.SourcePath.EndsWith("decisions.md", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HandoffUsesOneRevisionEvenIfAnEditorWritesDuringLoading()
    {
        var services = new ServiceCollection().AddFractalMemoryCore();
        var reader = new ConcurrentEditor(new MarkdownFileService(new LocalFileSystemService(), new YamlFrontMatterParser()));
        services.AddSingleton<IMarkdownFileService>(reader);
        using var repo = await RegressionRepository.CreateAsync(services.BuildServiceProvider());
        await repo.CreateNodeAsync();
        await repo.WriteAsync(Node + "/state.md", "## Current Objective\nRevision A");
        reader.Enabled = true;
        var result = await repo.Get<IHandoffService>().CreateAsync(repo.Root, Node, repo.Token);
        Assert.Contains(result.CurrentGoal, result.CurrentState, StringComparison.Ordinal);
        Assert.Contains(MemoryMarkdown.Hash(result.CurrentState), result.RenderedContent, StringComparison.Ordinal);
        Assert.Contains("Revision B", await repo.ReadAsync(Node + "/state.md"), StringComparison.Ordinal);
    }

    private sealed class ConcurrentEditor(IMarkdownFileService inner) : IMarkdownFileService
    {
        public bool Enabled { get; set; }
        public async Task<ParsedMarkdownDocument> ReadAsync(string path, CancellationToken token)
        {
            var document = await inner.ReadAsync(path, token);
            if (Enabled && Path.GetFileName(path) == "state.md")
            {
                Enabled = false;
                await File.WriteAllTextAsync(path, "## Current Objective\nRevision B", token);
            }
            return document;
        }
        public Task WriteAsync(string path, NodeMetadata metadata, string content, CancellationToken token) =>
            inner.WriteAsync(path, metadata, content, token);
    }

    [Fact]
    public async Task FailedRefreshDoesNotDisguiseSuccessfulCreation()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.WriteAsync("root/state.md", "---\nbroken: [\n---\n");
        var node = await repo.Get<CreateNodeUseCase>().ExecuteAsync(repo.Root, Node, NodeFileFormat.Markdown, repo.Token);
        Assert.Contains("refresh", repo.Get<IHumanFormatter>().FormatNodeCreated(node), StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(repo.FilePath(Node + "/index.md")));
    }

    [Theory]
    [InlineData("indexes/hidden")]
    [InlineData("projects/test/artifacts/hidden")]
    [InlineData("exports/sessions/hidden")]
    public async Task ReservedDestinationsAreRejectedBeforeWriting(string path)
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.ReplaceAsync("config.yaml", "directory: handoffs", "directory: exports/sessions");
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.CreateNodeAsync(path));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.Get<IMemoryWorkflowService>()
            .ImportAsync(repo.Root, path, "x.txt", "Hello", null, false, repo.Token));
        Assert.False(Directory.Exists(repo.FilePath(path)));
    }

    [Fact]
    public async Task CancellationLeavesInitializationRetryable()
    {
        using var repo = new RegressionRepository(TestEnvironment.CreateServices());
        var service = repo.Get<IRepositoryService>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.InitializeAsync(repo.Root, new CancellationToken(true)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(repo.Root));
        await service.InitializeAsync(repo.Root, repo.Token);
        Assert.True(File.Exists(repo.FilePath("root/index.md")));
    }

    [Fact]
    public async Task WarmAndColdSearchNoticeRestoredTimestamps()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        var source = repo.FilePath(Node + "/index.md");
        var time = File.GetLastWriteTimeUtc(source);
        await repo.Get<IIndexService>().RefreshAsync(repo.Root, repo.Token);
        var service = repo.Get<INodeService>();
        await service.GetAllNodesAsync(repo.Root, repo.Token);
        await repo.ReplaceAsync(Node + "/index.md", "title: Test", "title: Real");
        File.SetLastWriteTimeUtc(source, time);
        using var cold = TestEnvironment.CreateServices();
        foreach (var reader in new[] { service, cold.GetRequiredService<INodeService>() })
            Assert.Equal("Real", Assert.Single(await reader.GetAllNodesAsync(repo.Root, repo.Token), n => n.RelativePath == Node).Metadata.Title);
    }

    [Fact]
    public async Task PartialManifestCannotHideANode()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        await repo.Get<IIndexService>().RefreshAsync(repo.Root, repo.Token);
        const string path = "indexes/cache/manifest.json";
        var manifest = JsonNode.Parse(await repo.ReadAsync(path))!;
        manifest["Nodes"]!.AsObject().Remove(Node);
        await repo.WriteAsync(path, manifest.ToJsonString());
        Assert.Contains(await repo.Get<INodeService>().GetAllNodesAsync(repo.Root, repo.Token), n => n.RelativePath == Node);
        Assert.Contains((await repo.Get<IValidationService>().ValidateAsync(repo.Root, repo.Token)).Issues, i => i.RelativePath == "indexes");
    }

    [Theory]
    [InlineData("review_after: neverever")]
    [InlineData("priority: 99")]
    [InlineData("status: archvied")]
    public async Task DoctorIdentifiesInvalidMetadata(string field)
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.WriteAsync("root/index.md", $"---\n{field}\n---\n# Test");
        var report = await repo.Get<IMemoryWorkflowService>().DoctorAsync(repo.Root, false, repo.Token);
        Assert.Contains(report.Validation.Issues, i => i.Message.Contains(field.Split(':')[0], StringComparison.Ordinal));
    }

    [Fact]
    public async Task DoctorReportsAndRepairsUnreadableIndexes()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.WriteAsync("indexes/paths.yaml", "broken: [");
        var service = repo.Get<IMemoryWorkflowService>();
        var report = await service.DoctorAsync(repo.Root, false, repo.Token);
        Assert.Contains(report.Validation.Issues, i => i.Message.Contains("paths.yaml", StringComparison.Ordinal));
        Assert.Empty((await service.DoctorAsync(repo.Root, true, repo.Token)).Validation.Issues);
    }
}
