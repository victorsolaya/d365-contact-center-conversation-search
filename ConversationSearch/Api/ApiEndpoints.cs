using ConversationSearch.Search;
using ConversationSearch.Store;
using Microsoft.AspNetCore.Mvc;

namespace ConversationSearch.Api;

/// <summary>Read-only REST API used by the web resource: corpus stats, transcript viewer and search.</summary>
public static class ApiEndpoints
{
    public static void MapApiEndpoints(this WebApplication app, string databasePath, bool requireLogin)
    {
        var api = app.MapGroup("/api");
        if (requireLogin) api.RequireAuthorization();

        api.MapGet("/stats", () => GetStats(databasePath));
        api.MapGet("/conversations/{id}", (string id) => GetConversation(databasePath, id));
        api.MapPost("/search", SearchAsync);
    }

    private static CorpusStats GetStats(string databasePath)
    {
        using var connection = Database.Open(databasePath);
        return Database.Stats(connection);
    }

    private static IResult GetConversation(string databasePath, string conversationId)
    {
        using var connection = Database.Open(databasePath);
        return Database.FindConversation(connection, conversationId) is { } conversation
            ? Results.Ok(new { conversation, messages = Database.ConversationMessages(connection, conversationId) })
            : Results.NotFound();
    }

    private static async Task<IResult> SearchAsync(SearchRequest request, [FromServices] SearchService? searchService,
        CancellationToken cancellationToken)
    {
        if (searchService is null)
            return Results.Json(new { error = "AzureOpenAI:Endpoint and AzureOpenAI:ApiKey are not configured." }, statusCode: 503);
        try
        {
            return Results.Ok(await searchService.RunAsync(request, cancellationToken));
        }
        catch (ArgumentException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
    }
}
