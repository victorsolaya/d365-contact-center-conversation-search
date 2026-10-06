# Agentic conversation search for Dynamics 365 Contact Center

This solution combines Dynamics 365 Contact Center, Microsoft Copilot Studio, Dataverse, Azure Blob Storage, Azure OpenAI and Azure App Service so that supervisors, quality analysts and AI agents can ask a question in plain language and get back every customer conversation about that topic, with the customer's own words as evidence. Any industry that runs a contact center on Dynamics 365 can use it. The sample implementation is called Conversation Radar.

## Introduction

Dynamics 365 Contact Center stores the transcript of every conversation (WhatsApp, web chat, and voice when transcription is on) as a single JSON document. That works well for replaying one conversation. It doesn't help much when a manager asks something like "which customers asked about long-life products this spring?", "where do customers complain about late deliveries?" or "how many people asked for allergen information?". To answer that today, someone has to open transcripts one by one, or read a sample and hope the topic turns up.

This reference architecture adds an agentic search layer that is fed by the transcripts of closed conversations:

- When a conversation closes, a Dataverse plug-in copies its transcript to Azure Blob Storage, which becomes the source of truth for search. The plug-in signs in with Power Platform managed identity, so no keys or secrets are involved.
- The API reads new blobs with its own managed identity, cleans them up and indexes them. The index is only a cache and can be rebuilt from Blob Storage at any time.
- For each question, a planner agent writes a retrieval plan and a rule for what counts as relevant. Hybrid retrieval (vectors and BM25, combined with reciprocal rank fusion) finds candidate conversations. Up to forty verifier agents then read the candidates in full, in parallel, and keep the ones that meet the rule, quoting the exact words. Code checks every quote against the transcript.
- People reach the search in two ways: a page inside the Customer Service workspace, and a Model Context Protocol (MCP) tool that a Copilot Studio agent, Microsoft 365 Copilot or any other MCP client can call.

Use cases and industries. Retail, consumer goods, telecommunications, utilities, travel, financial services and the public sector are all good fits. It suits any organization whose customers reach it through Contact Center channels and that needs to answer one-off questions about what customers say, backed by evidence.

When to define it in the implementation. Plan it as part of the solution design for the Contact Center workstream, since it depends on decisions made there: how long transcripts are kept, which context variables the Copilot Studio bot passes on when it hands off (queue, customer, topics, transfer reason), the security model for conversations, and the Azure landing zone and data residency for Blob Storage and Azure OpenAI. Build it after go-live, once there are a few weeks of real transcripts to tune and test it with.

Key stakeholders. Customer service operations (supervisors, quality and training), the product or category owners who use the findings, the Dynamics 365 and Power Platform architects, the Azure platform team, security and data protection officers (transcripts contain personal data), and the Copilot Studio makers who will use the MCP tool.

## Architecture

![Agentic conversation search for Dynamics 365 Contact Center: reference architecture](images/agentic-conversation-search-reference-architecture.svg)

## Dataflow

1. Customers talk to the contact center. A Copilot Studio bot answers first on WhatsApp, web chat or voice and hands off to a customer service representative with context variables (queue, customer, topics, transfer reason).
2. Contact Center stores the conversation in Dataverse: one `msdyn_ocliveworkitem` row per conversation and, when the conversation closes, its transcript as a JSON note on `msdyn_transcript`.
3. A Dataverse plug-in runs asynchronously when that transcript note is created, and gets an Entra ID token for Storage through Power Platform managed identity.
4. The plug-in writes the transcript to Azure Blob Storage as `transcripts/{yyyy}/{MM}/{conversationId}.json`. Blob Storage is the system of record for search, with its own retention and lifecycle policies.
5. The API ingests new blobs. A background service in the API (Azure App Service, .NET 10) lists the container with its managed identity, downloads only the conversations it hasn't indexed, parses them, tells customer, bot and representative apart, extracts the context metadata, drops the bot's template messages, chunks long conversations, embeds the chunks with Azure OpenAI and stores them in the index (SQLite with FTS5 and vectors in memory).
6. A supervisor opens the Conversation Radar page, a web resource inside the Customer Service workspace. It reads its configuration from solution environment variables and signs the user in to Microsoft Entra ID with MSAL, as a single-page application without a secret, to get a token for the API.
7. The page sends the question to the API with the bearer token. The page only reads: nothing in the browser writes to the index.
8. The search orchestrator works with Azure OpenAI. The planner agent (large reasoning model) writes the plan; hybrid retrieval picks the top 40 candidates (or every conversation in the date range in exhaustive mode); 40 verifier agents (small reasoning model) read one candidate each, in parallel; a grounding check in code keeps only real citations.
9. The page applies Dataverse security. It asks Dataverse, as the user, which of the returned conversations the user can open, hides the rest, and shows the verified conversations with quotes, confidence, a count by month and a link to the record.
10. Managers can ask an agent instead. A Copilot Studio agent, published to Teams and Microsoft 365 Copilot, calls the `search_conversations` tool on the API's MCP endpoint through an OAuth 2.0 connection to Microsoft Entra ID, and answers with the verified conversations. The tool's output carries no customer name or phone number.

## Agentic design

The search is an agentic workflow. The models decide what to look for and whether each conversation qualifies. The code decides how to retrieve candidates, how many agents run, and what is accepted as evidence.

![How one question is answered: planner, hybrid retrieval, parallel verifiers and grounding](images/agentic-search-flow.svg)

| Pattern | How it is applied | Why |
|---|---|---|
| Planner / executor | One call to a large reasoning model produces a semantic query, 8 to 25 literal keywords (with `*` for word variants), dates and the verification criteria | Abstract questions ("long-life products") never appear literally; the planner expands them into what customers actually write ("sliced bread", "canned tuna", "rice") |
| Shared contract between agents | The planner writes the criteria; every verifier applies exactly that criteria | One definition of "relevant" per question; no drift between retrieval and verification |
| Parallel specialist agents | Up to 40 verifier calls to a small reasoning model, one per candidate conversation, each reading the whole transcript | Retrieval ranks by similarity; only the verifier decides relevance, so similar-but-unrelated conversations are discarded |
| Structured outputs | Both agents answer with strict JSON schemas (Azure OpenAI structured outputs) | No free-text parsing; the orchestrator never guesses |
| Grounding guardrail | Code checks every quote against the cited message; unknown messages are dropped, paraphrases are replaced by the real message, confidence is clamped | The user only ever sees text that is literally in the transcript |
| Failure isolation | A failed verification (quota, content filter) is counted and reported, never fatal | One bad call doesn't lose the other answers |
| Tool for other agents | The verified search is an MCP tool (`search_conversations`, read-only, stateless Streamable HTTP) with a typed output schema | Copilot Studio and Microsoft 365 Copilot can hand off "find the conversations where..." without knowing how it works |
| Human in the loop | Results open the transcript with the evidence highlighted and link to the Dynamics 365 record | Decisions stay with people, backed by the source |

There are three modes, each with a different balance of cost and recall. Quick mode runs a vector search on the question as typed, with no language model. Verified mode, the default, uses the planner, retrieval and 40 verifiers. Exhaustive mode uses the planner and runs a verifier on every conversation in the date range, up to a configurable limit.

## Components

- [Dynamics 365 Contact Center](https://www.microsoft.com/dynamics-365/products/contact-center) runs the WhatsApp, web chat and voice channels, routing and queues, and stores every conversation and its transcript.
- [Dynamics 365 Customer Service](https://www.microsoft.com/dynamics-365/products/customer-service) provides the Customer Service workspace where supervisors open the search page and the conversation records it links to.
- [Microsoft Copilot Studio](https://www.microsoft.com/microsoft-copilot/microsoft-copilot-studio) builds the front-line bot that hands off with context variables, and the agent that calls the search as an MCP tool from Teams and Microsoft 365 Copilot.
- [Microsoft Dataverse](https://www.microsoft.com/power-platform/dataverse) holds conversations and transcripts, enforces security roles (the page checks access as the user) and stores the environment variables of the solution.
- [Dataverse plug-ins](https://learn.microsoft.com/power-apps/developer/data-platform/plug-ins) run the C# code that copies each transcript to Blob Storage when the conversation closes, asynchronously and inside the Dataverse event pipeline, authenticated with [Power Platform managed identity](https://learn.microsoft.com/power-platform/admin/set-up-managed-identity).
- [Power Apps](https://www.microsoft.com/power-platform/products/power-apps) hosts the search page as a web resource in the model-driven app, packaged in a solution for application lifecycle management.
- [Azure Blob Storage](https://azure.microsoft.com/products/storage/blobs) keeps one JSON transcript per closed conversation: the system of record the index is built from, with retention and lifecycle policies.
- [Azure OpenAI](https://azure.microsoft.com/products/ai-services/openai-service) provides the planner (large reasoning model), the verifiers (small reasoning model) and the embeddings (`text-embedding-3-large` at 1024 dimensions), through the v1 API with structured outputs.
- [Azure App Service](https://azure.microsoft.com/products/app-service) runs the .NET 10 API: blob ingestion, search orchestrator, REST endpoints for the page and the MCP endpoint for agents. The index is a SQLite file with FTS5 and in-memory vectors.
- [Microsoft Entra ID](https://www.microsoft.com/security/business/identity-access/microsoft-entra-id) signs users in (single-page application registration, no secret), issues the tokens the API validates for both the page and the agent, and gives the API a managed identity for Blob Storage.
- [Model Context Protocol](https://modelcontextprotocol.io) is the open protocol the API uses to publish the search as a tool for agents.

## Alternatives considered

- Azure AI Search agentic retrieval with a blob knowledge source. It indexes a container with integrated vectorization and answers questions from the best-matching chunks, which works well for "what do customers say about X?". It's a poor fit for "which conversations, and how many per month", because it doesn't judge relevance conversation by conversation, it can't do an exhaustive pass, and it would index the raw transcript JSON (context payloads, card markup, bot templates) unless a custom parser ran first. In this architecture Azure AI Search is still the way to scale the index: once you need more than one instance or a few hundred thousand chunks, it replaces SQLite and nothing else has to change.
- A Power Automate flow instead of the plug-in. It needs no code, but the copy step would then sit outside source control and code review, depend on a connection owned by a particular person, and count against flow run limits. The plug-in is versioned with the rest of the code, runs in the Dataverse event pipeline and needs no connection or secret.
- Reading Dataverse from the browser and uploading transcripts to the API. This avoids Blob Storage, but the API would have to trust whatever a signed-in browser sends, and new conversations would only arrive when someone opened the page. Copying transcripts to Blob Storage when the conversation closes keeps ingestion on the server, continuous and auditable.
- Customer Service historical analytics and Copilot summaries. These give you trends and per-conversation summaries out of the box, and they work well alongside this solution. What they don't do is answer one-off questions across many conversations with the exact words as evidence.

## Scenario details

Contoso, a retail chain, serves its customers on WhatsApp and web chat through Dynamics 365 Contact Center. A Copilot Studio bot answers first and passes customers to a representative when needed. Customers write casually, with typos and product names that nobody tags. Category, service and quality managers keep asking questions that the standard reports can't answer, because the answer is in the text rather than in a field. Which products do customers ask for and not find? Why do they ask for a person? Which complaints keep coming back? The transcripts hold the answers, but each one takes hours of reading, so most questions are either never answered or answered from a small sample.

Contoso wants to answer a one-off question in seconds, with every conversation backed by a quote and a link to the record. It also wants to keep the Dynamics 365 security model so that nobody sees conversations they can't open, keep personal data inside its own Azure tenant and region, spend cents rather than euros per question, and offer the same search to the agents it builds in Copilot Studio. The [business value case study](business-value-case-study.md) estimates the value and lists what to measure. The MCP endpoint was tested with an MCP client (initialize, list tools, call the tool, bad input) and the blob ingestion with the Azure Storage emulator. The blob layout shared by the plug-in and the API is covered by a test. The Copilot Studio connection follows the documented onboarding wizard, described in the procedures below.

### Potential use cases

This solution was created for a retail organization. It can also be applied to industries like consumer goods, telecommunications, energy, travel, finance and government. It can be used by any organization that runs customer conversations through Dynamics 365 Contact Center or Customer Service, keeps their transcripts, and needs to answer questions about what customers say without building a data platform first.

You can use this solution to:

- Find every conversation about a product, a complaint or a process, with literal evidence, for quality review, training or root-cause analysis.
- Count and trend a topic by month, including topics nobody tagged in advance.
- Check what customers ask the bot before they escalate, to improve the bot's topics.
- Give managers the same answers inside Teams or Microsoft 365 Copilot through an agent.

## Considerations

### Reliability

- Blob Storage is the system of record; the index is a cache. Losing the index costs a rebuild, not data: on start-up the API reads the whole container, then only the folders of the last months. A rebuild re-embeds every chunk, so keep the index on persistent storage (`/home` on App Service) and a deploy or restart doesn't pay for it again.
- Ingestion is idempotent: conversations already indexed are skipped, chunks whose text didn't change keep their embedding (hash), and embeddings are committed in batches of 100, so an interrupted run resumes where it stopped.
- The Azure OpenAI client retries throttling (429) and transient errors with the service's `retry-after`. A failed verification is reported in the response (`failed`) instead of failing the whole search.
- Known limit: the index is a SQLite file, so the API runs as a single instance. Past a few hundred thousand chunks, or when you need several instances, move the index to Azure AI Search; planner, verifiers, page and MCP tool don't change.

### Security

- There are no secrets in the data path. The plug-in writes with Power Platform managed identity (Storage Blob Data Contributor on the container only) and the API reads with its App Service managed identity (Storage Blob Data Reader).
- The browser never holds a secret and never writes anything. The page uses an Entra ID single-page application registration (MSAL with PKCE) and only reads.
- The Azure OpenAI key lives only in App Service settings (or a Key Vault reference). The API validates Entra ID bearer tokens on `/api` and `/mcp`, and allows CORS only from the Dynamics 365 origin.
- The page checks every result against Dataverse as the user and hides what the user's security roles can't open.
- The agent path has no per-record trimming. Restrict who can get a token for the API (enterprise application with Assignment required), and keep the tool's output minimal: it returns no customer name or phone number. For per-record checks on the agent path, extend the API with the on-behalf-of flow against Dataverse.
- MCP servers in Copilot Studio are reached through Power Platform connectors, so data policies (DLP) govern which agents can use the tool.
- Transcripts contain personal data: keep the storage account private (no public access, private endpoint where required), deploy Blob Storage and Azure OpenAI in the customer's geography, keep the index file out of source control, and apply the same retention as the Dynamics 365 environment.

### Cost

- What drives cost. Azure OpenAI tokens, for each question and for each new conversation (embeddings). The App Service plan and Blob Storage are close to a fixed cost, and the plug-in runs inside Dataverse at no extra charge. The index doesn't need its own service: SQLite and in-memory vectors do the job until the volume calls for a search service.
- Cost per unit. Cost grows in line with the number of conversations each question verifies. One verification costs roughly the transcript's tokens plus a few hundred tokens of instructions and answer. A verified question is one planner call plus 40 verifications, and an exhaustive pass is one verification per conversation in the range. Every response reports the tokens it used, so you can see the real cost per question from day one.
- Ways to save. Use the small model for verification with reasoning effort set to none or low; strip bot templates before indexing and before verification; keep exhaustive mode for questions where recall matters and cap it (`Search:MaxExhaustive`); size `Search:Candidates` to the precision you need; move old blobs to the cool tier with a lifecycle policy.
- Sizes. Small (one business unit, up to about 50,000 chunks): a Basic App Service plan and pay-as-you-go Azure OpenAI. Medium (several teams, about 200,000 chunks): a Standard plan and a provisioned or Data Zone deployment for steadier throughput. Large (several instances or millions of chunks): Azure AI Search for the index and a Standard or Premium plan with scale-out.
- Estimate with the [Azure pricing calculator](https://azure.microsoft.com/pricing/calculator/) including App Service, Blob Storage, Azure OpenAI (planner, verifier and embedding deployments) and, for the large size, Azure AI Search. Dynamics 365 licensing is unchanged; the agent runs on Copilot Studio capacity.

### Operational excellence

- The Dataverse side ships as a solution (web resources and environment variables) that is packed and imported with Power Platform CLI; per-environment values live in a settings file, never secrets. The plug-in assembly and its step belong in the same solution.
- The plug-in runs as an asynchronous system job. If an upload fails, it shows up in System Jobs with the Storage error and can be retried, and the API picks up the blob on its next pass.
- The API logs every search with mode, checked, relevant, discarded and failed counts, tokens and time, and every ingestion pass with the conversations added; every search response returns the same figures.
- Evaluate before tuning prompts: keep a set of labeled questions and compare verified mode against exhaustive mode after every prompt or model change.

### Performance efficiency

- Verifications run in parallel (`Search:Parallelism`), so verified mode costs one planner call plus one round of verifier latency, not forty.
- The page shows the quick results first and swaps them for the verified ones when verification finishes, so users aren't left looking at an empty screen.
- Vector search is a brute-force cosine similarity over all chunks using SIMD (`System.Numerics.Tensors`), which takes milliseconds up to tens of thousands of chunks.
- Long conversations are split into overlapping windows only for retrieval; verifiers always read the whole conversation.

### Responsible AI

- Every result carries its evidence: quotes that code verified against the transcript, the verifier's reason and confidence, and a link to the source record.
- Every response states how many conversations were checked, discarded and not verified, so users know the coverage of each answer.
- Verified mode is faster but only checks the top candidates, so it can miss conversations when the question is abstract. Exhaustive mode covers that case. Measure the difference on an evaluation set before you rely on the counts.
- On borderline conversations the model may not give the same answer twice. Read the counts as a trend and the quoted conversations as the facts.

## Running the sample

The repository contains the .NET 10 API (`ConversationSearch`), the Dataverse plug-in (`ConversationSearch.Plugins`), the React page (`ConversationSearch/ClientApp`), the Dataverse solution (`Solution`) and fictitious sample transcripts (`samples/transcripts`).

1. Clone the repository and install the .NET 10 SDK, Node.js and Power Platform CLI.
2. Create the Azure OpenAI deployments (large chat model, small chat model, `text-embedding-3-large`) and store endpoint and key with `dotnet user-secrets` (or the `AzureOpenAI__Endpoint` and `AzureOpenAI__ApiKey` app settings).
3. Run `dotnet run --project ConversationSearch -- ingest` to index the sample transcripts, then `dotnet run --project ConversationSearch` and open the page. To try the Blob path locally, run the Azure Storage emulator (Azurite), upload `samples/transcripts` as is (same layout as the container) and set `TranscriptStorage:ConnectionString` to `UseDevelopmentStorage=true`.

## Deploying to Dynamics 365

These steps take the sample to a Dynamics 365 environment.

### Copy closed-conversation transcripts to Blob Storage

1. Create a storage account (no public blob access, no shared key access) and a container `transcripts` in the customer's region.
2. Create a user-assigned managed identity (or an app registration) for the plug-in and grant it **Storage Blob Data Contributor** on the `transcripts` container.
3. Build `ConversationSearch.Plugins` in Release and sign the assembly with your certificate (`signtool sign /f <cert>.pfx /fd SHA256 /t http://timestamp.digicert.com ConversationSearch.Plugins.dll`).
4. With the Plugin Registration Tool, register the assembly and a step on message **Create**, table **annotation**, stage **PostOperation**, mode **Asynchronous**, with the container URL (`https://<account>.blob.core.windows.net/transcripts`) as **Unsecure Configuration**. Add the assembly and the step to the solution.
5. Set up Power Platform managed identity for the assembly: add the federated identity credential to the identity from step 2, create the `managedidentities` record and bind it to the plug-in assembly, as described in [Set up Power Platform managed identity for Dataverse plug-ins](https://learn.microsoft.com/power-platform/admin/set-up-managed-identity).
6. Close a test conversation and check that `transcripts/{yyyy}/{MM}/{conversationId}.json` appears. Transcripts created before the plug-in existed need a one-off export into the same layout.

### Register the API in Microsoft Entra ID

1. In **App registrations**, create a registration for the API. Under **Expose an API**, set the Application ID URI to `api://<client-id>` and add the scope `access_as_user`.
2. Under **Authentication**, add a **Single-page application** platform with the redirect URI `https://<org>.crm.dynamics.com/WebResources/<prefix>_/conversationsearch/redirect.html`. Don't create a client secret.
3. In **Enterprise applications**, set **Assignment required** to **Yes** and assign the supervisors' group.

### Publish the API to Azure App Service

1. Create a Linux App Service with the .NET 10 runtime, enable its system-assigned managed identity and grant it **Storage Blob Data Reader** on the `transcripts` container.
2. Set the application settings `AzureOpenAI__Endpoint`, `AzureOpenAI__ApiKey` (or a Key Vault reference), `TranscriptStorage__AccountUrl` (`https://<account>.blob.core.windows.net`), `Auth__TenantId`, `Auth__ClientId`, `Cors__Origins__0` (`https://<org>.crm.dynamics.com`), `Dataverse__Url`, `Search__BusinessContext`, the `Ingest__ContextFields__*` names your bot uses, and `Storage__DbPath` (`/home/data/conversations.db`, persistent storage).
3. Run `npm run build` in `ConversationSearch/ClientApp` and deploy the API with `dotnet publish`. On start-up it reads the whole container, then every `TranscriptStorage:PollMinutes`.

### Import the Dataverse solution

1. Set your publisher and prefix in `Solution/src/Other/Solution.xml` and copy `Solution/settings/contoso.crm.dynamics.com.json` to `<org-host>.json` with the API URL, tenant ID and client ID.
2. Select the target environment with `pac auth select` and run `npm run deploy -- https://<org>.crm.dynamics.com` in `ConversationSearch/ClientApp`. The script refuses to import if the active profile points to another environment.
3. Add the page `https://<org>.crm.dynamics.com/WebResources/<prefix>_/conversationsearch/index.html` to the Customer Service workspace sitemap for the supervisors' security role.

### Give a Copilot Studio agent the search tool

1. Create a second app registration for the agent's connection, with a client secret and the delegated permission `access_as_user` on the API.
2. In Copilot Studio, open the agent (generative orchestration on), go to **Tools** > **Add a tool** > **New tool** > **Model Context Protocol**.
3. Enter **Server name** `Conversation Radar`, a **Server description** that says what questions it answers, and **Server URL** `https://<app-service>/mcp`.
4. Choose **OAuth 2.0** > **Manual**: client ID and secret of the agent's registration, authorization URL `https://login.microsoftonline.com/<tenant>/oauth2/v2.0/authorize`, token and refresh URL `https://login.microsoftonline.com/<tenant>/oauth2/v2.0/token`, scopes `api://<api-client-id>/access_as_user offline_access`.
5. Select **Create**, copy the callback URL into the agent registration as a **Web** redirect URI, then **Create a new connection** and **Add to agent**.
6. Publish the agent to Teams and Microsoft 365 Copilot, and check that your data policies allow the connector.

## Next step

[Extend your agent with Model Context Protocol in Copilot Studio](https://learn.microsoft.com/microsoft-copilot-studio/agent-extend-action-mcp)

## Related resources

- [AI agent orchestration patterns (Azure Architecture Center)](https://learn.microsoft.com/azure/architecture/ai-ml/guide/ai-agent-design-patterns)
- [AI workloads on Azure (Well-Architected Framework)](https://learn.microsoft.com/azure/well-architected/ai/)
- [Power Platform well-architected](https://learn.microsoft.com/power-platform/well-architected/)
- [Structured outputs in Azure OpenAI](https://learn.microsoft.com/azure/ai-foundry/openai/how-to/structured-outputs)
- [Blob knowledge sources for agentic retrieval in Azure AI Search](https://learn.microsoft.com/azure/search/agentic-knowledge-source-how-to-blob)
- [msdyn_transcript table reference](https://learn.microsoft.com/dynamics365/customer-service/develop/reference/entities/msdyn_transcript)
- [Web resources in model-driven apps](https://learn.microsoft.com/power-apps/developer/model-driven-apps/web-resources)
- [Single-page application sign-in with Microsoft Entra ID](https://learn.microsoft.com/entra/identity-platform/scenario-spa-overview)
- [Business value case study](business-value-case-study.md)

## Author

[Víctor Sánchez](https://www.linkedin.com/in/victorsanchezolaya), Solution Architect
