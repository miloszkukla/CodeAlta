using System.Text;
using CodeAlta.Core.Storage;

namespace CodeAlta.Search;

internal sealed partial class SearchDocumentIndex
{
    // Give the full-text analyzer the original words and the words inside code identifiers.
    // The column boundaries keep a quoted phrase from spanning title, body and split identifiers.
    private static string IndexTerms(string title, string text)
        => $" {Normalize(title)} | {Normalize(text)} | {Normalize(SearchText.SplitIdentifiers(title + " " + text))} ";

    private static string Normalize(string value)
    {
        var result = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            if (char.IsLetterOrDigit(character)) result.Append(char.ToLowerInvariant(character));
            else if (result.Length > 0 && result[^1] != ' ') result.Append(' ');
        }
        return result.ToString().TrimEnd();
    }

    internal (long Chunks, IReadOnlyDictionary<string, long> Documents) CountTerms(IReadOnlyCollection<string> terms)
    {
        var chunks = Get<Head>(HeadPath)?.Chunks ?? 0;
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        if (chunks == 0 || terms.Count == 0) return (chunks, counts);
        var wanted = terms.ToHashSet(StringComparer.Ordinal);
        foreach (var chunk in Query<Chunk>("chunks", new ProfileFilter("Terms", string.Join(' ', wanted), ProfileComparison.SearchAny)))
            foreach (var word in chunk.Terms.Split(' ').Distinct(StringComparer.Ordinal))
                if (wanted.Contains(word)) counts[word] = counts.GetValueOrDefault(word) + 1;
        return (chunks, counts);
    }

    internal IReadOnlyList<WordsCandidate> SearchWords(string query, bool any, bool prefixLastTerm, IReadOnlySet<string>? leftOut,
        SearchScope scope, int limit, CancellationToken token)
    {
        var terms = SearchText.MatchTerms(query, any, prefixLastTerm, leftOut)
            .Select(t => t with { Text = Normalize(t.Text) }).Where(t => t.Text.Length != 0).ToArray();
        if (terms.Length == 0) return [];

        // Query the native full-text index first. Check phrase boundaries, identifier alternatives,
        // access and exclusions before ranking or truncating the results.
        var alternatives = any || terms.Any(t => t.Parts is not null);
        var words = string.Join(' ', terms.Select(t => t.Text + (t.Prefix ? "*" : "") + (t.Parts is null ? "" : " " + t.Parts)));
        var text = new ProfileFilter("Terms", words, alternatives ? ProfileComparison.SearchAny : ProfileComparison.Search);
        var matches = new List<(Chunk Chunk, double Score)>();
        foreach (var chunk in Query<Chunk>("chunks", [text, .. Filters(scope)]))
        {
            token.ThrowIfCancellationRequested();
            if (!Matches(chunk.Info, scope)) continue;
            var score = Score(chunk.Terms, terms, any);
            if (score > 0) matches.Add((chunk, score));
        }

        return matches.OrderByDescending(m => m.Score).ThenBy(m => m.Chunk.Id).Take(limit)
            .Select(m => new WordsCandidate(m.Chunk.Id, m.Chunk.Info.Id, -m.Score, Snippet(m.Chunk.Text, query, terms))).ToArray();
    }

    private static double Score(string columns, SearchText.MatchTerm[] terms, bool any)
    {
        var titleEnd = columns.IndexOf('|');
        var bodyEnd = columns.LastIndexOf('|');
        var score = 0d;
        foreach (var term in terms)
        {
            var needle = " " + term.Text + (term.Prefix ? "" : " ");
            var frequency = 0d;
            for (var index = columns.IndexOf(needle, StringComparison.Ordinal); index >= 0;
                 index = columns.IndexOf(needle, index + 1, StringComparison.Ordinal))
                frequency += index < titleEnd ? 4 : index < bodyEnd ? 1 : 0.5;
            if (term.Parts is not null && columns.AsSpan(bodyEnd).Contains(" " + term.Parts + " ", StringComparison.Ordinal))
                frequency += 0.5;
            if (frequency == 0 && !any) return 0;
            // Saturate repeated words and normalize for chunk length, as in BM25.
            score += frequency / (frequency + 1.2 * (0.25 + 0.75 * columns.Length / SearchText.ChunkCharacters));
        }
        return score;
    }

    private static string Snippet(string text, string query, SearchText.MatchTerm[] terms)
    {
        var window = SearchText.Window(text, query);
        var result = new StringBuilder(window.Length);
        var words = terms.SelectMany(t => t.Text.Split(' ')).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var prefix = terms.LastOrDefault(t => t.Prefix).Text;
        var index = 0;
        while (index < window.Length)
        {
            if (!char.IsLetterOrDigit(window[index]))
            {
                result.Append(window[index++]);
                continue;
            }
            var start = index++;
            while (index < window.Length && char.IsLetterOrDigit(window[index])) index++;
            var word = window[start..index];
            if (words.Contains(word) || prefix is not null && word.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                result.Append(SearchText.MarkStart).Append(word).Append(SearchText.MarkEnd);
            else result.Append(word);
        }
        return result.ToString();
    }
}
