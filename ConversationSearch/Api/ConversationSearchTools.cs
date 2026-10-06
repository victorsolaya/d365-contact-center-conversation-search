using System.ComponentModel;
using ConversationSearch.Search;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace ConversationSearch.Api;

/// <summary>One conversation as an agent sees it: no customer name or phone (data minimization).</summary>
public sealed record AgentConversation(string Id, string StartedAt, string? Channel, string? Queue, bool HasAgent,
    double? Confidence, string? Reason, Evidence[] Evidence, string? RecordUrl);

public sealed record AgentSearchResult(string Criteria, int Checked, int Relevant, Dictionary<string, int> ByMonth,
    List<AgentConversation> Conversations);

/// <summary>
/// The verified search exposed as a Model Context Protocol tool (POST /mcp). Any agent that speaks MCP, such as
/// Copilot Studio or Microsoft 365 Copilot, can hand it a question like "find the conversations where...".
/// </summary>
[McpServerToolType]
public sealed class ConversationSearchTools(SearchService searchService)
{
    [McpServerTool(Name = "search_conversations", Title = "Search conversations", ReadOnly = true, UseStructuredContent = true)]
    [Description("""
        Finds the contact center conversations (WhatsApp, web chat, voice) that deal with a topic described in plain
        language. Each result has been checked by AI reading the whole conversation, and comes with exact quotes as
        evidence, a confidence score and a link to the record in Dynamics 365. Use it for questions such as "which
        conversations complain about delivery times?" or "how many customers asked about the loyalty card in March?".
        The byMonth and relevant figures are exact for the candidates that were checked (checked).
        """)]
    public async Task<AgentSearchResult> SearchConversationsAsync(
        [Description("The question in plain language, as a supervisor would ask it.")] string question,
        [Description("Optional start date (yyyy-MM-dd), inclusive.")] string? from = null,
        [Description("Optional end date (yyyy-MM-dd), inclusive.")] string? to = null,
        [Description("Optional channel, as Dynamics 365 labels it: whatsapp, lcw (web chat), etc.")] string? channel = null,
        CancellationToken cancellationToken = default)
    {
        SearchResponse response;
        try
        {
            var request = new SearchRequest(question, from, to, channel, Queue: null, SearchMode.Verified, Limit: null);
            response = await searchService.RunAsync(request, cancellationToken);
        }
        catch (ArgumentException exception)
        {
            throw new McpException(exception.Message); // The model reads it and can correct its call.
        }

        var conversations = response.Results
            .Select(result => new AgentConversation(result.Id, result.StartedAt, result.Channel, result.Queue,
                result.HasAgent, result.Confidence, result.Reason, result.Evidence, result.D365Url))
            .ToList();
        return new AgentSearchResult(response.Plan?.Criteria ?? question, response.Checked, conversations.Count,
            response.ByMonth, conversations);
    }
}
