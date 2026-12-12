using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;

namespace FractalMemory.Core.Infrastructure.Parsing;

/// <summary>Source-aware ATX headings. Front matter, comments and fenced code are not headings.</summary>
public static partial class MemoryMarkdown
{
    [GeneratedRegex(@"^ {0,3}(`{3,}|~{3,})(.*)$")]
    private static partial Regex FenceRegex();
    [GeneratedRegex(@"^ {0,3}(#{1,6})[ \t]+(.+?)\s*$")]
    private static partial Regex HeadingRegex();
    private static readonly IDeserializer YamlReader = new DeserializerBuilder().Build();
    private static readonly ISerializer YamlWriter = new SerializerBuilder().Build();
    private static readonly Regex FrontMatter = new(@"\A---[ \t]*\n(.*?\n)?---[ \t]*(?:\n|$)", RegexOptions.Singleline | RegexOptions.Compiled);
    public sealed record Heading(string Title, int Level, int Line);
    public sealed record Section(string Title, int StartLine, int EndLine, string Content);
    public static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static IReadOnlyList<Heading> Headings(string text, bool hasFrontMatter = true)
    {
        return ScanHeadings(text, hasFrontMatter, out _);
    }

    private static IReadOnlyList<Heading> ScanHeadings(string text, bool hasFrontMatter, out bool closed)
    {
        var lines = Normalize(text).Split('\n');
        var headings = new List<Heading>();
        char fence = '\0';
        var fenceLength = 0;
        var frontMatter = hasFrontMatter && FrontMatter.IsMatch(Normalize(text));
        var comment = false;
        var nestedComment = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (frontMatter)
            {
                if (i > 0 && line.TrimEnd() == "---") frontMatter = false;
                continue;
            }
            var matchFence = FenceRegex().Match(line);
            if (fence != '\0')
            {
                if (matchFence.Success && matchFence.Groups[1].Value[0] == fence &&
                    matchFence.Groups[1].Length >= fenceLength && string.IsNullOrWhiteSpace(matchFence.Groups[2].Value)) fence = '\0';
                continue;
            }
            if (!comment && matchFence.Success)
            {
                fence = matchFence.Groups[1].Value[0];
                fenceLength = matchFence.Groups[1].Length;
                continue;
            }
            if (comment || line.Contains("<!--", StringComparison.Ordinal))
            {
                // A line can close one comment and immediately open another.
                var offset = 0;
                while (offset < line.Length)
                {
                    var token = comment ? "-->" : "<!--";
                    var index = line.IndexOf(token, offset, StringComparison.Ordinal);
                    var end = index < 0 ? line.Length : index;
                    if (comment && line.AsSpan(offset, end - offset).Contains("<!--", StringComparison.Ordinal))
                        nestedComment = true;
                    if (index < 0) break;
                    offset = index + token.Length;
                    comment = !comment;
                }
                continue;
            }
            var match = HeadingRegex().Match(line);
            if (match.Success) headings.Add(new(Regex.Replace(match.Groups[2].Value, @"[ \t]+#+[ \t]*$", "").Trim(), match.Groups[1].Length, i + 1));
        }
        closed = !nestedComment && !comment && fence == '\0';
        return headings;
    }

    // A subheading belongs to its enclosing working field until the next peer.
    public static IReadOnlyList<Section> WorkingSections(string text, bool hasFrontMatter)
    {
        var headings = Headings(text, hasFrontMatter);
        var lines = Normalize(text).Split('\n');
        var sections = new List<Section>();
        for (var i = 0; i < headings.Count; i++)
        {
            var h = headings[i];
            if (!StructuredMemoryService.IsWorkingField(h.Title)) continue;
            while (i + 1 < headings.Count && headings[i + 1].Level > h.Level &&
                !StructuredMemoryService.IsWorkingField(headings[i + 1].Title)) i++;
            var end = i + 1 < headings.Count ? headings[i + 1].Line - 1 : lines.Length;
            sections.Add(new(h.Title, h.Line + 1, end, string.Join('\n', lines[h.Line..end])));
        }
        return sections;
    }

    public static IReadOnlyList<Section> Sections(string text, bool hasFrontMatter = true)
    {
        var lines = Normalize(text).Split('\n');
        var headings = Headings(text, hasFrontMatter);
        var sections = new List<Section>();
        var start = 1;
        var title = "Document";
        foreach (var heading in headings)
        {
            if (heading.Line > start) sections.Add(new(title, start, heading.Line - 1, string.Join('\n', lines[(start - 1)..(heading.Line - 1)])));
            start = heading.Line + 1;
            title = heading.Title;
        }
        if (start <= lines.Length) sections.Add(new(title, start, lines.Length, string.Join('\n', lines[(start - 1)..])));
        return sections;
    }

    public static IReadOnlyList<Section> HeadingSections(string text, int maxLevel = 2, bool hasFrontMatter = true)
    {
        var lines = Normalize(text).Split('\n');
        var headings = Headings(text, hasFrontMatter).Where(h => h.Level <= maxLevel).ToArray();
        return headings.Select((heading, i) =>
        {
            var end = i + 1 < headings.Length ? headings[i + 1].Line - 1 : lines.Length;
            return new Section(heading.Title, heading.Line + 1, end, string.Join('\n', lines[heading.Line..end]));
        }).ToArray();
    }

    public static Section FindSection(string text, string title, bool hasFrontMatter = true)
    {
        var lines = Normalize(text).Split('\n');
        var headings = Headings(text, hasFrontMatter);
        var matches = headings.Where(h => h.Title.Equals(title, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException(matches.Length == 0
            ? $"Section '{title}' was not found. Read the document to choose an existing heading."
            : $"Section '{title}' is ambiguous; rename duplicate headings before updating it.");
        var heading = matches[0];
        var end = headings.FirstOrDefault(h => h.Line > heading.Line && h.Level <= heading.Level)?.Line - 1 ?? lines.Length;
        return new(title, heading.Line + 1, end, string.Join('\n', lines[heading.Line..end]));
    }

    public static string ReplaceSection(string text, string title, string content)
    {
        var headings = ScanHeadings(text, true, out var sourceClosed);
        if (!sourceClosed)
            throw new InvalidOperationException("Repair unclosed Markdown fences or malformed HTML comments in the source before editing sections.");
        var section = FindSection(text, title);
        var lines = Normalize(text).Split('\n');
        var replacement = Normalize(content).Trim();
        var level = headings.Single(h => h.Line == section.StartLine - 1).Level;
        var inserted = ScanHeadings(replacement, false, out var closed);
        if (!closed)
            throw new ArgumentException("Close all Markdown fences and HTML comments without nesting comments before updating a section.");
        if (inserted.Any(h => h.Level <= level))
            throw new ArgumentException("Section content cannot introduce a heading at or above the selected section's level.");
        return string.Join('\n', lines[..(section.StartLine - 1)]) + "\n\n" + replacement + "\n\n" + string.Join('\n', lines[section.EndLine..]);
    }

    public static Dictionary<string, object?> Metadata(string text)
    {
        var match = FrontMatter.Match(Normalize(text));
        if (!match.Success) return [];
        try { return YamlReader.Deserialize<Dictionary<string, object?>>(match.Groups[1].Value) ?? []; }
        catch (YamlDotNet.Core.YamlException exception) { throw new InvalidOperationException("Malformed front matter.", exception); }
    }

    public static string SetMetadata(string text, IReadOnlyDictionary<string, object?> changes)
    {
        var metadata = Metadata(text);
        foreach (var change in changes) metadata[change.Key] = change.Value;
        var normalized = Normalize(text);
        var match = FrontMatter.Match(normalized);
        var body = match.Success ? normalized[match.Length..] : normalized;
        return "---\n" + YamlWriter.Serialize(metadata).TrimEnd() + "\n---\n" + body;
    }

    // Exact legacy scaffold text is guidance, never evidence of a real objective or decision.
    public static string Knowledge(string text) => string.Join('\n', Regex.Replace(Normalize(text), @"<!--.*?-->", match => new string('\n', match.Value.Count(ch => ch == '\n')), RegexOptions.Singleline)
        .Split('\n').Select(line => Placeholders.Contains(line.Trim().TrimStart('-', '*', ' ')) ? "" : line));

    private static readonly HashSet<string> Placeholders = new(StringComparer.Ordinal)
    {
        "Capture what is currently true, active, and important.", "Capture what is true right now.",
        "Capture the current operating reality, active priorities, and known constraints here.",
        "Add constraints, guardrails, or decisions in force.", "Add the active constraints that apply right now.",
        "Add the next best actions.", "Add the next best actions to move the repository forward.",
        "Add unresolved questions.", "Add unresolved questions that block progress.",
        "Add dated entries here.", "Add dated updates here.",
        "Record decisions and rationale here.", "Record key decisions and why they were made.",
    };
}
