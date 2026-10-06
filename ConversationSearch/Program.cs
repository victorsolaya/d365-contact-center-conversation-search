using ConversationSearch.Ai;
using ConversationSearch.Api;
using ConversationSearch.Ingest;
using ConversationSearch.Search;
using ConversationSearch.Store;

var builder = WebApplication.CreateBuilder(args);
var configuration = builder.Configuration;
var databasePath = ResolvePath("Storage:DbPath");
var ingestOptions = configuration.GetSection("Ingest").Get<IngestOptions>()!
    with { TranscriptFolder = ResolvePath("Ingest:TranscriptFolder") };
var storageOptions = configuration.GetSection("TranscriptStorage").Get<TranscriptStorageOptions>()!;
var azureOpenAi = AzureOpenAi.FromConfiguration(configuration);

// CLI verb: dotnet run -- ingest (a local folder of exported transcripts, such as samples/transcripts)
if (args is ["ingest", ..])
{
    await Ingester.IngestFolderAsync(ingestOptions, databasePath, azureOpenAi);
    return;
}

using (Database.OpenAndMigrate(databasePath)) { }
var searchIndex = SearchIndex.Load(databasePath);

var requireLogin = builder.Services.AddEntraIdAuthentication(configuration);

// The web resource runs on the Dynamics 365 origin (https://ORG.crm.dynamics.com).
var allowedOrigins = configuration.GetSection("Cors:Origins").Get<string[]>() ?? [];
builder.Services.AddCors(options =>
    options.AddDefaultPolicy(policy => policy.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod()));

if (azureOpenAi is not null)
{
    builder.Services.AddSingleton(serviceProvider => new SearchService(databasePath, searchIndex, azureOpenAi,
        configuration, serviceProvider.GetRequiredService<ILogger<SearchService>>()));
    // Stateless Streamable HTTP: no session affinity, so it scales out like the rest of the API.
    builder.Services.AddMcpServer()
        .WithHttpTransport(options => options.Stateless = true)
        .WithTools<ConversationSearchTools>();
}

// Closed conversations arrive as blobs; the API reads them with its own identity, never from the browser.
if (storageOptions.IsConfigured)
    builder.Services.AddHostedService(serviceProvider => new BlobTranscriptPoller(storageOptions, ingestOptions,
        databasePath, azureOpenAi, serviceProvider.GetService<SearchService>(),
        serviceProvider.GetRequiredService<ILogger<BlobTranscriptPoller>>()));

var app = builder.Build();
app.Logger.LogInformation("Index: {Conversations} conversations, {Chunks} chunks with embeddings, sign-in {Login}, Blob {Blob}",
    searchIndex.Conversations.Count, searchIndex.Chunks.Count, requireLogin ? "Entra ID" : "off",
    storageOptions.IsConfigured ? storageOptions.Container : "off");
if (azureOpenAi is null)
    app.Logger.LogWarning("AzureOpenAI:Endpoint or AzureOpenAI:ApiKey is missing: /api/search and /mcp will not work");

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseCors();
if (requireLogin)
{
    app.UseAuthentication();
    app.UseAuthorization();
}

app.MapApiEndpoints(databasePath, requireLogin);
if (azureOpenAi is not null)
{
    var mcpEndpoint = app.MapMcp("/mcp");
    if (requireLogin) mcpEndpoint.RequireAuthorization();
}

app.Run();

string ResolvePath(string configurationKey) =>
    Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, configuration[configurationKey]!));
