using System.Text.Json;
using System.Text.Json.Nodes;

namespace ConversationSearch.Ingest;

/// <summary>
/// Context variables that each deployment names its own way (the bot sets them before the hand-off).
/// Each property lists candidate keys in priority order; the first one with a value wins.
/// </summary>
public sealed record ContextFieldNames(string[] Queue, string[] CustomerName, string[] ContactId, string[] TransferReason);

/// <summary>Free filters (queue, channel, locale, customer) taken from the hidden OmnichannelContextMessage payloads.</summary>
public sealed record ContextMetadata(
    string? Channel,
    string? Queue,
    string? Locale,
    string? CustomerName,
    string? CustomerPhone,
    string? ContactId,
    string? FirstMessage,
    string? Topics,
    string? TransferReason)
{
    private const string ChannelTagPrefix = "ChannelId-";
    private const string ContextMessageTag = "OmnichannelContextMessage";

    /// <summary>
    /// A conversation carries several context payloads (startConversation, setcontext, and again after
    /// every transfer). They are merged in the given order; a later non-empty value wins.
    /// </summary>
    public static ContextMetadata From(IEnumerable<TranscriptMessage> messages, ContextFieldNames fieldNames)
    {
        var mergedContext = new JsonObject();
        string? channel = null;

        foreach (var message in messages)
        {
            channel ??= ChannelFromTags(message.Tags);
            if (MessageClassifier.HasTag(message.Tags, ContextMessageTag) && !string.IsNullOrWhiteSpace(message.Content))
                MergeContextPayload(mergedContext, message.Content);
        }

        string? FirstValue(params string[] keys) =>
            keys.Select(key => ReadText(mergedContext[key])).FirstOrDefault(value => value is not null);

        string? FirstGuid(string[] keys) =>
            keys.Select(key => Guid.TryParse(ReadText(mergedContext[key]), out var guid) ? guid.ToString() : null)
                .FirstOrDefault(value => value is not null);

        return new ContextMetadata(
            Channel: channel,
            Queue: FirstValue(fieldNames.Queue),
            Locale: FirstValue("msdyn_Locale"),
            CustomerName: FirstValue(fieldNames.CustomerName),
            CustomerPhone: FirstValue("msdyn_CustomerPhoneNumber"),
            ContactId: FirstGuid(fieldNames.ContactId),
            FirstMessage: FirstValue("msdyn_WhatsAppCustomerFirstMessage"),
            Topics: FirstValue("va_Topics"),
            TransferReason: FirstValue(fieldNames.TransferReason));
    }

    /// <summary>"ChannelId-whatsapp" in the tags becomes "whatsapp".</summary>
    private static string? ChannelFromTags(string tags) =>
        tags.Split(',')
            .Select(tag => tag.Trim())
            .FirstOrDefault(tag => tag.StartsWith(ChannelTagPrefix, StringComparison.OrdinalIgnoreCase))?
            [ChannelTagPrefix.Length..]
            .ToLowerInvariant();

    private static void MergeContextPayload(JsonObject mergedContext, string content)
    {
        try
        {
            if (JsonNode.Parse(content) is not JsonObject context) return;
            foreach (var (key, value) in context)
                if (ReadText(value) is not null) mergedContext[key] = value!.DeepClone();
        }
        catch (JsonException)
        {
            // Not a context payload after all.
        }
    }

    /// <summary>Strings as they are, anything else as JSON; null or blank as null.</summary>
    private static string? ReadText(JsonNode? node)
    {
        var text = node is JsonValue value && value.TryGetValue(out string? stringValue) ? stringValue : node?.ToJsonString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
