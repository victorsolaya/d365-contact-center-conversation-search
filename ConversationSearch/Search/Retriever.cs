using System.Text.RegularExpressions;
using ConversationSearch.Store;

namespace ConversationSearch.Search;

public sealed record Candidate(string ConversationId, double Score);

/// <summary>Hybrid retrieval helpers: keyword query for FTS5 and reciprocal rank fusion with the vector ranking.</summary>
public static partial class Retriever
{
    /// <summary>The usual constant for reciprocal rank fusion (Cormack et al., 2009).</summary>
    private const int RankFusionConstant = 60;

    /// <summary>
    /// FTS5 expression from the planner's keywords, OR-ed. Each keyword becomes a quoted phrase, so
    /// punctuation and words such as AND/NOT/NEAR are literal; a trailing * turns it into a prefix query.
    /// FTS5 has no stemmer for most languages: the planner writes the * where variants matter.
    /// </summary>
    public static string? BuildFullTextQuery(IEnumerable<string> keywords)
    {
        var terms = keywords
            .Select(keyword => (
                Phrase: string.Join(' ', NonWordCharacters().Split(keyword).Where(word => word.Length > 0)),
                IsPrefix: keyword.TrimEnd().EndsWith('*')))
            .Where(term => term.Phrase.Length > 0)
            .Select(term => $"\"{term.Phrase}\"{(term.IsPrefix ? "*" : "")}")
            .Distinct()
            .ToList();
        return terms.Count == 0 ? null : string.Join(" OR ", terms);
    }

    /// <summary>
    /// Reciprocal rank fusion: every chunk scores the sum of 1 / (k + rank) over the rankings it appears
    /// in, and a conversation takes the score of its best chunk.
    /// </summary>
    public static List<Candidate> FuseRankings(IEnumerable<IReadOnlyList<ChunkHit>> rankings, int limit,
        int rankFusionConstant = RankFusionConstant)
    {
        var chunkScores = new Dictionary<long, (string ConversationId, double Score)>();
        foreach (var ranking in rankings)
            for (var rank = 1; rank <= ranking.Count; rank++)
            {
                var hit = ranking[rank - 1];
                var previousScore = chunkScores.TryGetValue(hit.ChunkId, out var seen) ? seen.Score : 0;
                chunkScores[hit.ChunkId] = (hit.ConversationId, previousScore + 1.0 / (rankFusionConstant + rank));
            }

        return chunkScores.Values
            .GroupBy(chunk => chunk.ConversationId)
            .Select(conversation => new Candidate(conversation.Key, conversation.Max(chunk => chunk.Score)))
            .OrderByDescending(candidate => candidate.Score)
            .Take(limit)
            .ToList();
    }

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonWordCharacters();
}
