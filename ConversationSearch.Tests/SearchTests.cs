using ConversationSearch.Ingest;
using ConversationSearch.Search;
using ConversationSearch.Store;

namespace ConversationSearch.Tests;

public class SearchTests
{
    [Fact]
    public void Short_conversation_is_one_chunk()
    {
        var chunks = Chunker.Split("c1", [(0, "Customer: hello"), (3, "Bot: go ahead")], maxChars: 6000, chunkChars: 4000);

        var chunk = Assert.Single(chunks);
        Assert.Equal((0, 3), (chunk.SeqFrom, chunk.SeqTo));
        Assert.Equal("Customer: hello\nBot: go ahead", chunk.Text);
    }

    [Fact]
    public void Long_conversation_becomes_windows_that_repeat_two_messages()
    {
        var lines = Enumerable.Range(0, 30).Select(seq => (seq, $"Customer: {new string('x', 89)}")).ToList(); // 100 chars + \n

        var chunks = Chunker.Split("c1", lines, maxChars: 1000, chunkChars: 500);

        Assert.All(chunks, chunk => Assert.True(chunk.Text.Length <= 500));
        Assert.Equal(0, chunks[0].SeqFrom);
        Assert.Equal(29, chunks[^1].SeqTo);
        for (var index = 1; index < chunks.Count; index++)
            Assert.Equal(chunks[index - 1].SeqTo - 1, chunks[index].SeqFrom);
    }

    [Fact]
    public void A_message_longer_than_a_window_is_not_cut()
    {
        var lines = new List<(int, string)> { (0, "Customer: short"), (1, "Customer: " + new string('x', 900)), (2, "Bot: bye") };

        var chunks = Chunker.Split("c1", lines, maxChars: 500, chunkChars: 300);

        Assert.Contains(chunks, chunk => chunk.SeqFrom == 1 && chunk.SeqTo == 1);
        Assert.Equal(2, chunks[^1].SeqTo);
    }

    [Fact]
    public void Agent_lines_carry_the_name()
    {
        Assert.Equal("Agent (Anna): hello", Chunker.FormatLine(Party.Agent, "Anna", "hello"));
        Assert.Equal("Agent: hello", Chunker.FormatLine(Party.Agent, null, "hello"));
    }

    [Fact]
    public void Full_text_query_quotes_phrases_and_keeps_prefixes()
    {
        Assert.Equal("\"sliced bread\" OR \"tin\"* OR \"AND\" OR \"lactose free milk\"",
            Retriever.BuildFullTextQuery(["sliced bread", "tin*", "AND", "lactose \"free\" milk", "sliced bread", "?!"]));
        Assert.Null(Retriever.BuildFullTextQuery(["", "*"]));
    }

    [Fact]
    public void Rank_fusion_adds_ranks_across_lists_and_keeps_the_best_chunk_per_conversation()
    {
        var vectorRanking = new List<ChunkHit> { new(1, "a"), new(2, "b"), new(3, "a") };
        var keywordRanking = new List<ChunkHit> { new(2, "b"), new(4, "c") };

        var fused = Retriever.FuseRankings([vectorRanking, keywordRanking], limit: 10);

        Assert.Equal(new[] { "b", "a", "c" }, fused.Select(candidate => candidate.ConversationId));
        Assert.Equal(1.0 / 62 + 1.0 / 61, fused[0].Score, 12); // chunk 2: 2nd in vectors, 1st in keywords
        Assert.Equal(1.0 / 61, fused[1].Score, 12);            // chunk 1 beats chunk 3 for "a"
        Assert.Single(Retriever.FuseRankings([vectorRanking, keywordRanking], limit: 1));
    }

    [Fact]
    public void Filter_on_dates_channel_and_missing_queue()
    {
        var conversation = new Conversation("c1", "2026-03-31T23:10:00Z", "2026-04-01T00:10:00Z", "whatsapp", null, null, null,
            null, null, null, false, 3, null, null, null, "folder");

        Assert.True(new Filter("2026-03-31", "2026-03-31", "whatsapp", Filter.NoQueue).Matches(conversation));
        Assert.False(new Filter("2026-04-01", null, null, null).Matches(conversation));
        Assert.False(new Filter(null, "2026-03-30", null, null).Matches(conversation));
        Assert.False(new Filter(null, null, null, "SUPPORT").Matches(conversation));
    }

    [Fact]
    public void Only_real_citations_survive()
    {
        var messages = new List<Message>
        {
            new(3, "2026-03-16T20:33:55Z", Party.Customer, null, "Hi, do you have crustless\nsliced bread?", false),
            new(5, "2026-03-16T20:34:55Z", Party.Agent, "Anna", "Yes, in aisle 4", false),
            new(6, "2026-03-16T20:35:55Z", Party.Customer, null, "do you have crustless sliced bread?", false),
        };
        var verdict = new Verdict(true, 1.4, [
            new(3, "\"Do you have CRUSTLESS sliced bread?\""), // case, quotes and line breaks do not matter
            new(3, "repeated"),
            new(5, "we stock it in aisle four"),               // paraphrase: replaced by the message
            new(9, "does not exist"),
            new(6, "Do you have CRUSTLESS sliced bread?"),     // same quote, sent again: shown once
        ], "Asks about sliced bread.");

        var groundedVerdict = Verifier.KeepOnlyRealCitations(verdict, messages);

        Assert.Equal(1, groundedVerdict.Confidence);
        Assert.Equal(new[] { 3, 5 }, groundedVerdict.Evidence.Select(evidence => evidence.Seq));
        Assert.Equal("Do you have CRUSTLESS sliced bread?", groundedVerdict.Evidence[0].Quote);
        Assert.Equal("Yes, in aisle 4", groundedVerdict.Evidence[1].Quote);
    }
}
