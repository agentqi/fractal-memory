using System.Text.RegularExpressions;
using FractalMemory.Core.Domain.Models;
using FractalMemory.Core.Infrastructure.Parsing;

namespace FractalMemory.Core.Infrastructure.Search;

internal sealed record SearchableArtifact(MemoryNode Node, string FileName, string Content);

internal static partial class ArtifactCorpusRanker
{
    private static readonly HashSet<string> StopWords = new(
        ("a an and are as at be been but by can could did do does for from had has have how i if in is it me " +
         "my of on or our should so that the their them there they this to was we were what when where " +
         "which who why will with would you your user assistant").Split(' '), StringComparer.Ordinal);

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordRegex();

    internal sealed record Passage(int Line, int WordCount, string[] Words, string[] Previous);
    internal sealed record ArtifactTerms(MemoryNode Node, string FileName, string Hash, int WordCount,
        Dictionary<string, int> Frequency, IReadOnlyList<Passage> Passages);

    public static HashSet<string> QueryTerms(string query)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in WordRegex().Matches(query.ToLowerInvariant()))
        {
            if (!StopWords.Contains(match.Value))
            {
                terms.Add(NormalizeTerm(match.Value));
            }
        }

        return terms;
    }

    // Corpus weights are unknown on the first pass. Keep only compact match statistics,
    // then reopen the winning documents for their excerpts.
    public static ArtifactTerms Analyze(SearchableArtifact artifact, HashSet<string> terms, CancellationToken ct)
    {
        var frequencies = new Dictionary<string, int>(StringComparer.Ordinal);
        var passages = new List<Passage>();
        using var reader = new StringReader(artifact.Content);
        string[] previous = [];
        var wordCount = 0;
        var number = 0;
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            var current = CountTerms(line, terms, out var length);
            wordCount += length;
            number++;
            if (current.Count == 0) { previous = []; continue; }
            foreach (var (term, count) in current) frequencies[term] = frequencies.GetValueOrDefault(term) + count;
            var words = current.Keys.ToArray();
            // Repeated lines with identical coverage and length can never beat the first.
            var last = passages.LastOrDefault();
            if (last is null || length != last.WordCount || !words.SequenceEqual(last.Words) || !previous.SequenceEqual(last.Previous))
                passages.Add(new(number, length, words, previous));
            previous = words;
        }
        return new(artifact.Node, artifact.FileName, MemoryMarkdown.Hash(artifact.Content), wordCount, frequencies, passages);
    }

    public static IEnumerable<(MemoryNode Node, SnippetCandidate Candidate, string Hash)> Rank(
        List<ArtifactTerms> documents, HashSet<string> terms, CancellationToken cancellationToken)
    {
        var meanLength = Math.Max(1, documents.Average(document => document.WordCount));
        var weights = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var term in terms)
        {
            var documentFrequency = documents.Count(document => document.Frequency.ContainsKey(term));
            weights[term] = Math.Log(1 + (documents.Count - documentFrequency + 0.5) / (documentFrequency + 0.5));
        }

        foreach (var document in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (document.Frequency.Count == 0)
            {
                continue;
            }

            var anchor = 1;
            var passageScore = 0.0;
            foreach (var passage in document.Passages)
            {
                var score = passage.Words.Sum(term => weights[term]) / Math.Sqrt(1 + passage.WordCount / 100.0)
                    + passage.Previous.Where(term => !passage.Words.Contains(term)).Sum(term => 0.35 * weights[term]);
                if (score <= passageScore) continue;
                passageScore = score;
                anchor = passage.Line;
            }
            var documentScore = ScoreDocument(document, meanLength, weights);
            var breakdown = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["artifact_bm25"] = (int)Math.Round(1000 * documentScore),
                ["passage_term_coverage"] = (int)Math.Round(750 * passageScore),
            };
            yield return (document.Node, new SnippetCandidate(
                document.FileName, $"{document.Node.RelativePath}/{document.FileName}", "", null, anchor, anchor, breakdown), document.Hash);
        }
    }

    public static SnippetCandidate Excerpt(SnippetCandidate hit, string content, HashSet<string> terms, int snippetLines)
    {
        var lines = MemoryMarkdown.Normalize(content).Split('\n');
        var anchor = hit.StartLine - 1;
        var start = Math.Max(0, anchor - Math.Min(1, snippetLines - 1));
        var end = start + Math.Min(lines.Length - start, snippetLines);
        var snippet = string.Join('\n', lines[start..end]).Trim();
        if (snippet.Length <= 240) return hit with { Snippet = snippet, StartLine = start + 1, EndLine = end };
        var match = WordRegex().Matches(lines[anchor]).First(m => terms.Contains(NormalizeTerm(m.Value.ToLowerInvariant())));
        return hit with { Snippet = RetrievalPipeline.ClipMatch(lines[anchor], match.Index) };
    }

    private static double ScoreDocument(ArtifactTerms document, double meanLength, Dictionary<string, double> weights)
    {
        const double k1 = 1.2;
        const double b = 0.6;
        var lengthFactor = k1 * (1 - b + b * document.WordCount / meanLength);
        return document.Frequency.Sum(term =>
            weights[term.Key] * (k1 + 1) * term.Value / (term.Value + lengthFactor));
    }

    private static Dictionary<string, int> CountTerms(string text, HashSet<string> queryTerms, out int length)
    {
        length = 0;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var match in WordRegex().EnumerateMatches(text))
        {
            length++;
            var term = NormalizeTerm(text.AsSpan(match.Index, match.Length).ToString().ToLowerInvariant());
            if (queryTerms.Contains(term))
            {
                counts[term] = counts.GetValueOrDefault(term) + 1;
            }
        }

        return counts;
    }

    private static string NormalizeTerm(string word)
    {
        if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal))
        {
            return word[..^3] + "y";
        }

        if (word.Length > 4 && (word.EndsWith("ches", StringComparison.Ordinal)
            || word.EndsWith("shes", StringComparison.Ordinal) || word.EndsWith("sses", StringComparison.Ordinal)))
        {
            return word[..^2];
        }

        if (word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal)
            && !word.EndsWith("us", StringComparison.Ordinal) && !word.EndsWith("is", StringComparison.Ordinal))
        {
            return word[..^1];
        }

        return word;
    }
}
