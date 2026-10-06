using ConversationSearch.Ai;

namespace ConversationSearch.Search;

/// <summary>Criteria is the rule the verifier applies, so planner and verifier share one definition.</summary>
public sealed record SearchPlan(string SemanticQuery, string[] Keywords, string? DateFrom, string? DateTo,
    string Criteria);

/// <summary>Planner agent: turns a natural-language question into a retrieval plan and a verification rule.</summary>
public static class QueryPlanner
{
    private const string PlanJsonSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["semanticQuery", "keywords", "dateFrom", "dateTo", "criteria"],
          "properties": {
            "semanticQuery": { "type": "string" },
            "keywords": { "type": "array", "items": { "type": "string" } },
            "dateFrom": { "type": ["string", "null"] },
            "dateTo": { "type": ["string", "null"] },
            "criteria": { "type": "string" }
          }
        }
        """;

    public static Task<SearchPlan> CreatePlanAsync(AzureOpenAi azureOpenAi, string businessContext, string question,
        TokenUsage usage, CancellationToken cancellationToken) =>
        AzureOpenAi.CompleteJsonAsync<SearchPlan>(
            azureOpenAi.Chat,
            BuildSystemPrompt(businessContext),
            $"Today is {DateTime.UtcNow:yyyy-MM-dd}.\n\nQuestion: {question}",
            "search_plan",
            PlanJsonSchema,
            usage,
            cancellationToken);

    private static string BuildSystemPrompt(string businessContext) => $"""
        You plan searches over the customer service conversations of {businessContext}. The conversations are
        between the customer, a bot and human agents, written casually and often with spelling mistakes. Turn the
        user's question into a search plan:

        - semanticQuery: one or two sentences describing what a relevant conversation would contain, with concrete
          examples, worded the way the customer or the agent would write them. It is used for similarity search.
        - keywords: 8 to 25 words or short phrases that would appear word for word in relevant conversations, in the
          language of the conversations. Turn abstract categories into concrete cases (for example, "long-life
          products" becomes "canned tuna", "rice", "pasta", "UHT milk"...). Include synonyms, informal wording and
          common misspellings. End with * the ones that have plural or other variants ("cracker*", "noodle*"). Leave out
          words that appear in almost every conversation (hello, thanks, help, the company name) unless they are the
          subject of the question.
        - dateFrom / dateTo: yyyy-MM-dd, only when the question mentions dates or periods ("in March", "last week"),
          worked out from today's date. Otherwise null.
        - criteria: the rule, specific and self-contained, that another model will use to decide whether a
          conversation is relevant after reading all of it. Say what has to appear and, if it matters, who says it.
          Read the user's intent broadly: include the cases they would want to see even if the wording differs
          (someone asking about "complaints about prices" also wants the customer who "was overcharged"), and don't
          add exclusions the user didn't ask for.
        """;
}
