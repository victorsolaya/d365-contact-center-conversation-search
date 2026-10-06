using System.Globalization;
using ConversationSearch.Ai;
using ConversationSearch.Store;
using Microsoft.Data.Sqlite;

namespace ConversationSearch.Ingest;

public sealed record IngestOptions(string TranscriptFolder, double BoilerplateShare, int MaxChunkChars, int ChunkChars,
    string[] BotNameContains, ContextFieldNames ContextFields);

public sealed record IngestCounts(int Added, int Skipped, int Unreadable);

public static class Ingester
{
    private const int EmbeddingBatchSize = 100;

    /// <summary>
    /// CLI: loads a local folder laid out like the blob container ({yyyy}/{MM}/{conversationId}.json), such as
    /// samples/transcripts, then reindexes. Idempotent: run it again to pick up new files or finish failed embeddings.
    /// </summary>
    public static async Task IngestFolderAsync(IngestOptions options, string databasePath, AzureOpenAi? azureOpenAi)
    {
        Console.WriteLine($"Transcripts: {options.TranscriptFolder}");
        Console.WriteLine($"Database: {databasePath}");

        using var connection = Database.OpenAndMigrate(databasePath);
        var transcripts = Directory.EnumerateFiles(options.TranscriptFolder, "*.json", SearchOption.AllDirectories)
            .Select(file => (ConversationId: BlobTranscriptPoller.ConversationIdFromBlobName(Path.GetFileName(file)), File: file))
            .Where(transcript => transcript.ConversationId is not null)
            .Select(transcript => (transcript.ConversationId!, (Func<string>)(() => File.ReadAllText(transcript.File))));

        var counts = AddTranscripts(connection, transcripts, options, source: "folder");
        Console.WriteLine($"{counts.Added} new, {counts.Skipped} already indexed, {counts.Unreadable} unreadable");

        await ReindexAsync(connection, options, azureOpenAi);
    }

    /// <summary>Inserts, in one transaction, the transcripts whose conversation is not in the database yet.</summary>
    public static IngestCounts AddTranscripts(SqliteConnection connection,
        IEnumerable<(string ConversationId, Func<string> ReadJson)> transcripts, IngestOptions options, string source)
    {
        var knownIds = Database.ConversationIds(connection);
        int added = 0, skipped = 0, unreadable = 0;

        using var transaction = connection.BeginTransaction();
        foreach (var (conversationId, readJson) in transcripts)
        {
            var normalizedId = Guid.Parse(conversationId).ToString();
            if (!knownIds.Add(normalizedId))
            {
                skipped++;
                continue;
            }

            var built = TranscriptParser.TryParse(readJson(), out var transcriptMessages)
                ? BuildConversation(normalizedId, transcriptMessages, options, source)
                : null;
            if (built is null)
            {
                unreadable++;
                Console.WriteLine($"  unreadable transcript, skipped: {normalizedId}");
                continue;
            }

            Database.InsertConversation(connection, transaction, built.Value.Conversation, built.Value.Messages);
            added++;
        }
        transaction.Commit();
        return new IngestCounts(added, skipped, unreadable);
    }

    /// <summary>
    /// Templates, chunks and FTS over the whole database, then embeddings for chunks that lack one.
    /// Known limit: redoes every chunk on each call (seconds with thousands of conversations). Upgrade path: with
    /// tens of thousands, chunk only the new conversations and recount templates on a schedule.
    /// </summary>
    public static async Task ReindexAsync(SqliteConnection connection, IngestOptions options, AzureOpenAi? azureOpenAi)
    {
        MarkTemplates(connection, options.BoilerplateShare);

        var chunks = Database.IndexableMessages(connection)
            .GroupBy(message => message.ConversationId)
            .SelectMany(conversation => Chunker.Split(
                conversation.Key,
                conversation.Select(message => (message.Seq, Chunker.FormatLine(message.Party, message.SenderName, message.Text))).ToList(),
                options.MaxChunkChars,
                options.ChunkChars))
            .ToList();
        var (total, reused) = Database.ReplaceChunks(connection, chunks);
        Console.WriteLine($"Chunks: {total} ({reused} kept their embedding), full-text index rebuilt");

        await EmbedPendingChunksAsync(connection, azureOpenAi);
    }

    /// <summary>One transcript to one conversation row plus its visible (and internal) messages, in order.</summary>
    public static (Conversation Conversation, List<Message> Messages)? BuildConversation(
        string conversationId, List<TranscriptMessage> transcriptMessages, IngestOptions options, string source)
    {
        // Transcripts come newest first; the numeric id (epoch ms) breaks ties within the same second.
        var ordered = transcriptMessages
            .Where(message => message.CreatedOn is not null)
            .OrderBy(message => message.CreatedOn)
            .ThenBy(message => long.TryParse(message.Id, out var epochMilliseconds) ? epochMilliseconds : 0)
            .ToList();
        if (ordered.Count == 0) return null;

        var messages = new List<Message>();
        foreach (var transcriptMessage in ordered)
        {
            var party = PartyOf(MessageClassifier.Classify(transcriptMessage, options.BotNameContains));
            if (party is null) continue;
            var text = AdaptiveCardText.ToText(transcriptMessage.Content ?? "").Trim();
            messages.Add(new Message(messages.Count, ToIsoUtc(transcriptMessage.CreatedOn!.Value), party,
                transcriptMessage.SenderName, text, IsBoilerplate: false));
        }

        var visible = messages.Where(message => message.Party != Party.Internal).ToList();
        var agentNames = visible
            .Where(message => message.Party == Party.Agent && !string.IsNullOrWhiteSpace(message.SenderName))
            .Select(message => message.SenderName!)
            .Distinct()
            .ToList();
        var context = ContextMetadata.From(ordered, options.ContextFields);

        // A few transcripts hold only control and context messages: they keep the dates of those.
        var conversation = new Conversation(
            Id: conversationId,
            StartedAt: visible.Count > 0 ? visible[0].CreatedAt : ToIsoUtc(ordered[0].CreatedOn!.Value),
            EndedAt: visible.Count > 0 ? visible[^1].CreatedAt : ToIsoUtc(ordered[^1].CreatedOn!.Value),
            Channel: context.Channel,
            Queue: context.Queue,
            Locale: context.Locale,
            CustomerName: context.CustomerName,
            CustomerPhone: context.CustomerPhone,
            ContactId: context.ContactId,
            AgentNames: agentNames.Count > 0 ? string.Join("; ", agentNames) : null,
            HasAgent: visible.Any(message => message.Party == Party.Agent),
            MessageCount: visible.Count,
            FirstMessage: context.FirstMessage,
            Topics: context.Topics,
            TransferReason: context.TransferReason,
            Source: source);

        return (conversation, messages);
    }

    private static string? PartyOf(SenderKind senderKind) => senderKind switch
    {
        SenderKind.Customer => Party.Customer,
        SenderKind.Agent => Party.Agent,
        SenderKind.Bot => Party.Bot,
        SenderKind.Internal => Party.Internal,
        _ => null // Control, system, hidden and event messages are not part of the conversation people read.
    };

    private static void MarkTemplates(SqliteConnection connection, double share)
    {
        var conversationCount = Database.ConversationIds(connection).Count;
        var botMessages = Database.BotMessages(connection);
        var templates = Boilerplate.FindTemplates(
            botMessages.Select(message => (message.ConversationId, message.Text)), conversationCount, share);
        var templateMessages = botMessages
            .Where(message => templates.Contains(Boilerplate.Normalize(message.Text)))
            .Select(message => (message.ConversationId, message.Seq))
            .ToList();
        Database.MarkBoilerplate(connection, templateMessages);

        var templateShare = botMessages.Count == 0 ? 0 : (double)templateMessages.Count / botMessages.Count;
        Console.WriteLine($"Bot templates: {templates.Count} texts, {templateMessages.Count} of {botMessages.Count} " +
                          $"messages ({templateShare:P0})");
    }

    /// <summary>Batches of 100, committed one by one: a failure keeps what was done and the next run resumes.</summary>
    private static async Task EmbedPendingChunksAsync(SqliteConnection connection, AzureOpenAi? azureOpenAi)
    {
        var pendingChunks = Database.ChunksWithoutEmbedding(connection);
        if (pendingChunks.Count == 0) return;
        if (azureOpenAi is null)
        {
            Console.WriteLine($"Azure OpenAI is not configured: {pendingChunks.Count} chunks have no embedding yet (run ingest again).");
            return;
        }

        var embeddedCount = 0;
        foreach (var batch in pendingChunks.Chunk(EmbeddingBatchSize))
        {
            try
            {
                var vectors = await azureOpenAi.EmbedAsync(batch.Select(chunk => chunk.Text));
                Database.SetEmbeddings(connection, batch.Zip(vectors, (chunk, vector) => (chunk.Id, vector)));
                embeddedCount += batch.Length;
                Console.WriteLine($"  embeddings {embeddedCount}/{pendingChunks.Count}");
            }
            catch (Exception exception)
            {
                Console.WriteLine($"Embeddings stopped at {embeddedCount}/{pendingChunks.Count}: {exception.Message}");
                Console.WriteLine("Run ingest again to finish the rest.");
                return;
            }
        }
    }

    private static string ToIsoUtc(DateTimeOffset timestamp) =>
        timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
