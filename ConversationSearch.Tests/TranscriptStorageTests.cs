using ConversationSearch.Ingest;
using ConversationSearch.Plugins;

namespace ConversationSearch.Tests;

/// <summary>The contract between the Dataverse plug-in that writes the blobs and the API that reads them.</summary>
public class TranscriptStorageTests
{
    [Theory]
    [InlineData("2026/03/9D25BC54-62AB-49DE-93BF-308F4782AD5B.json", "9d25bc54-62ab-49de-93bf-308f4782ad5b")]
    [InlineData("2026/03/9d25bc54-62ab-49de-93bf-308f4782ad5b_78524625-e408-4664-82c1-cfaeb6aad634.json", "9d25bc54-62ab-49de-93bf-308f4782ad5b")]
    [InlineData("2026/03/readme.txt", null)]
    public void Blob_name_gives_the_conversation_id(string blobName, string? expected) =>
        Assert.Equal(expected, BlobTranscriptPoller.ConversationIdFromBlobName(blobName));

    [Fact]
    public void Polling_looks_at_the_current_and_previous_month_folders()
    {
        Assert.Equal(new[] { "2026/01/", "2025/12/" }, BlobTranscriptPoller.MonthPrefixes(new DateTime(2026, 1, 31), lookbackMonths: 2));
        Assert.Equal(new[] { "2026/01/" }, BlobTranscriptPoller.MonthPrefixes(new DateTime(2026, 1, 31), lookbackMonths: 0));
    }

    [Fact]
    public void What_the_plugin_writes_is_what_the_poller_reads()
    {
        var conversationId = Guid.Parse("9d25bc54-62ab-49de-93bf-308f4782ad5b");
        var closedOn = new DateTime(2026, 1, 31, 23, 59, 0, DateTimeKind.Utc);
        const string container = "https://contoso.blob.core.windows.net/transcripts/";

        var blobUrl = TranscriptBlobPath.BlobUrl(container, conversationId, closedOn);
        var blobName = blobUrl[container.Length..];

        Assert.Equal("2026/01/9d25bc54-62ab-49de-93bf-308f4782ad5b.json", blobName);
        Assert.Equal(conversationId.ToString(), BlobTranscriptPoller.ConversationIdFromBlobName(blobName));
        Assert.StartsWith(BlobTranscriptPoller.MonthPrefixes(closedOn, lookbackMonths: 1)[0], blobName);
    }
}
