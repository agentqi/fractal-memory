using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using FractalMemory.Core.Application.Services;
using FractalMemory.Core.Domain.Enums;
using FractalMemory.Core.Domain.Models;
using FractalMemory.Core.Domain.Rules;
using FractalMemory.Core.Infrastructure.Indexing;
using FractalMemory.Core.Infrastructure.Parsing;

namespace FractalMemory.Core.Infrastructure.Files;

public sealed class NodeService(
    IRepositoryService repositoryService,
    IFileSystemService fileSystemService,
    IMarkdownFileService markdownFileService,
    ITemplateService templateService,
    INodeListingCacheReader cacheReader) : INodeService
{
    private readonly ConcurrentDictionary<string, NodeListingCacheEntry> _nodeListingCache = new(StringComparer.Ordinal);

    public string NormalizeNodePath(string inputPath) => NodePathRules.Normalize(inputPath);

    private sealed record NodeListingCacheEntry(string Fingerprint, IReadOnlyList<MemoryNode> Nodes);

    public async Task<MemoryNode> CreateNodeAsync(
        string workingDirectory,
        string nodePath,
        CancellationToken cancellationToken,
        NodeFileFormat format = NodeFileFormat.Markdown,
        IReadOnlyDictionary<string, string>? documents = null)
    {
        if (!Enum.IsDefined(format))
        {
            throw new ArgumentOutOfRangeException(nameof(format), "Node format must be Markdown or Html.");
        }

        var repositoryRoot = repositoryService.FindRepositoryRoot(workingDirectory)
            ?? throw new InvalidOperationException("No FractalMemory repository found.");

        var normalizedPath = NormalizeNodePath(nodePath);
        var storageRoot = repositoryService.GetStorageRoot(repositoryRoot);
        var fullPath = RepositoryPathGuard.ResolveContainedPath(storageRoot, normalizedPath);
        if (fileSystemService.DirectoryExists(fullPath))
        {
            throw new InvalidOperationException($"Node '{normalizedPath}' already exists.");
        }

        var config = await repositoryService.LoadConfigAsync(repositoryRoot, cancellationToken);
        EnsureDiscoverable(storageRoot, fullPath, config);
        var templates = await templateService.GetNodeTemplatesAsync(
            repositoryRoot,
            Path.GetFileName(normalizedPath),
            format,
            config.Metadata.FrontMatter,
            cancellationToken);
        if (documents is not null && format != NodeFileFormat.Markdown)
            throw new ArgumentException("Imported document overrides require Markdown node templates.");
        var allDocuments = new Dictionary<string, string>(templates, StringComparer.Ordinal);
        foreach (var document in documents ?? new Dictionary<string, string>())
        {
            if (document.Key != "index.md" && !ImportedSourceRules.IsSourceArtifact(document.Key))
                throw new ArgumentException("Creation overrides support index.md and artifacts/source documents only.");
            allDocuments[document.Key] = document.Value;
        }
        var stagingRelativePath = $".staging/{Guid.NewGuid():N}";
        var stagingPath = RepositoryPathGuard.ResolveContainedPath(storageRoot, stagingRelativePath);
        try
        {
            fileSystemService.CreateDirectory(stagingPath);
            fileSystemService.CreateDirectory(Path.Combine(stagingPath, "children"));
            fileSystemService.CreateDirectory(Path.Combine(stagingPath, "artifacts"));
            foreach (var template in allDocuments)
            {
                var destination = RepositoryPathGuard.ResolveContainedPath(stagingPath, template.Key);
                var content = documents?.ContainsKey(template.Key) == true ? template.Value : template.Value.TrimEnd('\r', '\n') + Environment.NewLine;
                await fileSystemService.WriteAllTextAsync(destination, content, cancellationToken);
            }

            // Parse the entire staged node before making it visible to repository readers.
            await LoadNodeAsync(repositoryRoot, stagingRelativePath, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            fileSystemService.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            // Recheck after creating ancestors: another process may have replaced one with a link.
            RepositoryPathGuard.EnsureContainedPath(storageRoot, fullPath);
            fileSystemService.MoveDirectory(stagingPath, fullPath);
        }
        finally
        {
            if (fileSystemService.DirectoryExists(stagingPath))
            {
                fileSystemService.DeleteDirectory(stagingPath);
            }
        }

        return await LoadNodeAsync(repositoryRoot, normalizedPath, cancellationToken);
    }

    public async Task<MemoryNode> GetNodeAsync(string workingDirectory, string nodePath, CancellationToken cancellationToken)
    {
        var repositoryRoot = repositoryService.FindRepositoryRoot(workingDirectory)
            ?? throw new InvalidOperationException("No FractalMemory repository found.");
        var normalizedPath = NormalizeNodePath(nodePath);
        return await LoadNodeAsync(repositoryRoot, normalizedPath, cancellationToken);
    }

    public async Task<IReadOnlyList<MemoryNode>> GetAllNodesAsync(
        string repositoryRoot, CancellationToken cancellationToken, bool bypassCache = false, string? scope = null)
    {
        var storageRoot = repositoryService.GetStorageRoot(repositoryRoot);
        var config = await repositoryService.LoadConfigAsync(repositoryRoot, cancellationToken);
        var scopedRoot = scope is null ? storageRoot : RepositoryPathGuard.ResolveContainedPath(storageRoot, scope);
        var useCache = !bypassCache && scope is null && config.Indexing.Enabled;
        var fingerprint = useCache ? await ComputeFingerprintAsync(fileSystemService, storageRoot, config.Handoffs.Directory, cancellationToken) : null;
        var cacheKey = Path.GetFullPath(repositoryRoot);
        if (bypassCache) _nodeListingCache.TryRemove(cacheKey, out _);
        if (useCache && _nodeListingCache.TryGetValue(cacheKey, out var cached) && string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            return cached.Nodes;
        }

        var fromDiskCache = useCache ? await cacheReader.TryLoadAsync(repositoryRoot, fingerprint!, cancellationToken) : null;
        if (fromDiskCache is not null)
        {
            _nodeListingCache[cacheKey] = new NodeListingCacheEntry(fingerprint!, fromDiskCache);
            return fromDiskCache;
        }

        var directories = EnumerateNodeIndexFiles(scopedRoot)
            .Select(Path.GetDirectoryName)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .Where(path => !IsExcludedNodeContent(storageRoot, path, config.Handoffs.Directory))
            .ToArray();

        var nodes = new List<MemoryNode>(directories.Length);
        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(storageRoot, directory).Replace(Path.DirectorySeparatorChar, '/');
            nodes.Add(await LoadNodeAsync(repositoryRoot, relativePath, cancellationToken));
        }

        var ordered = nodes.OrderBy(node => node.RelativePath, StringComparer.Ordinal).ToArray();
        if (useCache)
        {
            _nodeListingCache[cacheKey] = new NodeListingCacheEntry(fingerprint!, ordered);
        }
        return ordered;
    }

    internal static async Task<string> ComputeFingerprintAsync(IFileSystemService files, string storage,
        string handoffs, CancellationToken ct)
    {
        // Preserved timestamps and equal-length edits must invalidate both warm and cold listings.
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in files.EnumerateFiles(storage, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            if (!IsContentExtension(path) || Path.GetFileNameWithoutExtension(path) is not ("index" or "state" or "timeline" or "decisions")
                || IsExcludedNodeContent(storage, path, handoffs)) continue;
            RepositoryPathGuard.EnsureContainedPath(storage, path);
            var relative = Path.GetRelativePath(storage, path).Replace(Path.DirectorySeparatorChar, '/');
            hashes[relative] = MemoryMarkdown.Hash(await files.ReadAllTextAsync(path, ct));
        }
        return Fingerprint(hashes);
    }

    internal static string Fingerprint(IEnumerable<KeyValuePair<string, string>> entries)
    {
        var builder = new StringBuilder();
        foreach (var (path, hash) in entries.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            if (hash.Length > 0) builder.Append(path).Append('|').Append(hash).Append('\n');
        return MemoryMarkdown.Hash(builder.ToString());
    }

    internal static void EnsureDiscoverable(string storage, string destination, RepositoryConfig config)
    {
        if (IsExcludedNodeContent(storage, destination, config.Handoffs.Directory))
            throw new InvalidOperationException("This destination is reserved for repository storage. Choose a discoverable node path.");
    }

    internal static bool IsExcludedNodeContent(string storageRoot, string path, string handoffDirectory)
    {
        var relative = Path.GetRelativePath(storageRoot, path).Replace(Path.DirectorySeparatorChar, '/');
        return new[] { "templates", "archive", "handoffs", "indexes", ".staging", handoffDirectory }
            .Any(prefix => relative == prefix || relative.StartsWith(prefix + "/", StringComparison.Ordinal)) ||
            relative.Split('/').Contains("artifacts", StringComparer.Ordinal);
    }

    internal static bool IsContentExtension(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".md", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".htm", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<MemoryNode>> GetChildNodesAsync(string repositoryRoot, MemoryNode node, CancellationToken cancellationToken)
    {
        var childrenDirectory = Path.Combine(node.FullPath, "children");
        RepositoryPathGuard.EnsureContainedPath(repositoryService.GetStorageRoot(repositoryRoot), childrenDirectory);
        var children = new List<MemoryNode>();
        foreach (var childDirectory in fileSystemService.EnumerateDirectories(childrenDirectory))
        {
            if (!HasNodeFile(childDirectory, "index"))
            {
                continue;
            }

            var relativePath = Path.GetRelativePath(repositoryService.GetStorageRoot(repositoryRoot), childDirectory)
                .Replace(Path.DirectorySeparatorChar, '/');
            children.Add(await LoadNodeAsync(repositoryRoot, relativePath, cancellationToken));
        }

        return children.OrderBy(child => child.RelativePath, StringComparer.Ordinal).ToArray();
    }

    private async Task<MemoryNode> LoadNodeAsync(string repositoryRoot, string normalizedPath, CancellationToken cancellationToken)
    {
        var storageRoot = repositoryService.GetStorageRoot(repositoryRoot);
        var fullPath = RepositoryPathGuard.ResolveContainedPath(storageRoot, normalizedPath);
        if (!fileSystemService.DirectoryExists(fullPath))
        {
            throw new InvalidOperationException($"Node '{normalizedPath}' does not exist.");
        }

        var topLevel = SnapshotTopLevelFiles(fullPath);
        var indexPath = ResolveFromSnapshot(topLevel, fullPath, "index")
            ?? throw new InvalidOperationException($"Node '{normalizedPath}' is missing index.md or index.html.");
        var statePath = ResolveFromSnapshot(topLevel, fullPath, "state");
        var timelinePath = ResolveFromSnapshot(topLevel, fullPath, "timeline");
        var decisionsPath = ResolveFromSnapshot(topLevel, fullPath, "decisions");
        var index = await ReadNodeDocumentAsync(indexPath, cancellationToken);
        var state = statePath is not null
            ? await ReadNodeDocumentAsync(statePath, cancellationToken)
            : new ParsedMarkdownDocument { Metadata = new NodeMetadata(), Content = string.Empty };
        var timeline = timelinePath is not null
            ? await ReadNodeDocumentAsync(timelinePath, cancellationToken)
            : new ParsedMarkdownDocument { Metadata = new NodeMetadata(), Content = string.Empty };
        var decisions = decisionsPath is not null
            ? await ReadNodeDocumentAsync(decisionsPath, cancellationToken)
            : new ParsedMarkdownDocument { Metadata = new NodeMetadata(), Content = string.Empty };

        return new MemoryNode
        {
            RelativePath = normalizedPath,
            FullPath = fullPath,
            Metadata = MergeMetadata(index.Metadata, state.Metadata, timeline.Metadata, decisions.Metadata),
            IndexFileName = Path.GetFileName(indexPath),
            StateFileName = statePath is null ? "state.md" : Path.GetFileName(statePath),
            TimelineFileName = timelinePath is null ? "timeline.md" : Path.GetFileName(timelinePath),
            DecisionsFileName = decisionsPath is null ? "decisions.md" : Path.GetFileName(decisionsPath),
            IndexContent = index.Content,
            StateContent = state.Content,
            TimelineContent = timeline.Content,
            DecisionsContent = decisions.Content,
            Originals = new[] { (indexPath, index), (statePath, state), (timelinePath, timeline), (decisionsPath, decisions) }
                .Where(pair => pair.Item1 is not null)
                .ToDictionary(pair => Path.GetFileName(pair.Item1!), pair => pair.Item2.Original ?? pair.Item2.Content, StringComparer.Ordinal),
            SourceHashes = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [Path.GetFileName(indexPath)] = index.SourceHash,
                [statePath is null ? "state.md" : Path.GetFileName(statePath)] = state.SourceHash,
                [timelinePath is null ? "timeline.md" : Path.GetFileName(timelinePath)] = timeline.SourceHash,
                [decisionsPath is null ? "decisions.md" : Path.GetFileName(decisionsPath)] = decisions.SourceHash,
            },
            SourceStartLines = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                [Path.GetFileName(indexPath)] = index.ContentStartLine,
                [statePath is null ? "state.md" : Path.GetFileName(statePath)] = state.ContentStartLine,
                [timelinePath is null ? "timeline.md" : Path.GetFileName(timelinePath)] = timeline.ContentStartLine,
                [decisionsPath is null ? "decisions.md" : Path.GetFileName(decisionsPath)] = decisions.ContentStartLine,
            },
        };
    }

    private IEnumerable<string> EnumerateNodeIndexFiles(string storageRoot)
    {
        foreach (var file in fileSystemService.EnumerateFiles(storageRoot, "*", SearchOption.AllDirectories))
        {
            var fileName = Path.GetFileName(file);
            if (fileName.Equals("index.md", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("index.html", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("index.htm", StringComparison.OrdinalIgnoreCase))
            {
                yield return file;
            }
        }
    }

    private bool HasNodeFile(string directory, string baseName) => ResolveNodeFile(directory, baseName) is not null;

    private HashSet<string> SnapshotTopLevelFiles(string directory)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in fileSystemService.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
        {
            names.Add(Path.GetFileName(file));
        }

        return names;
    }

    private static string? ResolveFromSnapshot(HashSet<string> topLevel, string directory, string baseName)
    {
        foreach (var extension in new[] { ".md", ".html", ".htm" })
        {
            var fileName = baseName + extension;
            if (topLevel.Contains(fileName))
            {
                return Path.Combine(directory, fileName);
            }
        }

        return null;
    }

    private string? ResolveNodeFile(string directory, string baseName)
    {
        foreach (var extension in new[] { ".md", ".html", ".htm" })
        {
            var path = Path.Combine(directory, baseName + extension);
            if (fileSystemService.FileExists(path))
            {
                return path;
            }
        }

        return null;
    }

    private async Task<ParsedMarkdownDocument> ReadNodeDocumentAsync(string path, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(path);
        if (extension.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".htm", StringComparison.OrdinalIgnoreCase))
        {
            var html = await fileSystemService.ReadAllTextAsync(path, cancellationToken);
            var title = HtmlTextExtractor.ExtractTitle(html);
            return new ParsedMarkdownDocument
            {
                Metadata = new NodeMetadata { Title = title },
                Original = html,
                Content = HtmlTextExtractor.ToText(html),
                SourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(html))),
            };
        }

        return await markdownFileService.ReadAsync(path, cancellationToken);
    }

    private static NodeMetadata MergeMetadata(NodeMetadata primary, NodeMetadata secondary, NodeMetadata timeline, NodeMetadata decisions) =>
        new()
        {
            Title = primary.Title ?? secondary.Title,
            Aliases = primary.Aliases.Count > 0 ? primary.Aliases : secondary.Aliases,
            Tags = primary.Tags.Count > 0 ? primary.Tags : secondary.Tags,
            Status = primary.Status,
            Priority = primary.Priority,
            LastUpdated = new[] { primary.LastUpdated, secondary.LastUpdated, timeline.LastUpdated, decisions.LastUpdated }.Max(),
            ReviewAfter = primary.ReviewAfter,
            Owner = primary.Owner ?? secondary.Owner,
            Summary = primary.Summary ?? secondary.Summary,
        };
}
