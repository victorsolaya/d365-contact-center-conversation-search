using System.ClientModel;
using System.Text.Json;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Embeddings;

// Reasoning effort is still flagged as experimental in the OpenAI SDK, and the GPT-5/6 models need it.
#pragma warning disable OPENAI001

namespace ConversationSearch.Ai;

public sealed record ChatModel(ChatClient Client, ChatReasoningEffortLevel ReasoningEffort);

/// <summary>Tokens spent by one search, summed across parallel calls.</summary>
public sealed class TokenUsage
{
    private long _promptTokens;
    private long _completionTokens;

    public long PromptTokens => Interlocked.Read(ref _promptTokens);
    public long CompletionTokens => Interlocked.Read(ref _completionTokens);

    public void Add(ChatTokenUsage? usage)
    {
        if (usage is null) return;
        Interlocked.Add(ref _promptTokens, usage.InputTokenCount);
        Interlocked.Add(ref _completionTokens, usage.OutputTokenCount);
    }
}

/// <summary>
/// Azure OpenAI through its v1 API (/openai/v1/), which the plain OpenAI SDK speaks as is. The SDK
/// retries 429 and 5xx on its own, honouring retry-after.
/// </summary>
public sealed class AzureOpenAi
{
    private const int MaxOutputTokens = 4000;

    /// <summary>Large model: plans the search.</summary>
    public required ChatModel Chat { get; init; }

    /// <summary>Small model: verifies each candidate conversation, many calls in parallel.</summary>
    public required ChatModel Mini { get; init; }

    public required EmbeddingClient Embeddings { get; init; }
    public required int EmbeddingDimensions { get; init; }

    /// <summary>Null when AzureOpenAI:Endpoint or AzureOpenAI:ApiKey is missing.</summary>
    public static AzureOpenAi? FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection("AzureOpenAI");
        var endpoint = section["Endpoint"];
        var apiKey = section["ApiKey"];
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey)) return null;

        var credential = new ApiKeyCredential(apiKey);
        var clientOptions = new OpenAIClientOptions { Endpoint = new Uri(endpoint) };

        ChatModel CreateChatModel(string deploymentKey, string reasoningEffortKey) => new(
            new ChatClient(section[deploymentKey], credential, clientOptions),
            new ChatReasoningEffortLevel(section[reasoningEffortKey]!));

        return new AzureOpenAi
        {
            Chat = CreateChatModel("ChatDeployment", "ChatReasoningEffort"),
            Mini = CreateChatModel("MiniDeployment", "MiniReasoningEffort"),
            Embeddings = new EmbeddingClient(section["EmbeddingDeployment"], credential, clientOptions),
            EmbeddingDimensions = section.GetValue<int>("EmbeddingDimensions"),
        };
    }

    /// <summary>One call with a strict JSON schema (structured outputs), deserialized into <typeparamref name="T"/>.</summary>
    public static async Task<T> CompleteJsonAsync<T>(ChatModel model, string systemPrompt, string userPrompt,
        string schemaName, string jsonSchema, TokenUsage usage, CancellationToken cancellationToken)
    {
        var options = new ChatCompletionOptions
        {
            ReasoningEffortLevel = model.ReasoningEffort,
            MaxOutputTokenCount = MaxOutputTokens,
            ResponseFormat = ChatResponseFormat.CreateJsonSchemaFormat(schemaName, BinaryData.FromString(jsonSchema),
                jsonSchemaIsStrict: true),
        };
        ChatCompletion completion = await model.Client.CompleteChatAsync(
            [new SystemChatMessage(systemPrompt), new UserChatMessage(userPrompt)], options, cancellationToken);
        usage.Add(completion.Usage);

        var json = completion.Content.Count > 0 ? completion.Content[0].Text : null;
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException($"The model returned an empty response ({completion.FinishReason}): {completion.Refusal}");
        return JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web)!;
    }

    public async Task<float[][]> EmbedAsync(IEnumerable<string> texts, CancellationToken cancellationToken = default)
    {
        OpenAIEmbeddingCollection embeddings = await Embeddings.GenerateEmbeddingsAsync(texts,
            new EmbeddingGenerationOptions { Dimensions = EmbeddingDimensions }, cancellationToken);
        return embeddings.Select(embedding => embedding.ToFloats().ToArray()).ToArray();
    }
}
