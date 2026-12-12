using FractalMemory.Core.Application.Services;
using FractalMemory.Core.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace FractalMemory.Core.Tests;

public sealed class IncrementalTests
{
    [Fact]
    public async Task StateEditRefreshesItsCacheWithoutRewritingUnrelatedIndexes()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.CreateNodeAsync();
        await repo.Get<IIndexService>().RefreshAsync(repo.Root, repo.Token);
        var path = repo.FilePath("indexes/paths.yaml");
        File.SetLastWriteTimeUtc(path, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var before = File.GetLastWriteTimeUtc(path);
        var service = repo.Get<IMemoryWorkflowService>();
        var source = await service.ReadAsync(repo.Root, "projects/test", "state", null, repo.Token);
        var result = await service.SetSectionAsync(repo.Root, "projects/test", "state", "Current Objective", "Saffron", source.Hash, repo.Token);
        Assert.Empty(result.Warnings);
        Assert.Equal(before, File.GetLastWriteTimeUtc(path));
        Assert.Contains("Saffron", await repo.ReadAsync("indexes/cache/nodes/projects_test.json"), StringComparison.Ordinal);
        using var cold = TestEnvironment.CreateServices();
        Assert.Single(await cold.GetRequiredService<ISearchService>().SearchAsync(repo.Root, "saffron", repo.Token));
        Assert.Empty((await service.DoctorAsync(repo.Root, false, repo.Token)).Validation.Issues);
    }

    [Fact]
    public async Task EmptyArtifactQuerySkipsLoadingNodes()
    {
        using var repo = await RegressionRepository.CreateAsync();
        await repo.WriteAsync("root/index.md", "---\ninvalid: [\n---\n");
        Assert.Empty(await repo.Get<ISearchService>().SearchArtifactsAsync(repo.Root, "the", repo.Token));
    }
}
