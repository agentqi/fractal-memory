using System.Text.Json;
using FractalMemory.Core.Domain.Models;
using FractalMemory.Core.Infrastructure.Parsing;

namespace FractalMemory.Core.Infrastructure.Files;

public sealed partial class MemoryWorkflowService
{
    private sealed record SavedState(string Content, string BeforeHash, string AfterHash);

    private static string UndoPath(string storage, string path) =>
        RepositoryPathGuard.ResolveContainedPath(storage, $".undo/{MemoryMarkdown.Hash(path)}.json");

    public async Task<StateEdit> CaptureAsync(string wd, string path, StatePatch patch, string expectedHash,
        bool apply, bool keepPrevious, CancellationToken ct)
    {
        var state = await ReadStateAsync(wd, path, expectedHash, ct);
        var proposed = state.Content;
        var changes = new List<SectionChange>();
        foreach (var (field, value) in new[] { ("current_objective", patch.Objective),
                     ("active_constraints", patch.Constraints), ("next_best_actions", patch.NextAction) })
        {
            if (value is null) continue;
            var heading = ResolveHeading(state.Content, field);
            var previous = MemoryMarkdown.FindSection(state.Content, heading).Content.Trim();
            proposed = MemoryMarkdown.ReplaceSection(proposed, heading, value);
            changes.Add(new(heading, previous, MemoryMarkdown.Normalize(value).Trim()));
        }
        if (changes.Count == 0) throw new ArgumentException("Supply an objective, constraints or next action.");
        if (!apply) return new(state.SourcePath, state.Hash, false, false, changes, []);

        var saved = await MutateAsync(wd, state.NodePath, "state", state.Hash, _ => proposed, null, ct, savePrevious: keepPrevious);
        return new(state.SourcePath, saved.Document.Hash, true, keepPrevious, changes, saved.Warnings)
        {
            SuggestedHandoffPath = state.NodePath,
        };
    }

    public async Task<StateEdit> UndoAsync(string wd, string path, string expectedHash, bool apply, CancellationToken ct)
    {
        var state = await ReadStateAsync(wd, path, expectedHash, ct);
        var location = UndoPath(Repository(wd).Storage, state.NodePath);
        if (!files.FileExists(location)) throw new InvalidOperationException("No saved revision. Use capture with --keep-previous.");
        SavedState? saved;
        try { saved = JsonSerializer.Deserialize<SavedState>(await files.ReadAllTextAsync(location, ct)); }
        catch (JsonException ex) { throw new InvalidOperationException("The saved revision is damaged.", ex); }
        if (saved?.Content is null || MemoryMarkdown.Hash(saved.Content) != saved.BeforeHash)
            throw new InvalidOperationException("The saved revision is damaged.");
        if (saved.AfterHash != state.Hash)
            throw new InvalidOperationException("State has changed since capture. Undo would overwrite another edit.");

        var changes = new[] { new SectionChange("State document", state.Content, saved.Content) };
        if (!apply) return new(state.SourcePath, state.Hash, false, true, changes, []);
        var restored = await MutateAsync(wd, state.NodePath, "state", state.Hash, _ => saved.Content, null, ct, restore: true);
        return new(state.SourcePath, restored.Document.Hash, true, false, changes, restored.Warnings);
    }

    private async Task<MemoryDocument> ReadStateAsync(string wd, string path, string expectedHash, CancellationToken ct)
    {
        var state = await ReadAsync(wd, path, "state", null, ct);
        if (!state.File.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Capture requires a Markdown state document.");
        if (!state.Hash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Document changed since it was read. Read again and reconcile before retrying.");
        return state;
    }

    private static string ResolveHeading(string content, string key)
    {
        var headings = MemoryMarkdown.Headings(content)
            .Where(h => StructuredMemoryService.SectionKey(h.Title) == key).ToList();
        if (headings.Count != 1 || headings[0].Level != 2)
            throw new InvalidOperationException($"Capture requires one level-two heading for {key}. Use update for a custom layout.");
        return headings[0].Title;
    }
}
