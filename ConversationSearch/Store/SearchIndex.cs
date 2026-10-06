using System.Numerics.Tensors;

namespace ConversationSearch.Store;

/// <summary>Filters from the UI or the planner. From/To are yyyy-MM-dd, inclusive, on the UTC start of the conversation.</summary>
public sealed record Filter(string? From, string? To, string? Channel, string? Queue)
{
    /// <summary>Queue value the UI sends for conversations whose context carries no queue (most of the bot-only ones).</summary>
    public const string NoQueue = "(no queue)";

    public bool Matches(Conversation conversation) =>
        (From is null || string.CompareOrdinal(conversation.StartedAt, From) >= 0) &&
        (To is null || string.CompareOrdinal(conversation.StartedAt[..10], To) <= 0) &&
        (Channel is null || conversation.Channel == Channel) &&
        (Queue is null || (Queue == NoQueue ? conversation.Queue is null : conversation.Queue == Queue));
}

/// <summary>
/// Conversations and chunk vectors in memory (about 4 KB per chunk at 1024 dims).
/// Reloaded after every ingest from Blob Storage; after a CLI ingest, restart the API.
/// </summary>
public sealed class SearchIndex
{
    public required IReadOnlyDictionary<string, Conversation> Conversations { get; init; }
    public required IReadOnlyList<ChunkVector> Chunks { get; init; }

    public static SearchIndex Load(string databasePath)
    {
        using var connection = Database.Open(databasePath);
        return new SearchIndex
        {
            Conversations = Database.Conversations(connection).ToDictionary(conversation => conversation.Id),
            Chunks = Database.ChunkVectors(connection),
        };
    }

    public bool ConversationMatches(string conversationId, Filter filter) =>
        Conversations.TryGetValue(conversationId, out var conversation) && filter.Matches(conversation);

    /// <summary>
    /// Cosine similarity against every chunk that passes the filter, best first.
    /// Known limit: brute force and a full sort, milliseconds up to ~50k chunks. Upgrade path: Azure AI Search as
    /// the index (see the reference architecture, "Alternatives considered").
    /// </summary>
    public List<ChunkHit> FindNearestChunks(float[] queryVector, Filter filter, int top) =>
        Chunks.Where(chunk => ConversationMatches(chunk.ConversationId, filter))
            .Select(chunk => (Chunk: chunk, Similarity: TensorPrimitives.CosineSimilarity(queryVector, chunk.Vector)))
            .OrderByDescending(scored => scored.Similarity)
            .Take(top)
            .Select(scored => new ChunkHit(scored.Chunk.Id, scored.Chunk.ConversationId))
            .ToList();
}
