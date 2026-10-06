namespace ConversationSearch.Ingest;

public enum SenderKind
{
    Bot,        // Copilot Studio agent
    Agent,      // human representative
    Customer,   // end user on WhatsApp, web chat, etc.
    Internal,   // private note between agents
    Control,    // join/leave and other control messages
    System,     // system-tagged messages
    Hidden,     // Omnichannel context payloads, never shown to anyone
    Event,      // Copilot Studio event tags such as EndConversation or Escalate
    NoSender
}

/// <summary>
/// Tells who wrote each transcript message. Without the systemuser catalog, bot and customer are told
/// apart by what the transcript itself carries and everyone else is a human agent.
/// </summary>
public static class MessageClassifier
{
    public static SenderKind Classify(TranscriptMessage message, IReadOnlyCollection<string> botNamePatterns)
    {
        var senderName = message.SenderName ?? "";

        if (message.IsControlMessage) return SenderKind.Control;
        if (IsEventTag(message.Tags)) return SenderKind.Event;
        if (HasTag(message.Tags, "system")) return SenderKind.System;
        if (HasTag(message.Tags, "hidden")) return SenderKind.Hidden;
        if (string.IsNullOrWhiteSpace(message.SenderId) && senderName.Length == 0) return SenderKind.NoSender;
        if (HasTag(message.Tags, "private")) return SenderKind.Internal;

        var nameMatchesBot = botNamePatterns.Any(pattern => senderName.Contains(pattern, StringComparison.OrdinalIgnoreCase));
        if (message.IsVirtualAgent || nameMatchesBot) return SenderKind.Bot;

        // WhatsApp customers come as "application" with their phone as name, or as "__customer__".
        var userIdIsPhoneNumber = message.FromUserId is { Length: > 0 } userId && userId.All(char.IsAsciiDigit);
        if (senderName == "__customer__" || message.FromType == "application" || userIdIsPhoneNumber)
            return SenderKind.Customer;

        return SenderKind.Agent;
    }

    public static bool HasTag(string tags, string tag) =>
        !string.IsNullOrEmpty(tags) &&
        tags.Split(',').Any(candidate => string.Equals(candidate.Trim(), tag, StringComparison.OrdinalIgnoreCase));

    /// <summary>Copilot Studio ships event payloads as a JSON object in "tags": they are signals, not messages.</summary>
    private static bool IsEventTag(string tags) => tags.TrimStart().StartsWith('{');
}
