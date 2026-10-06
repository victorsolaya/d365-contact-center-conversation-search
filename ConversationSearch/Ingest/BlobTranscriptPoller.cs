using System.Text.RegularExpressions;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using ConversationSearch.Ai;
using ConversationSearch.Search;
using ConversationSearch.Store;

namespace ConversationSearch.Ingest;

/// <summary>
/// Where closed conversations land: one blob per conversation, {yyyy}/{MM}/{conversationId}.json, holding the
/// transcript JSON as Dynamics 365 stores it on the msdyn_transcript note. AccountUrl signs in with the app's
/// managed identity (DefaultAzureCredential); ConnectionString is only for local development (Azurite).
/// </summary>
public sealed record TranscriptStorageOptions(string AccountUrl, string ConnectionString, string Container,
    int PollMinutes, int LookbackMonths)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(AccountUrl) || !string.IsNullOrWhiteSpace(ConnectionString);

    public BlobContainerClient CreateContainerClient() => string.IsNullOrWhiteSpace(ConnectionString)
        ? new BlobContainerClient(new Uri($"{AccountUrl.TrimEnd('/')}/{Container}"), new DefaultAzureCredential())
        : new BlobContainerClient(ConnectionString, Container);
}

/// <summary>
/// Blob Storage is the system of record and the SQLite index a cache rebuilt from it. The first pass reads the
/// whole container; later passes only the month folders of the last LookbackMonths months.
/// Known limit: polling, so a closed conversation becomes searchable within PollMinutes. Upgrade path: an Event
/// Grid subscription on BlobCreated calling the same IngestNewBlobsAsync.
/// </summary>
public sealed partial class BlobTranscriptPoller(TranscriptStorageOptions storageOptions, IngestOptions ingestOptions,
    string databasePath, AzureOpenAi? azureOpenAi, SearchService? searchService, ILogger<BlobTranscriptPoller> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var container = storageOptions.CreateContainerClient();
        var isFirstPass = true;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var prefixes = isFirstPass ? [""] : MonthPrefixes(DateTime.UtcNow, storageOptions.LookbackMonths);
                var addedCount = await IngestNewBlobsAsync(container, prefixes, stoppingToken);
                isFirstPass = false;
                if (addedCount > 0)
                    logger.LogInformation("{Added} new conversations from {Container}", addedCount, storageOptions.Container);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Could not read the transcript container {Container}", storageOptions.Container);
            }
            await Task.Delay(TimeSpan.FromMinutes(storageOptions.PollMinutes), stoppingToken);
        }
    }

    /// <summary>Downloads only the blobs whose conversation is not indexed yet, then reindexes and swaps the in-memory index.</summary>
    private async Task<int> IngestNewBlobsAsync(BlobContainerClient container, IEnumerable<string> prefixes,
        CancellationToken cancellationToken)
    {
        using var connection = Database.Open(databasePath);
        var knownIds = Database.ConversationIds(connection);
        var transcripts = new List<(string ConversationId, Func<string> ReadJson)>();

        foreach (var prefix in prefixes)
            await foreach (var blob in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix, cancellationToken))
            {
                var conversationId = ConversationIdFromBlobName(blob.Name);
                if (conversationId is null || !knownIds.Add(conversationId)) continue;

                var download = await container.GetBlobClient(blob.Name).DownloadContentAsync(cancellationToken);
                var json = download.Value.Content.ToString();
                transcripts.Add((conversationId, () => json));
            }
        if (transcripts.Count == 0) return 0;

        // Known limit: an unreadable blob is downloaded again on every pass that lists its month folder.
        var counts = Ingester.AddTranscripts(connection, transcripts, ingestOptions, source: "blob");
        if (counts.Added > 0)
        {
            await Ingester.ReindexAsync(connection, ingestOptions, azureOpenAi);
            if (searchService is not null) searchService.Index = SearchIndex.Load(databasePath);
        }
        return counts.Added;
    }

    /// <summary>The conversation id is the first GUID in the blob name, lowercase; null when there is none.</summary>
    public static string? ConversationIdFromBlobName(string blobName) =>
        GuidPattern().Match(blobName) is { Success: true } match ? Guid.Parse(match.Value).ToString() : null;

    /// <summary>"yyyy/MM/" folders for the current month and the previous ones, newest first.</summary>
    public static string[] MonthPrefixes(DateTime utcNow, int lookbackMonths) =>
        Enumerable.Range(0, Math.Max(1, lookbackMonths))
            .Select(monthsBack => new DateTime(utcNow.Year, utcNow.Month, 1).AddMonths(-monthsBack).ToString("yyyy'/'MM'/'"))
            .ToArray();

    [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();
}
