using System.Text.Json;
using System.Text.Json.Nodes;

namespace ConversationSearch.Ingest;

public static class AdaptiveCardText
{
    private const string AdaptiveCardContentType = "application/vnd.microsoft.card.adaptive";

    /// <summary>
    /// Bot cards arrive as the serialized activity, {"text":"","attachments":[{"contentType":
    /// "application/vnd.microsoft.card.adaptive","content":{...}}]}: keep only what the customer read
    /// (every "text" and "title", in document order). Anything else comes back untouched.
    /// </summary>
    public static string ToText(string content)
    {
        if (!content.TrimStart().StartsWith('{') || !content.Contains(AdaptiveCardContentType, StringComparison.Ordinal))
            return content;

        try
        {
            var texts = new List<string>();
            CollectTexts(JsonNode.Parse(content), texts);
            return string.Join(" | ", texts);
        }
        catch (JsonException)
        {
            return content;
        }
    }

    private static void CollectTexts(JsonNode? node, List<string> texts)
    {
        if (node is JsonArray array)
            foreach (var item in array) CollectTexts(item, texts);

        if (node is not JsonObject jsonObject) return;
        foreach (var (key, value) in jsonObject)
        {
            if (key is "text" or "title" && value is JsonValue jsonValue && jsonValue.TryGetValue(out string? text))
            {
                if (!string.IsNullOrWhiteSpace(text)) texts.Add(text.Trim());
            }
            else CollectTexts(value, texts);
        }
    }
}
