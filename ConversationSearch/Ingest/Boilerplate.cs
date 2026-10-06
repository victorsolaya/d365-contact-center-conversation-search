using System.Globalization;
using System.Text;

namespace ConversationSearch.Ingest;

/// <summary>Bot templates ("Welcome to our customer service...") drown the embedding, so they are marked and left out of the index.</summary>
public static class Boilerplate
{
    /// <summary>A text seen in a single conversation is never a template, however small the corpus.</summary>
    private const int MinimumConversations = 2;

    /// <summary>
    /// Lowercase, emojis out, whitespace collapsed, and a leading vocative dropped so that
    /// "Martha, so we can help you better..." and "Laura, so we can help you better..." match.
    /// </summary>
    public static string Normalize(string text)
    {
        var normalized = LowercaseWithoutEmojis(text);
        var commaIndex = normalized.IndexOf(", ", StringComparison.Ordinal);
        var startsWithName = commaIndex > 0 && normalized[..commaIndex].All(char.IsLetter);
        return startsWithName ? normalized[(commaIndex + 2)..] : normalized;
    }

    /// <summary>Normalized bot texts that show up in at least <paramref name="share"/> of all conversations.</summary>
    public static HashSet<string> FindTemplates(IEnumerable<(string ConversationId, string Text)> botMessages,
        int conversationCount, double share)
    {
        var conversationsByText = new Dictionary<string, HashSet<string>>();
        foreach (var (conversationId, text) in botMessages)
        {
            var normalizedText = Normalize(text);
            if (!conversationsByText.TryGetValue(normalizedText, out var conversationIds))
                conversationsByText[normalizedText] = conversationIds = [];
            conversationIds.Add(conversationId);
        }

        var minimumConversations = Math.Max(MinimumConversations, conversationCount * share);
        return conversationsByText
            .Where(entry => entry.Value.Count >= minimumConversations)
            .Select(entry => entry.Key)
            .ToHashSet();
    }

    private static string LowercaseWithoutEmojis(string text)
    {
        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsEmojiLike(rune)) continue;
            if (Rune.IsWhiteSpace(rune))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }
            if (pendingSpace) builder.Append(' ');
            pendingSpace = false;
            builder.Append(Rune.ToLowerInvariant(rune));
        }
        return builder.ToString();
    }

    // Emoji, skin tones, keycaps (1️⃣), variation selectors and zero-width joiners.
    private static bool IsEmojiLike(Rune rune) =>
        rune.Value is 0xFE0E or 0xFE0F ||
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.OtherSymbol or UnicodeCategory.ModifierSymbol
            or UnicodeCategory.EnclosingMark or UnicodeCategory.Format;
}
