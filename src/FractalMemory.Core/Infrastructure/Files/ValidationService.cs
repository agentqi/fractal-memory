using System.Text.RegularExpressions;
using FractalMemory.Core.Application.Services;
using FractalMemory.Core.Domain.Enums;
using FractalMemory.Core.Domain.Models;
using FractalMemory.Core.Domain.Rules;
using FractalMemory.Core.Infrastructure.Indexing;
using FractalMemory.Core.Infrastructure.Parsing;
using YamlDotNet.Serialization;

namespace FractalMemory.Core.Infrastructure.Files;

public sealed class ValidationService(
    IRepositoryService repositoryService,
    IFileSystemService fileSystemService,
    IMarkdownFileService markdownFileService) : IValidationService
{
    private static readonly string[] NodeContractFileNames = ["index", "state", "timeline", "decisions"];
    private static readonly string[] NodeFileExtensions = [".md", ".html", ".htm"];

    public async Task<ValidationReport> ValidateAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        try { return await ValidateCoreAsync(workingDirectory, cancellationToken); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new ValidationReport { Issues = [new ValidationIssue
            {
                Severity = ValidationSeverity.Error,
                RelativePath = ".",
                Message = $"Could not inspect repository storage: {exception.Message} Check file and directory permissions.",
            }] };
        }
    }

    private async Task<ValidationReport> ValidateCoreAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        var repositoryRoot = repositoryService.FindRepositoryRoot(workingDirectory)
            ?? throw new InvalidOperationException("No FractalMemory repository found.");
        var config = await repositoryService.LoadConfigAsync(repositoryRoot, cancellationToken);
        var issues = new List<ValidationIssue>();
        var storageRoot = repositoryService.GetStorageRoot(repositoryRoot);
        foreach (var reparsePoint in RepositoryPathGuard.EnumerateReparsePoints(storageRoot))
        {
            issues.Add(new ValidationIssue
            {
                Severity = ValidationSeverity.Error,
                RelativePath = Path.GetRelativePath(storageRoot, reparsePoint).Replace(Path.DirectorySeparatorChar, '/'),
                Message = "Symbolic links and reparse points are not allowed inside FractalMem storage.",
            });
        }

        var memoryFiles = EnumerateMemoryFiles(storageRoot)
            .Where(path => !NodeService.IsExcludedNodeContent(storageRoot, path, config.Handoffs.Directory))
            .ToArray();
        var filesByDirectory = memoryFiles
            .GroupBy(path => Path.GetDirectoryName(path), StringComparer.Ordinal)
            .Where(group => !string.IsNullOrWhiteSpace(group.Key))
            .ToDictionary(
                group => group.Key!,
                group => BuildNodeFileMap(group),
                StringComparer.Ordinal);
        foreach (var directory in EnumerateNodeScaffolds(storageRoot, config.Handoffs.Directory))
        {
            filesByDirectory.TryAdd(directory, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }
        var candidateDirectories = filesByDirectory
            .Where(pair => pair.Value.Count > 0 ||
                fileSystemService.DirectoryExists(Path.Combine(pair.Key, "children")) ||
                fileSystemService.DirectoryExists(Path.Combine(pair.Key, "artifacts")))
            .Select(pair => pair.Key)
            .ToArray();

        foreach (var directory in candidateDirectories)
        {
            var relativePath = Path.GetRelativePath(storageRoot, directory).Replace(Path.DirectorySeparatorChar, '/');
            try
            {
                NodePathRules.Validate(relativePath);
            }
            catch (Exception exception)
            {
                issues.Add(new ValidationIssue { Severity = ValidationSeverity.Error, RelativePath = relativePath, Message = exception.Message });
            }

            var nodeFiles = filesByDirectory[directory];
            nodeFiles.TryGetValue("index", out var indexPath);
            nodeFiles.TryGetValue("state", out var statePath);
            nodeFiles.TryGetValue("timeline", out var timelinePath);
            nodeFiles.TryGetValue("decisions", out var decisionsPath);
            if (config.Validation.RequireIndex && indexPath is null)
            {
                issues.Add(new ValidationIssue { Severity = ValidationSeverity.Error, RelativePath = relativePath, Message = "Missing required index.md or index.html." });
            }

            if (config.Validation.RequireState && statePath is null)
            {
                issues.Add(new ValidationIssue
                {
                    Severity = ValidationSeverity.Error,
                    RelativePath = relativePath,
                    Message = "Missing required state.md or state.html. Search and listings will include the node with empty state until state is present.",
                });
            }

            ParsedMarkdownDocument? parsedIndex = null;
            foreach (var memoryFile in new[] { indexPath, statePath, timelinePath, decisionsPath })
            {
                if (memoryFile is null)
                {
                    continue;
                }

                try
                {
                    var document = await ReadMemoryFileAsync(memoryFile, cancellationToken);
                    if (Path.GetFileNameWithoutExtension(memoryFile) == "decisions")
                        DecisionLog.Parse(document.Content, hasFrontMatter: false);
                    if (string.Equals(memoryFile, indexPath, StringComparison.Ordinal))
                    {
                        parsedIndex = document;
                    }

                    if (Path.GetFileNameWithoutExtension(memoryFile).Equals("state", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(document.Content))
                    {
                        issues.Add(new ValidationIssue { Severity = ValidationSeverity.Warning, RelativePath = relativePath, Message = $"{Path.GetFileName(memoryFile)} is empty." });
                    }

                    var isMarkdown = Path.GetExtension(memoryFile).Equals(".md", StringComparison.OrdinalIgnoreCase);
                    if ((config.Metadata.FrontMatter || !isMarkdown) && string.IsNullOrWhiteSpace(document.Metadata.Title))
                    {
                        issues.Add(new ValidationIssue { Severity = ValidationSeverity.Warning, RelativePath = relativePath, Message = $"{Path.GetFileName(memoryFile)} is missing a title." });
                    }

                    if (config.Metadata.FrontMatter && isMarkdown && document.Metadata.LastUpdated is null)
                    {
                        issues.Add(new ValidationIssue { Severity = ValidationSeverity.Warning, RelativePath = relativePath, Message = $"{Path.GetFileName(memoryFile)} is missing last_updated." });
                    }
                }
                catch (Exception exception)
                {
                    issues.Add(new ValidationIssue { Severity = ValidationSeverity.Error, RelativePath = relativePath, Message = $"{Path.GetFileName(memoryFile)} has malformed content: {exception.Message}" });
                }
            }

            if (indexPath is not null)
            {
                try
                {
                    var indexDocument = parsedIndex ?? await ReadMemoryFileAsync(indexPath, cancellationToken);
                    var referencedChildren = Regex.Matches(indexDocument.Content, @"children/([a-z0-9/-]+)")
                        .Select(match => match.Groups[1].Value)
                        .Distinct(StringComparer.Ordinal);
                    foreach (var child in referencedChildren)
                    {
                        var childPath = Path.Combine(directory, "children", child.Replace('/', Path.DirectorySeparatorChar));
                        if (!fileSystemService.DirectoryExists(childPath))
                        {
                            issues.Add(new ValidationIssue
                            {
                                Severity = ValidationSeverity.Warning,
                                RelativePath = relativePath,
                                Message = $"Index references missing child 'children/{child}'.",
                            });
                        }
                    }
                }
                catch
                {
                    // Front matter parse errors are already reported above.
                }
            }
        }

        var duplicates = candidateDirectories
            .Select(directory => Path.GetRelativePath(storageRoot, directory).Replace(Path.DirectorySeparatorChar, '/'))
            .GroupBy(path => path.ToLowerInvariant())
            .Where(group => group.Count() > 1);
        foreach (var duplicate in duplicates)
        {
            issues.Add(new ValidationIssue
            {
                Severity = ValidationSeverity.Error,
                RelativePath = duplicate.Key,
                Message = "Duplicate canonical path discovered.",
            });
        }

        var latestNodeWrite = memoryFiles
            .Select(fileSystemService.GetLastWriteTimeUtc)
            .DefaultIfEmpty(DateTimeOffset.MinValue)
            .Max();
        var indexesRoot = Path.Combine(storageRoot, "indexes");
        var latestIndexWrite = fileSystemService.EnumerateFiles(indexesRoot, "*.yaml", SearchOption.TopDirectoryOnly)
            .Select(fileSystemService.GetLastWriteTimeUtc)
            .DefaultIfEmpty(DateTimeOffset.MinValue)
            .Max();
        var manifest = RepositoryPathGuard.ResolveContainedPath(storageRoot, "indexes/cache/manifest.json");
        if (fileSystemService.FileExists(manifest) && fileSystemService.GetLastWriteTimeUtc(manifest) > latestIndexWrite)
            latestIndexWrite = fileSystemService.GetLastWriteTimeUtc(manifest);
        if (config.Indexing.Enabled)
            await InspectIndexesAsync(repositoryRoot, storageRoot, config, issues, cancellationToken);
        if (config.Indexing.Enabled && latestNodeWrite > latestIndexWrite)
        {
            issues.Add(new ValidationIssue
            {
                Severity = ValidationSeverity.Warning,
                RelativePath = "indexes",
                Message = "Indexes may be stale. Run 'fm index refresh'." +
                    (config.Indexing.Enabled && !config.Indexing.RefreshOnWrite
                        ? " Set indexing.refresh_on_write: true in config.yaml to refresh automatically after writes; older templates explicitly disabled this setting." : ""),
            });
        }

        return new ValidationReport { Issues = issues.OrderByDescending(issue => issue.Severity).ThenBy(issue => issue.RelativePath, StringComparer.Ordinal).ToArray() };
    }

    private async Task InspectIndexesAsync(string root, string storage, RepositoryConfig config,
        List<ValidationIssue> issues, CancellationToken ct)
    {
        void Warn(string name) => issues.Add(new ValidationIssue
        {
            Severity = ValidationSeverity.Warning, RelativePath = "indexes",
            Message = $"{name} is missing, stale or invalid. Run 'fm doctor --repair'.",
        });
        var reader = new DeserializerBuilder().Build();
        foreach (var name in new[] { "paths.yaml", "tags.yaml", "aliases.yaml" })
        {
            var path = RepositoryPathGuard.ResolveContainedPath(storage, "indexes/" + name);
            if (!fileSystemService.FileExists(path)) { Warn(name); continue; }
            try
            {
                var yaml = await fileSystemService.ReadAllTextAsync(path, ct);
                var valid = name == "paths.yaml"
                    ? reader.Deserialize<Dictionary<string, string>>(yaml)?.Values.All(v => v is not null)
                    : reader.Deserialize<Dictionary<string, string[]>>(yaml)?.Values.All(v => v is not null);
                if (valid != true) Warn(name);
            }
            catch (YamlDotNet.Core.YamlException) { Warn(name); }
        }

        // A freshly initialized repository has index stubs but no cache yet.
        if (fileSystemService.FileExists(RepositoryPathGuard.ResolveContainedPath(storage, "indexes/cache/manifest.json")))
        {
            var fingerprint = await NodeService.ComputeFingerprintAsync(fileSystemService, storage, config.Handoffs.Directory, ct);
            var cache = new NodeListingCacheReader(repositoryService, fileSystemService);
            if (await cache.TryLoadAsync(root, fingerprint, ct) is null) Warn("cache/manifest.json");
        }
    }

    private IEnumerable<string> EnumerateMemoryFiles(string storageRoot)
    {
        foreach (var path in fileSystemService.EnumerateFiles(storageRoot, "*", SearchOption.AllDirectories))
        {
            if (NodeService.IsContentExtension(path))
            {
                yield return path;
            }
        }
    }

    private IEnumerable<string> EnumerateNodeScaffolds(string storageRoot, string handoffDirectory)
    {
        var pending = new Stack<string>();
        pending.Push(storageRoot);
        while (pending.TryPop(out var directory))
        {
            var children = fileSystemService.EnumerateDirectories(directory).ToArray();
            if (children.Any(child => Path.GetFileName(child) is "children" or "artifacts"))
            {
                yield return directory;
            }

            foreach (var child in children)
            {
                if (!NodeService.IsExcludedNodeContent(storageRoot, child, handoffDirectory))
                {
                    pending.Push(child);
                }
            }
        }
    }

    private static Dictionary<string, string> BuildNodeFileMap(IEnumerable<string> files)
    {
        var candidates = files.ToArray();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var baseName in NodeContractFileNames)
        {
            foreach (var extension in NodeFileExtensions)
            {
                var match = candidates.FirstOrDefault(path =>
                    Path.GetFileName(path).Equals(baseName + extension, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    map[baseName] = match;
                    break;
                }
            }
        }

        return map;
    }

    private async Task<ParsedMarkdownDocument> ReadMemoryFileAsync(string path, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(path);
        if (extension.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".htm", StringComparison.OrdinalIgnoreCase))
        {
            var html = await fileSystemService.ReadAllTextAsync(path, cancellationToken);
            return new ParsedMarkdownDocument
            {
                Metadata = new NodeMetadata { Title = HtmlTextExtractor.ExtractTitle(html) },
                Content = HtmlTextExtractor.ToText(html),
            };
        }

        return await markdownFileService.ReadAsync(path, cancellationToken);
    }
}
