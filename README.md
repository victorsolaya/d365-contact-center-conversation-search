# Conversation Radar

Search Dynamics 365 Contact Center conversations by asking a question in plain language. You get back the conversations that match, with the customer's own words as evidence and a link to each record. It works from a page inside the Customer Service workspace and as an MCP tool that a Copilot Studio agent can call.

![Architecture](docs/images/agentic-conversation-search-reference-architecture.svg)

## How it works

1. When a conversation closes, a Dataverse plug-in copies its transcript to Azure Blob Storage.
2. The API picks up new transcripts, cleans them up and indexes them.
3. For each question, a planner model writes a search plan, hybrid search (vectors and BM25) finds candidates, and verifier models read each candidate in full and keep the ones that match, quoting the exact words. Code then checks every quote against the transcript.

The [architecture document](docs/agentic-conversation-search-dynamics-365-contact-center.md) explains the design, and the [business case](docs/business-value-case-study.md) estimates the value.

## Running it locally

You need the .NET 10 SDK, Node.js and an Azure OpenAI resource with a large chat model, a small chat model and `text-embedding-3-large`.

```bash
dotnet user-secrets set AzureOpenAI:Endpoint "https://<resource>.openai.azure.com/openai/v1/" --project ConversationSearch
dotnet user-secrets set AzureOpenAI:ApiKey "<key>" --project ConversationSearch

dotnet run --project ConversationSearch -- ingest   # loads the sample transcripts
cd ConversationSearch/ClientApp && npm install && npm run build && cd ../..
dotnet run --project ConversationSearch             # http://localhost:5039
dotnet test
```

To try the Blob Storage path without Azure, run the storage emulator (`npx --package azurite azurite-blob`), upload `samples/transcripts` to a container called `transcripts` and set `TranscriptStorage:ConnectionString` to `UseDevelopmentStorage=true`.

## Configuration

Settings are in `ConversationSearch/appsettings.json`. Use user secrets locally and App Service settings in Azure; keys never go in the file.

| Setting | Purpose |
|---|---|
| `AzureOpenAI:*` | Endpoint, key and the three deployments |
| `TranscriptStorage:*` | Storage account and container the transcripts land in |
| `Auth:TenantId`, `Auth:ClientId` | Entra ID app registration (leave empty to run without sign-in) |
| `Cors:Origins` | The Dynamics 365 URL that hosts the page |
| `Ingest:ContextFields` | Names of the context variables your bot passes on hand-off |
| `Search:BusinessContext` | One sentence about the business, used in the prompts |

## Project structure

```
ConversationSearch/            API (.NET 10) and the React page in ClientApp/
ConversationSearch.Plugins/    Dataverse plug-in that copies transcripts to Blob Storage
ConversationSearch.Tests/      Tests
Solution/                      Dataverse solution (environment variables)
samples/transcripts/           Made-up transcripts for local testing
docs/                          Architecture, business case and diagrams
```

Deployment steps, including the Copilot Studio agent, are in the [architecture document](docs/agentic-conversation-search-dynamics-365-contact-center.md#deploying-to-dynamics-365).
