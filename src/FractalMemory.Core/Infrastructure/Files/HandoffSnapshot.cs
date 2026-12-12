using System.Diagnostics;
using FractalMemory.Core.Domain.Models;
using FractalMemory.Core.Infrastructure.Parsing;

namespace FractalMemory.Core.Infrastructure.Files;

internal static class HandoffSnapshot
{
    public static Dictionary<string, string> Sections(MemoryNode node)
    {
        var fields = MemoryMarkdown.WorkingSections(node.StateContent, false)
            .GroupBy(s => StructuredMemoryService.SectionKey(s.Title))
            .ToDictionary(g => g.Key, g => string.Join("\n", g.Select(s => MemoryMarkdown.Knowledge(s.Content).Trim())));
        if (string.IsNullOrWhiteSpace(fields.GetValueOrDefault("current_objective")))
            fields["current_objective"] = StructuredMemoryService.MeaningfulSummary(node) ?? "";
        return fields.Where(p => p.Value.Length > 0).ToDictionary(p => p.Key, p => MemoryMarkdown.Hash(p.Value));
    }

    public static Dictionary<string, object?> Metadata(MemoryNode node, DateTimeOffset time, WorkspaceInfo workspace)
    {
        var metadata = new Dictionary<string, object?>
        {
            ["node_path"] = node.RelativePath,
            ["created_at"] = time.ToString("O"),
            ["source_hashes"] = node.SourceHashes,
            ["snapshot_version"] = 1,
            ["section_hashes"] = Sections(node),
            ["workspace"] = workspace.Repository,
        };
        if (workspace.Branch != null) metadata["git_branch"] = workspace.Branch;
        if (workspace.Commit != null) metadata["git_commit"] = workspace.Commit;
        if (DecisionLog.TryRead(node.DecisionsContent, out var decisions))
            metadata["active_decisions"] = decisions.Where(d => d.Status == "active").Select(d => d.Id).ToArray();
        return metadata;
    }

    public static bool Compare(MemoryNode node, Dictionary<string, object?> metadata, WorkspaceInfo workspace, List<string> changes)
    {
        if (metadata.GetValueOrDefault("snapshot_version")?.ToString() != "1" ||
            metadata.GetValueOrDefault("section_hashes") is not Dictionary<object, object> previous) return false;
        var current = Sections(node);
        foreach (var field in previous.Keys.OfType<string>().Union(current.Keys).Order(StringComparer.Ordinal))
        {
            var then = previous.GetValueOrDefault(field)?.ToString();
            var now = current.GetValueOrDefault(field);
            if (then == now) continue;
            var action = then is null ? "Added" : now is null ? "Removed" : "Changed";
            changes.Add($"{action} {field.Replace('_', ' ')}");
        }
        if (metadata.GetValueOrDefault("active_decisions") is IEnumerable<object> ids &&
            DecisionLog.TryRead(node.DecisionsContent, out var decisions))
        {
            var before = ids.OfType<string>().ToHashSet(StringComparer.Ordinal);
            var lineage = new HashSet<string>(before, StringComparer.Ordinal);
            foreach (var d in decisions.Where(d => !before.Contains(d.Id)))
            {
                if (d.Supersedes is not null && lineage.Contains(d.Supersedes))
                {
                    changes.Add($"Decision {d.Supersedes} superseded by {d.Id}");
                    lineage.Add(d.Id);
                    before.Remove(d.Supersedes);
                }
                else if (d.Status == "active") changes.Add($"Added decision {d.Id}");
            }
            foreach (var removed in before.Except(decisions.Where(d => d.Status == "active").Select(d => d.Id)))
                changes.Add($"Decision {removed} no longer active");
        }
        if (metadata.GetValueOrDefault("workspace") is string repo && repo != workspace.Repository)
            changes.Add($"Workspace changed from {repo} to {workspace.Repository}. Verify the project before editing.");
        if (metadata.GetValueOrDefault("git_branch") is string branch && workspace.Branch != null && branch != workspace.Branch)
            changes.Add($"Git branch changed from {branch} to {workspace.Branch}. Verify the branch before editing.");
        if (metadata.GetValueOrDefault("git_commit") is string commit && workspace.Commit != null && commit != workspace.Commit)
            changes.Add($"Git revision changed from {commit} to {workspace.Commit}");
        return true;
    }

    public static async Task<WorkspaceInfo> WorkspaceAsync(string root, string node, CancellationToken ct)
    {
        var workspace = new WorkspaceInfo(new DirectoryInfo(root).Name, node, null, null);
        // Only a host opt-in can run Git. No repository file can enable it.
        if (Environment.GetEnvironmentVariable("FRACTALMEM_GIT_HINTS") != "1") return workspace;
        try
        {
            var branch = await GitAsync(root, "rev-parse --abbrev-ref HEAD", ct);
            var commit = await GitAsync(root, "rev-parse --verify HEAD", ct);
            return workspace with { Branch = branch, Commit = commit };
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return workspace;
        }
    }

    private static async Task<string?> GitAsync(string root, string arguments, CancellationToken ct)
    {
        using var process = Process.Start(new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        });
        if (process is null) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token));
            return process.ExitCode == 0 ? (await stdout).Trim() : null;
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill();
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }
}
