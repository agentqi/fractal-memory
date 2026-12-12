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

    private sealed record ArtifactTerms(SearchableArtifact Artifact, int WordCount, Dictionary<string, int> Frequency);

    public static IReadOnlyList<(MemoryNode Node, SnippetCandidate Candidate)> Rank(
        IReadOnlyList<SearchableArtifact> artifacts, string query, int snippetLines, CancellationToken cancellationToken)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in WordRegex().Matches(query.ToLowerInvariant()))
        {
            if (!StopWords.Contains(match.Value))
            {
                terms.Add(NormalizeTerm(match.Value));
            }
        }

        if (terms.Count == 0 || artifacts.Count == 0)
        {
            return [];
        }

        var documents = new List<ArtifactTerms>(artifacts.Count);
        foreach (var artifact in artifacts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frequencies = CountTerms(artifact.Content, terms, out var length);
            documents.Add(new ArtifactTerms(artifact, length, frequencies));
        }

        var meanLength = Math.Max(1, documents.Average(document => document.WordCount));
        var weights = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var term in terms)
        {
            var documentFrequency = documents.Count(document => document.Frequency.ContainsKey(term));
            weights[term] = Math.Log(1 + (documents.Count - documentFrequency + 0.5) / (documentFrequency + 0.5));
        }

        var results = new List<(MemoryNode Node, SnippetCandidate Candidate)>();
        foreach (var document in documents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (document.Frequency.Count == 0)
            {
                continue;
            }

            var artifact = document.Artifact;
            var lines = MemoryMarkdown.Normalize(artifact.Content).Split('\n');
            var (anchor, passageScore) = FindPassage(lines, terms, weights);
            var start = Math.Max(0, anchor - Math.Min(1, snippetLines - 1));
            var end = Math.Min(lines.Length, start + snippetLines);
            var snippet = string.Join('\n', lines[start..end]).Trim();
            if (snippet.Length > 240)
            {
                var match = WordRegex().Matches(lines[anchor]).FirstOrDefault(m => terms.Contains(NormalizeTerm(m.Value.ToLowerInvariant())));
                snippet = RetrievalPipeline.ClipMatch(lines[anchor], match?.Index ?? 0);
                start = anchor;
                end = anchor + 1;
            }
            var documentScore = ScoreDocument(document, meanLength, weights);
            var breakdown = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["artifact_bm25"] = (int)Math.Round(1000 * documentScore),
                ["passage_term_coverage"] = (int)Math.Round(750 * passageScore),
            };
            results.Add((artifact.Node, new SnippetCandidate(
                artifact.FileName, $"{artifact.Node.RelativePath}/{artifact.FileName}",
                snippet, null, start + 1, end, breakdown)));
        }

        return results;
    }

    private static double ScoreDocument(ArtifactTerms document, double meanLength, Dictionary<string, double> weights)
    {
        const double k1 = 1.2;
        const double b = 0.6;
        var lengthFactor = k1 * (1 - b + b * document.WordCount / meanLength);
        return document.Frequency.Sum(term =>
            weights[term.Key] * (k1 + 1) * term.Value / (term.Value + lengthFactor));
    }

    private static (int Line, double Score) FindPassage(
        string[] lines, HashSet<string> terms, Dictionary<string, double> weights)
    {
        var bestLine = 0;
        var bestScore = 0.0;
        var previous = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var index = 0; index < lines.Length; index++)
        {
            var current = CountTerms(lines[index], terms, out var length);
            // Reward compatible evidence in neighboring lines without rewarding repetition.
            var score = current.Keys.Sum(term => weights[term]) / Math.Sqrt(1 + length / 100.0)
                + previous.Keys.Where(term => !current.ContainsKey(term)).Sum(term => 0.35 * weights[term]);
            if (score > bestScore && current.Count > 0)
            {
                bestLine = index;
                bestScore = score;
            }

            previous = current;
        }

        return (bestLine, bestScore);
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
