using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace ConversationSearch.Store;

/// <summary>Who wrote a message, as stored in message.party and shown by the UI.</summary>
public static class Party
{
    public const string Customer = "customer";
    public const string Agent = "agent";
    public const string Bot = "bot";
    public const string Internal = "internal";
}

public sealed record Conversation(
    string Id,
    string StartedAt,
    string EndedAt,
    string? Channel,
    string? Queue,
    string? Locale,
    string? CustomerName,
    string? CustomerPhone,
    string? ContactId,
    string? AgentNames,
    bool HasAgent,
    int MessageCount,
    string? FirstMessage,
    string? Topics,
    string? TransferReason,
    string Source);

public sealed record Message(int Seq, string CreatedAt, string Party, string? SenderName, string Text, bool IsBoilerplate);

public sealed record IndexableMessage(string ConversationId, int Seq, string Party, string? SenderName, string Text);

public sealed record ChunkRow(string ConversationId, int SeqFrom, int SeqTo, string Text);

public sealed record ChunkVector(long Id, string ConversationId, float[] Vector);

public sealed record ChunkHit(long ChunkId, string ConversationId);

public sealed record KeyCount(string? Key, int Count);

public sealed record CorpusStats(int Conversations, Dictionary<string, int> Messages, List<KeyCount> ByMonth,
    List<KeyCount> ByChannel, List<KeyCount> ByQueue);

/// <summary>All the SQL. One connection per request or per ingest run (Microsoft.Data.Sqlite pools them).</summary>
public static class Database
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS conversation (
          id TEXT PRIMARY KEY,
          started_at TEXT NOT NULL,
          ended_at TEXT NOT NULL,
          channel TEXT,
          queue TEXT, locale TEXT,
          customer_name TEXT, customer_phone TEXT, contact_id TEXT,
          agent_names TEXT,
          has_agent INTEGER NOT NULL,
          message_count INTEGER NOT NULL,
          first_message TEXT, topics TEXT, transfer_reason TEXT,
          source TEXT NOT NULL, ingested_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS message (
          conversation_id TEXT NOT NULL, seq INTEGER NOT NULL,
          created_at TEXT NOT NULL,
          party TEXT NOT NULL,
          sender_name TEXT, text TEXT NOT NULL,
          is_boilerplate INTEGER NOT NULL DEFAULT 0,
          PRIMARY KEY (conversation_id, seq)
        );
        CREATE TABLE IF NOT EXISTS chunk (
          id INTEGER PRIMARY KEY, conversation_id TEXT NOT NULL,
          seq_from INTEGER, seq_to INTEGER,
          text TEXT NOT NULL, text_hash TEXT NOT NULL,
          embedding BLOB
        );
        CREATE VIRTUAL TABLE IF NOT EXISTS chunk_fts USING fts5(text, content='chunk', content_rowid='id',
          tokenize='unicode61 remove_diacritics 2');
        CREATE INDEX IF NOT EXISTS ix_conversation_started ON conversation(started_at);
        CREATE INDEX IF NOT EXISTS ix_chunk_conversation ON chunk(conversation_id);
        """;

    private const string SelectConversation = """
        SELECT id, started_at, ended_at, channel, queue, locale, customer_name, customer_phone, contact_id,
          agent_names, has_agent, message_count, first_message, topics, transfer_reason, source
        FROM conversation
        """;

    public static SqliteConnection Open(string databasePath)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString());
        connection.Open();
        return connection;
    }

    public static SqliteConnection OpenAndMigrate(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        var connection = Open(databasePath);
        Execute(connection, Schema);
        return connection;
    }

    // --- ingest ------------------------------------------------------------

    public static HashSet<string> ConversationIds(SqliteConnection connection) =>
        ReadRows(CreateCommand(connection, "SELECT id FROM conversation"), reader => reader.GetString(0)).ToHashSet();

    public static void InsertConversation(SqliteConnection connection, SqliteTransaction transaction,
        Conversation conversation, IEnumerable<Message> messages)
    {
        using (var insertConversation = CreateCommand(connection, """
            INSERT INTO conversation (id, started_at, ended_at, channel, queue, locale, customer_name, customer_phone,
              contact_id, agent_names, has_agent, message_count, first_message, topics, transfer_reason, source,
              ingested_at)
            VALUES ($id, $started, $ended, $channel, $queue, $locale, $customerName, $customerPhone, $contactId,
              $agentNames, $hasAgent, $messageCount, $firstMessage, $topics, $transferReason, $source,
              $ingestedAt)
            """, transaction,
            ("$id", conversation.Id), ("$started", conversation.StartedAt), ("$ended", conversation.EndedAt),
            ("$channel", conversation.Channel), ("$queue", conversation.Queue), ("$locale", conversation.Locale),
            ("$customerName", conversation.CustomerName), ("$customerPhone", conversation.CustomerPhone),
            ("$contactId", conversation.ContactId), ("$agentNames", conversation.AgentNames),
            ("$hasAgent", conversation.HasAgent), ("$messageCount", conversation.MessageCount),
            ("$firstMessage", conversation.FirstMessage), ("$topics", conversation.Topics),
            ("$transferReason", conversation.TransferReason), ("$source", conversation.Source),
            ("$ingestedAt", DateTime.UtcNow.ToString("O"))))
            insertConversation.ExecuteNonQuery();

        using var insertMessage = CreateCommand(connection, """
            INSERT INTO message (conversation_id, seq, created_at, party, sender_name, text, is_boilerplate)
            VALUES ($id, $seq, $created, $party, $sender, $text, $boilerplate)
            """, transaction,
            ("$id", conversation.Id), ("$seq", 0), ("$created", ""), ("$party", ""), ("$sender", null), ("$text", ""),
            ("$boilerplate", false));
        foreach (var message in messages)
        {
            insertMessage.Parameters["$seq"].Value = message.Seq;
            insertMessage.Parameters["$created"].Value = message.CreatedAt;
            insertMessage.Parameters["$party"].Value = message.Party;
            insertMessage.Parameters["$sender"].Value = (object?)message.SenderName ?? DBNull.Value;
            insertMessage.Parameters["$text"].Value = message.Text;
            insertMessage.Parameters["$boilerplate"].Value = message.IsBoilerplate;
            insertMessage.ExecuteNonQuery();
        }
    }

    public static List<(string ConversationId, int Seq, string Text)> BotMessages(SqliteConnection connection) =>
        ReadRows(CreateCommand(connection, "SELECT conversation_id, seq, text FROM message WHERE party = $bot", null,
                ("$bot", Party.Bot)),
            reader => (reader.GetString(0), reader.GetInt32(1), reader.GetString(2)));

    public static void MarkBoilerplate(SqliteConnection connection, IEnumerable<(string ConversationId, int Seq)> messages)
    {
        using var transaction = connection.BeginTransaction();
        Execute(connection, "UPDATE message SET is_boilerplate = 0", transaction);
        using var update = CreateCommand(connection,
            "UPDATE message SET is_boilerplate = 1 WHERE conversation_id = $id AND seq = $seq", transaction,
            ("$id", ""), ("$seq", 0));
        foreach (var (conversationId, seq) in messages)
        {
            update.Parameters["$id"].Value = conversationId;
            update.Parameters["$seq"].Value = seq;
            update.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>What goes into the index: customer, agent and bot messages that are not templates.</summary>
    public static List<IndexableMessage> IndexableMessages(SqliteConnection connection) =>
        ReadRows(CreateCommand(connection, """
                SELECT conversation_id, seq, party, sender_name, text FROM message
                WHERE party <> $internal AND is_boilerplate = 0 AND text <> ''
                ORDER BY conversation_id, seq
                """, null, ("$internal", Party.Internal)),
            reader => new IndexableMessage(reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
                ReadNullableString(reader, 3), reader.GetString(4)));

    /// <summary>Replaces every chunk and the FTS index; a chunk whose text did not change keeps its embedding.</summary>
    public static (int Total, int Reused) ReplaceChunks(SqliteConnection connection, IReadOnlyCollection<ChunkRow> chunks)
    {
        var embeddingsByHash = new Dictionary<string, byte[]>();
        var existingEmbeddings = ReadRows(
            CreateCommand(connection, "SELECT text_hash, embedding FROM chunk WHERE embedding IS NOT NULL"),
            reader => (Hash: reader.GetString(0), Embedding: (byte[])reader.GetValue(1)));
        foreach (var (hash, embedding) in existingEmbeddings) embeddingsByHash[hash] = embedding;

        var reusedCount = 0;
        using var transaction = connection.BeginTransaction();
        Execute(connection, "DELETE FROM chunk", transaction);
        using var insert = CreateCommand(connection, """
            INSERT INTO chunk (conversation_id, seq_from, seq_to, text, text_hash, embedding)
            VALUES ($conversation, $from, $to, $text, $hash, $embedding)
            """, transaction,
            ("$conversation", ""), ("$from", 0), ("$to", 0), ("$text", ""), ("$hash", ""), ("$embedding", null));
        foreach (var chunk in chunks)
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(chunk.Text)));
            var embedding = embeddingsByHash.GetValueOrDefault(hash);
            if (embedding is not null) reusedCount++;

            insert.Parameters["$conversation"].Value = chunk.ConversationId;
            insert.Parameters["$from"].Value = chunk.SeqFrom;
            insert.Parameters["$to"].Value = chunk.SeqTo;
            insert.Parameters["$text"].Value = chunk.Text;
            insert.Parameters["$hash"].Value = hash;
            insert.Parameters["$embedding"].Value = (object?)embedding ?? DBNull.Value;
            insert.ExecuteNonQuery();
        }
        Execute(connection, "INSERT INTO chunk_fts(chunk_fts) VALUES('rebuild')", transaction);
        transaction.Commit();
        return (chunks.Count, reusedCount);
    }

    public static List<(long Id, string Text)> ChunksWithoutEmbedding(SqliteConnection connection) =>
        ReadRows(CreateCommand(connection, "SELECT id, text FROM chunk WHERE embedding IS NULL ORDER BY id"),
            reader => (reader.GetInt64(0), reader.GetString(1)));

    public static void SetEmbeddings(SqliteConnection connection, IEnumerable<(long Id, float[] Vector)> vectors)
    {
        using var transaction = connection.BeginTransaction();
        using var update = CreateCommand(connection, "UPDATE chunk SET embedding = $embedding WHERE id = $id", transaction,
            ("$embedding", Array.Empty<byte>()), ("$id", 0L));
        foreach (var (chunkId, vector) in vectors)
        {
            update.Parameters["$embedding"].Value = MemoryMarshal.AsBytes(vector.AsSpan()).ToArray(); // float32 little-endian
            update.Parameters["$id"].Value = chunkId;
            update.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    // --- search ------------------------------------------------------------

    public static List<Conversation> Conversations(SqliteConnection connection) =>
        ReadRows(CreateCommand(connection, SelectConversation), ReadConversation);

    public static List<ChunkVector> ChunkVectors(SqliteConnection connection) =>
        ReadRows(CreateCommand(connection, "SELECT id, conversation_id, embedding FROM chunk WHERE embedding IS NOT NULL"),
            reader => new ChunkVector(reader.GetInt64(0), reader.GetString(1),
                MemoryMarshal.Cast<byte, float>((byte[])reader.GetValue(2)).ToArray()));

    /// <summary>Every chunk matching the FTS5 expression, best BM25 first.</summary>
    public static List<ChunkHit> SearchFullText(SqliteConnection connection, string matchExpression) =>
        ReadRows(CreateCommand(connection, """
                SELECT chunk.id, chunk.conversation_id FROM chunk_fts JOIN chunk ON chunk.id = chunk_fts.rowid
                WHERE chunk_fts MATCH $match ORDER BY bm25(chunk_fts)
                """, null, ("$match", matchExpression)),
            reader => new ChunkHit(reader.GetInt64(0), reader.GetString(1)));

    // --- api ---------------------------------------------------------------

    public static CorpusStats Stats(SqliteConnection connection) => new(
        Conversations: ReadRows(CreateCommand(connection, "SELECT COUNT(*) FROM conversation"), reader => reader.GetInt32(0)).Single(),
        Messages: ReadKeyCounts(connection, "SELECT party, COUNT(*) FROM message GROUP BY party ORDER BY 2 DESC")
            .ToDictionary(keyCount => keyCount.Key!, keyCount => keyCount.Count),
        ByMonth: ReadKeyCounts(connection, "SELECT substr(started_at, 1, 7), COUNT(*) FROM conversation GROUP BY 1 ORDER BY 1"),
        ByChannel: ReadKeyCounts(connection, "SELECT channel, COUNT(*) FROM conversation GROUP BY 1 ORDER BY 2 DESC"),
        ByQueue: ReadKeyCounts(connection, "SELECT queue, COUNT(*) FROM conversation GROUP BY 1 ORDER BY 2 DESC"));

    public static Conversation? FindConversation(SqliteConnection connection, string conversationId) =>
        ReadRows(CreateCommand(connection, SelectConversation + " WHERE id = $id", null, ("$id", conversationId)),
            ReadConversation).SingleOrDefault();

    public static List<Message> ConversationMessages(SqliteConnection connection, string conversationId) =>
        ReadRows(CreateCommand(connection, """
                SELECT seq, created_at, party, sender_name, text, is_boilerplate
                FROM message WHERE conversation_id = $id ORDER BY seq
                """, null, ("$id", conversationId)),
            reader => new Message(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), ReadNullableString(reader, 3),
                reader.GetString(4), reader.GetBoolean(5)));

    // --- helpers -----------------------------------------------------------

    private static Conversation ReadConversation(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        StartedAt: reader.GetString(1),
        EndedAt: reader.GetString(2),
        Channel: ReadNullableString(reader, 3),
        Queue: ReadNullableString(reader, 4),
        Locale: ReadNullableString(reader, 5),
        CustomerName: ReadNullableString(reader, 6),
        CustomerPhone: ReadNullableString(reader, 7),
        ContactId: ReadNullableString(reader, 8),
        AgentNames: ReadNullableString(reader, 9),
        HasAgent: reader.GetBoolean(10),
        MessageCount: reader.GetInt32(11),
        FirstMessage: ReadNullableString(reader, 12),
        Topics: ReadNullableString(reader, 13),
        TransferReason: ReadNullableString(reader, 14),
        Source: reader.GetString(15));

    private static List<KeyCount> ReadKeyCounts(SqliteConnection connection, string sql) =>
        ReadRows(CreateCommand(connection, sql), reader => new KeyCount(ReadNullableString(reader, 0), reader.GetInt32(1)));

    private static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = CreateCommand(connection, sql, transaction);
        command.ExecuteNonQuery();
    }

    private static SqliteCommand CreateCommand(SqliteConnection connection, string sql, SqliteTransaction? transaction = null,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static List<T> ReadRows<T>(SqliteCommand command, Func<SqliteDataReader, T> mapRow)
    {
        using (command)
        using (var reader = command.ExecuteReader())
        {
            var rows = new List<T>();
            while (reader.Read()) rows.Add(mapRow(reader));
            return rows;
        }
    }

    private static string? ReadNullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
