using FractalMemory.Core.Application.Services;
using FractalMemory.Core.Domain.Enums;
using FractalMemory.Core.Domain.Models;
using YamlDotNet.Serialization;

namespace FractalMemory.Core.Infrastructure.Files;

public sealed class RepositoryService(
    IFileSystemService fileSystemService,
    ITemplateService templateService) : IRepositoryService
{
    private static readonly IDeserializer ConfigDeserializer = new DeserializerBuilder().Build();

    public async Task<string> InitializeAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        var existing = FindRepositoryRoot(workingDirectory);
        if (existing is not null)
        {
            throw new InvalidOperationException($"Repository already exists at '{existing}'.");
        }

        var repositoryRoot = RepositoryPathGuard.ResolveContainedPath(workingDirectory, ".fractal-memory");
        if (fileSystemService.DirectoryExists(repositoryRoot) || fileSystemService.FileExists(repositoryRoot))
        {
            throw new InvalidOperationException(
                $"Cannot initialize because FractalMem storage already exists at '{repositoryRoot}' without a valid config.yaml.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var stage = RepositoryPathGuard.CreateContainedDirectory(workingDirectory, $".fm-init-{Guid.NewGuid():N}", fileSystemService);
        try
        {
            await PopulateAsync(stage, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            fileSystemService.MoveDirectory(stage, repositoryRoot);
            return repositoryRoot;
        }
        finally
        {
            if (fileSystemService.DirectoryExists(stage)) fileSystemService.DeleteDirectory(stage);
        }
    }

    private async Task PopulateAsync(string repositoryRoot, CancellationToken cancellationToken)
    {
        foreach (var relativeDirectory in new[]
        {
            "root",
            "root/children",
            "root/artifacts",
            "projects",
            "people",
            "systems",
            "research",
            "handoffs",
            "indexes",
            "templates",
            "templates/node",
            "archive",
        })
        {
            fileSystemService.CreateDirectory(Path.Combine(repositoryRoot, relativeDirectory.Replace('/', Path.DirectorySeparatorChar)));
        }

        var config = """
            version: 0.1
            default_depth: 1
            default_export_mode: compact
            indexing:
              enabled: true
              refresh_on_write: true
            retrieval:
              diagnostic_top_k: 10
              answer_top_k: 3
              max_snippet_lines: 4
            metadata:
              front_matter: true
            handoffs:
              directory: handoffs
            validation:
              require_index: true
              require_state: true
            """;
        await fileSystemService.WriteAllTextAsync(Path.Combine(repositoryRoot, "config.yaml"), config + Environment.NewLine, cancellationToken);

        foreach (var template in templateService.GetRepositoryTemplates())
        {
            var fullPath = Path.Combine(repositoryRoot, template.Key.Replace('/', Path.DirectorySeparatorChar));
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                fileSystemService.CreateDirectory(directory);
            }

            await fileSystemService.WriteAllTextAsync(fullPath, template.Value + Environment.NewLine, cancellationToken);
        }

        await fileSystemService.WriteAllTextAsync(Path.Combine(repositoryRoot, "indexes", "aliases.yaml"), "{}" + Environment.NewLine, cancellationToken);
        await fileSystemService.WriteAllTextAsync(Path.Combine(repositoryRoot, "indexes", "tags.yaml"), "{}" + Environment.NewLine, cancellationToken);
        await fileSystemService.WriteAllTextAsync(Path.Combine(repositoryRoot, "indexes", "paths.yaml"), "{}" + Environment.NewLine, cancellationToken);
    }

    public string? FindRepositoryRoot(string startDirectory)
    {
        var current = new DirectoryInfo(Path.GetFullPath(startDirectory));
        while (current is not null)
        {
            var candidate = Path.Combine(current.FullName, ".fractal-memory", "config.yaml");
            if (fileSystemService.FileExists(candidate))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return null;
    }

    public async Task<RepositoryConfig> LoadConfigAsync(string repositoryRoot, CancellationToken cancellationToken)
    {
        var storageRoot = GetStorageRoot(repositoryRoot);
        var configPath = RepositoryPathGuard.ResolveContainedPath(storageRoot, "config.yaml");
        var yaml = await fileSystemService.ReadAllTextAsync(configPath, cancellationToken);
        Dictionary<object, object?> data;
        try { data = ConfigDeserializer.Deserialize<Dictionary<object, object?>>(yaml) ?? []; }
        catch (YamlDotNet.Core.YamlException exception)
        { throw new InvalidOperationException($"Malformed config.yaml: {exception.Message}", exception); }

        var defaultDepthValue = GetInt(data, "default_depth") ?? (int)RetrievalDepth.Orientation;
        if (!Enum.IsDefined(typeof(RetrievalDepth), defaultDepthValue))
        {
            throw new InvalidOperationException("Configuration value 'default_depth' must be between 0 and 3.");
        }

        var defaultExportModeValue = GetString(data, "default_export_mode") ?? ExportMode.Compact.ToString();
        if (!Enum.TryParse<ExportMode>(defaultExportModeValue, true, out var defaultExportMode) || !Enum.IsDefined(defaultExportMode))
        {
            throw new InvalidOperationException("Configuration value 'default_export_mode' must be compact, standard, or verbose.");
        }

        var retrieval = GetSection(data, "retrieval");
        var diagnosticTopK = retrieval is null ? 10 : GetInt(retrieval, "diagnostic_top_k") ?? 10;
        var answerTopK = retrieval is null ? 3 : GetInt(retrieval, "answer_top_k") ?? 3;
        var maxSnippetLines = retrieval is null ? 4 : GetInt(retrieval, "max_snippet_lines") ?? 4;
        if (diagnosticTopK <= 0 || answerTopK <= 0 || maxSnippetLines <= 0)
        {
            throw new InvalidOperationException("Retrieval limits in config.yaml must be positive integers.");
        }

        var handoffs = GetSection(data, "handoffs");
        var handoffDirectory = RepositoryPathGuard.NormalizeRelativeDirectory(
            handoffs is null ? "handoffs" : GetString(handoffs, "directory") ?? "handoffs");

        return new RepositoryConfig
        {
            Version = GetString(data, "version") ?? "0.1",
            DefaultDepth = (RetrievalDepth)defaultDepthValue,
            DefaultExportMode = defaultExportMode,
            Indexing = GetSection(data, "indexing") is { } indexing ? new IndexingOptions
            {
                Enabled = GetBool(indexing, "enabled") ?? true,
                RefreshOnWrite = GetBool(indexing, "refresh_on_write") ?? true,
            } : new IndexingOptions(),
            Retrieval = new RetrievalOptions
            {
                DiagnosticTopK = diagnosticTopK,
                AnswerTopK = answerTopK,
                MaxSnippetLines = maxSnippetLines,
            },
            Metadata = GetSection(data, "metadata") is { } metadata ? new MetadataOptions
            {
                FrontMatter = GetBool(metadata, "front_matter") ?? true,
            } : new MetadataOptions(),
            Handoffs = new HandoffOptions
            {
                Directory = handoffDirectory,
            },
            Validation = GetSection(data, "validation") is { } validation ? new ValidationOptions
            {
                RequireIndex = GetBool(validation, "require_index") ?? true,
                RequireState = GetBool(validation, "require_state") ?? true,
            } : new ValidationOptions(),
        };
    }

    public string GetStorageRoot(string repositoryRoot) =>
        RepositoryPathGuard.ResolveContainedPath(repositoryRoot, ".fractal-memory");

    private static IReadOnlyDictionary<object, object?>? GetSection(IReadOnlyDictionary<object, object?> source, string key)
    {
        if (!source.TryGetValue(key, out var section) || section is null) return null;
        return section as IReadOnlyDictionary<object, object?>
            ?? throw new InvalidOperationException($"Configuration section '{key}' must be a mapping.");
    }

    private static string? GetString(IReadOnlyDictionary<object, object?> source, string key) =>
        source.TryGetValue(key, out var value) ? value?.ToString() : null;

    private static bool? GetBool(IReadOnlyDictionary<object, object?> source, string key)
    {
        if (!source.TryGetValue(key, out var value)) return null;
        return value?.ToString()?.ToLowerInvariant() switch
        {
            "true" or "yes" or "on" or "y" => true,
            "false" or "no" or "off" or "n" => false,
            _ => throw new InvalidOperationException($"Configuration value '{key}' must be a YAML boolean."),
        };
    }

    private static int? GetInt(IReadOnlyDictionary<object, object?> source, string key)
    {
        if (!source.TryGetValue(key, out var value)) return null;
        return int.TryParse(value?.ToString(), out var parsed) ? parsed
            : throw new InvalidOperationException($"Configuration value '{key}' must be an integer.");
    }

}
