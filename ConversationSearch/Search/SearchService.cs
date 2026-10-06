using System.Diagnostics;
using System.Globalization;
using ConversationSearch.Ai;
using ConversationSearch.Store;

namespace ConversationSearch.Search;

/// <summary>Search modes, as the UI and the API name them.</summary>
public static class SearchMode
{
    /// <summary>Vectors on the raw question, no LLM: under a second.</summary>
    public const string Quick = "quick";

    /// <summary>Plan, hybrid retrieval, verify the top candidates.</summary>
    public const string Verified = "verified";

    /// <summary>Plan and verify every conversation in the filter: maximum recall, bounded by Search:MaxExhaustive.</summary>
    public const string Exhaustive = "exhaustive";
}

public sealed record SearchRequest(string? Query, string? From, string? To, string? Channel, string? Queue, string? Mode, int? Limit);

public sealed record SearchResult(string Id, string StartedAt, string? Channel, string? Queue, string? CustomerName,
    string? CustomerPhone, string? AgentNames, bool HasAgent, int MessageCount, double Score, double? Confidence,
    string? Reason, Evidence[] Evidence, string? D365Url);

public sealed record SearchResponse(string Mode, SearchPlan? Plan, int Checked, int Discarded, int Failed,
    List<SearchResult> Results, Dictionary<string, int> ByMonth, long PromptTokens, long CompletionTokens, long ElapsedMs);

/// <summary>
/// Runs the agents in order: the planner (large model) writes the plan, hybrid retrieval (vectors + BM25, RRF) finds
/// candidates, one verifier per candidate (small model, in parallel) decides, and only grounded, cited results are
/// returned. A bad request throws ArgumentException.
/// </summary>
public sealed class SearchService(string databasePath, SearchIndex index, AzureOpenAi azureOpenAi,
    IConfiguration configuration, ILogger logger)
{
    private const int HitsPerRanking = 100;
    private const int MaxLimit = 200;
    private const string DefaultBusinessContext = "a contact center";

    /// <summary>Swapped whole after an ingest; conversations are only ever added, so a search that straddles the swap stays valid.</summary>
    public SearchIndex Index { get; set; } = index;

    private readonly int _defaultCandidates = configuration.GetValue("Search:Candidates", 40);
    private readonly int _parallelism = configuration.GetValue("Search:Parallelism", 8);
    private readonly int _maxExhaustive = configuration.GetValue("Search:MaxExhaustive", 500);
    private readonly string _businessContext =
        configuration["Search:BusinessContext"] is { Length: > 0 } businessContext ? businessContext : DefaultBusinessContext;
    private readonly string? _dynamicsUrl = configuration["Dataverse:Url"] is { Length: > 0 } url ? url.TrimEnd('/') : null;

    public async Task<SearchResponse> RunAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var question = request.Query?.Trim();
        if (string.IsNullOrEmpty(question)) throw new ArgumentException("Type what you want to find.");
        var mode = request.Mode ?? SearchMode.Verified;
        if (mode is not (SearchMode.Quick or SearchMode.Verified or SearchMode.Exhaustive))
            throw new ArgumentException($"Unknown mode: {mode}.");

        var limit = Math.Clamp(request.Limit ?? _defaultCandidates, 1, MaxLimit);
        var filter = new Filter(
            ParseDate(request.From, strict: true),
            ParseDate(request.To, strict: true),
            NullIfBlank(request.Channel),
            NullIfBlank(request.Queue));

        var response = mode == SearchMode.Quick
            ? await RunQuickSearchAsync(question, filter, limit, stopwatch, cancellationToken)
            : await RunAgenticSearchAsync(question, mode, filter, limit, stopwatch, cancellationToken);
        logger.LogInformation(
            "Search {Mode}: {Checked} checked, {Relevant} relevant, {Discarded} discarded, {Failed} not checked, " +
            "{PromptTokens}+{CompletionTokens} tokens, {ElapsedMs} ms",
            response.Mode, response.Checked, response.Results.Count, response.Discarded, response.Failed,
            response.PromptTokens, response.CompletionTokens, response.ElapsedMs);
        return response;
    }

    /// <summary>
    /// Vector similarity on the raw question, no LLM.
    /// Known limit: no BM25 here, there are no keywords without the planner. Upgrade path: BM25 on the raw words if
    /// names or numbers get missed.
    /// </summary>
    private async Task<SearchResponse> RunQuickSearchAsync(string question, Filter filter, int limit, Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var questionVector = (await azureOpenAi.EmbedAsync([question], cancellationToken))[0];
        var candidates = Retriever.FuseRankings([Index.FindNearestChunks(questionVector, filter, HitsPerRanking)], limit);
        var results = candidates.Select(candidate => ToSearchResult(candidate, verdict: null)).ToList();
        return BuildResponse(SearchMode.Quick, plan: null, candidates.Count, discardedCount: 0, failedCount: 0, results,
            new TokenUsage(), stopwatch);
    }

    /// <summary>Plans, retrieves (or takes every conversation in range), verifies each candidate and keeps the grounded ones.</summary>
    private async Task<SearchResponse> RunAgenticSearchAsync(string question, string mode, Filter filter, int limit,
        Stopwatch stopwatch, CancellationToken cancellationToken)
    {
        var usage = new TokenUsage();
        var plan = await QueryPlanner.CreatePlanAsync(azureOpenAi, _businessContext, question, usage, cancellationToken);

        // Dates in the question count only where the UI left the filter empty.
        filter = filter with { From = filter.From ?? ParseDate(plan.DateFrom), To = filter.To ?? ParseDate(plan.DateTo) };

        var candidates = mode == SearchMode.Exhaustive
            ? AllConversationsInFilter(filter)
            : await RetrieveCandidatesAsync(plan, filter, limit, cancellationToken);
        var verdicts = await VerifyCandidatesAsync(question, plan.Criteria, candidates, usage, cancellationToken);

        var results = candidates.Zip(verdicts)
            .Where(pair => pair.Second is { Relevant: true })
            .Select(pair => ToSearchResult(pair.First, pair.Second))
            .OrderByDescending(result => result.Confidence)
            .ThenByDescending(result => result.Score)
            .ThenByDescending(result => result.StartedAt)
            .ToList();
        var discardedCount = verdicts.Count(verdict => verdict is { Relevant: false });
        var failedCount = verdicts.Count(verdict => verdict is null);
        return BuildResponse(mode, plan, candidates.Count, discardedCount, failedCount, results, usage, stopwatch);
    }

    /// <summary>Vector ranking on the planner's semantic query fused with the BM25 ranking on its keywords.</summary>
    private async Task<List<Candidate>> RetrieveCandidatesAsync(SearchPlan plan, Filter filter, int limit,
        CancellationToken cancellationToken)
    {
        var semanticQueryVector = azureOpenAi.EmbedAsync([plan.SemanticQuery], cancellationToken);

        List<ChunkHit> keywordHits = [];
        if (Retriever.BuildFullTextQuery(plan.Keywords) is { } matchExpression)
        {
            using var connection = Database.Open(databasePath);
            keywordHits = Database.SearchFullText(connection, matchExpression)
                .Where(hit => Index.ConversationMatches(hit.ConversationId, filter))
                .Take(HitsPerRanking)
                .ToList();
        }

        var vectorHits = Index.FindNearestChunks((await semanticQueryVector)[0], filter, HitsPerRanking);
        return Retriever.FuseRankings([vectorHits, keywordHits], limit);
    }

    private List<Candidate> AllConversationsInFilter(Filter filter)
    {
        var candidates = Index.Conversations.Values
            .Where(conversation => conversation.MessageCount > 0 && filter.Matches(conversation))
            .Select(conversation => new Candidate(conversation.Id, Score: 0))
            .ToList();
        if (candidates.Count > _maxExhaustive)
            throw new ArgumentException($"There are {candidates.Count} conversations in the date range and exhaustive mode takes " +
                                        $"at most {_maxExhaustive}. Narrow the dates or use verified mode.");
        return candidates;
    }

    /// <summary>One verdict per candidate, in order; null where the call failed (content filter, quota, etc.).</summary>
    private async Task<Verdict?[]> VerifyCandidatesAsync(string question, string criteria, List<Candidate> candidates,
        TokenUsage usage, CancellationToken cancellationToken)
    {
        var verdicts = new Verdict?[candidates.Count];
        var parallelOptions = new ParallelOptions { MaxDegreeOfParallelism = _parallelism, CancellationToken = cancellationToken };
        await Parallel.ForEachAsync(Enumerable.Range(0, candidates.Count), parallelOptions, async (candidateIndex, token) =>
        {
            var conversationId = candidates[candidateIndex].ConversationId;
            try
            {
                List<Message> messages;
                using (var connection = Database.Open(databasePath))
                    messages = Database.ConversationMessages(connection, conversationId);
                verdicts[candidateIndex] = await Verifier.VerifyAsync(azureOpenAi, _businessContext, question, criteria,
                    messages, usage, token);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Could not check conversation {ConversationId}", conversationId);
            }
        });
        return verdicts;
    }

    private SearchResult ToSearchResult(Candidate candidate, Verdict? verdict)
    {
        var conversation = Index.Conversations[candidate.ConversationId];
        var recordUrl = _dynamicsUrl is null
            ? null
            : $"{_dynamicsUrl}/main.aspx?pagetype=entityrecord&etn=msdyn_ocliveworkitem&id={conversation.Id}";
        return new SearchResult(conversation.Id, conversation.StartedAt, conversation.Channel, conversation.Queue,
            conversation.CustomerName, conversation.CustomerPhone, conversation.AgentNames, conversation.HasAgent,
            conversation.MessageCount, candidate.Score, verdict?.Confidence, verdict?.Reason, verdict?.Evidence ?? [],
            recordUrl);
    }

    private static SearchResponse BuildResponse(string mode, SearchPlan? plan, int checkedCount, int discardedCount,
        int failedCount, List<SearchResult> results, TokenUsage usage, Stopwatch stopwatch)
    {
        var byMonth = results
            .GroupBy(result => result.StartedAt[..7])
            .OrderBy(month => month.Key)
            .ToDictionary(month => month.Key, month => month.Count());
        return new SearchResponse(mode, plan, checkedCount, discardedCount, failedCount, results, byMonth,
            usage.PromptTokens, usage.CompletionTokens, stopwatch.ElapsedMilliseconds);
    }

    /// <summary>yyyy-MM-dd or null. From the UI a wrong date is an error; from the planner it is ignored.</summary>
    private static string? ParseDate(string? value, bool strict = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return strict ? throw new ArgumentException($"Invalid date: {value} (use yyyy-MM-dd).") : null;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
