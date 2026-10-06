using System.Globalization;
using System.Text.Json;

namespace ConversationSearch.Ingest;

public sealed record TranscriptMessage(
    string? Id,
    DateTimeOffset? CreatedOn,
    bool IsControlMessage,
    string Tags,
    string? SenderId,
    string? SenderName,
    string FromType,
    string? FromUserId,
    bool IsVirtualAgent,
    string? Content,
    string? ContentType);

/// <summary>Reads the msdyn_transcript annotation body that Dynamics 365 Contact Center stores per conversation.</summary>
public static class TranscriptParser
{
    private const int MaxDepth = 6;
    private static readonly string[] WrapperProperties = ["content", "messages", "value"];
    private static readonly string[] DateProperties = ["createdDateTime", "CreatedDateTime", "createdon", "timestamp"];
    private static readonly string[] SenderKinds = ["user", "application"];

    /// <summary>
    /// Transcripts ship in several shapes: a bare array of messages, an object (or an array of
    /// objects) whose Content property holds the array serialized as a string, or an object with a
    /// messages array. Walks the wrappers until it finds arrays that really hold messages.
    /// </summary>
    public static bool TryParse(string json, out List<TranscriptMessage> messages)
    {
        messages = [];
        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using var document = JsonDocument.Parse(json);
            return CollectMessages(document.RootElement, messages, depth: 0);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool CollectMessages(JsonElement element, List<TranscriptMessage> messages, int depth)
    {
        if (depth > MaxDepth) return false;

        return element.ValueKind switch
        {
            JsonValueKind.Array => CollectFromArray(element, messages, depth),
            JsonValueKind.Object => CollectFromWrapper(element, messages, depth),
            _ => false
        };
    }

    private static bool CollectFromArray(JsonElement array, List<TranscriptMessage> messages, int depth)
    {
        if (IsMessageArray(array))
        {
            foreach (var item in array.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object)
                    messages.Add(ReadMessage(item));
            return true;
        }

        var foundInItems = false;
        foreach (var item in array.EnumerateArray())
            foundInItems |= CollectMessages(item, messages, depth + 1);
        return foundInItems;
    }

    private static bool CollectFromWrapper(JsonElement wrapper, List<TranscriptMessage> messages, int depth)
    {
        var found = false;
        foreach (var propertyName in WrapperProperties)
        {
            if (!TryGetPropertyIgnoreCase(wrapper, propertyName, out var property)) continue;

            if (property.ValueKind == JsonValueKind.Array)
            {
                found |= CollectMessages(property, messages, depth + 1);
                continue;
            }
            if (property.ValueKind != JsonValueKind.String) continue;

            var nestedJson = property.GetString()?.TrimStart();
            if (string.IsNullOrEmpty(nestedJson) || (nestedJson[0] != '[' && nestedJson[0] != '{')) continue;
            try
            {
                using var nestedDocument = JsonDocument.Parse(nestedJson);
                found |= CollectMessages(nestedDocument.RootElement, messages, depth + 1);
            }
            catch (JsonException)
            {
                // The property was plain text, not a nested payload.
            }
        }
        return found;
    }

    /// <summary>An array holds messages when its first object carries message fields, not wrapper ones.</summary>
    private static bool IsMessageArray(JsonElement array)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return false;
            return TryGetPropertyIgnoreCase(item, "from", out _)
                || TryGetPropertyIgnoreCase(item, "isControlMessage", out _)
                || TryGetPropertyIgnoreCase(item, "createdDateTime", out _);
        }
        return true; // Empty array: recognized shape with nothing in it.
    }

    private static TranscriptMessage ReadMessage(JsonElement message)
    {
        var (senderId, senderName, fromType) = ReadSender(message);
        return new TranscriptMessage(
            Id: ReadString(message, "id"),
            CreatedOn: ReadDate(message),
            IsControlMessage: ReadBoolean(message, "isControlMessage") ?? false,
            Tags: ReadTags(message),
            SenderId: senderId,
            SenderName: senderName,
            FromType: fromType,
            FromUserId: ReadString(message, "fromUserId"),
            IsVirtualAgent: ReadBoolean(message, "isVirtualAgent") ?? false,
            Content: ReadString(message, "content"),
            ContentType: ReadString(message, "contentType"));
    }

    private static (string? Id, string? Name, string FromType) ReadSender(JsonElement message)
    {
        if (!TryGetPropertyIgnoreCase(message, "from", out var from) || from.ValueKind != JsonValueKind.Object)
            return (null, null, "");

        foreach (var senderKind in SenderKinds)
        {
            if (!TryGetPropertyIgnoreCase(from, senderKind, out var sender) || sender.ValueKind != JsonValueKind.Object) continue;
            var id = ReadString(sender, "id");
            var name = ReadString(sender, "displayName");
            if (id is not null || name is not null) return (id, name, senderKind);
        }

        // Some transcripts flatten the sender onto "from" itself.
        var flatId = ReadString(from, "id");
        var flatName = ReadString(from, "displayName") ?? ReadString(from, "name");
        return (flatId, flatName, flatId is null && flatName is null ? "" : "user");
    }

    private static string ReadTags(JsonElement message)
    {
        if (!TryGetPropertyIgnoreCase(message, "tags", out var tags)) return "";
        return tags.ValueKind switch
        {
            JsonValueKind.String => tags.GetString() ?? "",
            JsonValueKind.Array => string.Join(",", tags.EnumerateArray()
                .Where(tag => tag.ValueKind == JsonValueKind.String)
                .Select(tag => tag.GetString())),
            _ => ""
        };
    }

    private static DateTimeOffset? ReadDate(JsonElement message)
    {
        foreach (var propertyName in DateProperties)
        {
            if (TryGetPropertyIgnoreCase(message, propertyName, out var property) &&
                property.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(property.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
                    out var createdOn))
                return createdOn;
        }
        return null;
    }

    private static bool? ReadBoolean(JsonElement message, string propertyName)
    {
        if (!TryGetPropertyIgnoreCase(message, propertyName, out var property)) return null;
        return property.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(property.GetString(), out var parsed) ? parsed : null,
            _ => null
        };
    }

    private static string? ReadString(JsonElement element, string propertyName) =>
        TryGetPropertyIgnoreCase(element, propertyName, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private static bool TryGetPropertyIgnoreCase(JsonElement element, string propertyName, out JsonElement value)
    {
        if (element.TryGetProperty(propertyName, out value)) return true;
        foreach (var property in element.EnumerateObject())
        {
            if (!string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase)) continue;
            value = property.Value;
            return true;
        }
        value = default;
        return false;
    }
}
