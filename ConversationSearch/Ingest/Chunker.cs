using ConversationSearch.Store;

namespace ConversationSearch.Ingest;

public static class Chunker
{
    /// <summary>One transcript line as the index and the verifier read it.</summary>
    public static string FormatLine(string party, string? senderName, string text) => party switch
    {
        Party.Customer => $"Customer: {text}",
        Party.Agent => string.IsNullOrWhiteSpace(senderName) ? $"Agent: {text}" : $"Agent ({senderName}): {text}",
        Party.Bot => $"Bot: {text}",
        _ => $"Internal note: {text}"
    };

    /// <summary>
    /// A conversation is one chunk unless it passes <paramref name="maxChars"/>; then it becomes windows
    /// of about <paramref name="chunkChars"/> that repeat the last <paramref name="overlapMessages"/> messages
    /// of the previous window. A single longer message is a window on its own, never cut.
    /// </summary>
    public static List<ChunkRow> Split(string conversationId, IReadOnlyList<(int Seq, string Line)> lines,
        int maxChars, int chunkChars, int overlapMessages = 2)
    {
        if (lines.Count == 0) return [];
        if (lines.Sum(line => line.Line.Length + 1) <= maxChars) return [Window(0, lines.Count)];

        var chunks = new List<ChunkRow>();
        var windowStart = 0;
        while (true)
        {
            var windowEnd = windowStart;
            var windowSize = 0;
            while (windowEnd < lines.Count &&
                   (windowEnd == windowStart || windowSize + lines[windowEnd].Line.Length + 1 <= chunkChars))
                windowSize += lines[windowEnd++].Line.Length + 1;

            chunks.Add(Window(windowStart, windowEnd));
            if (windowEnd == lines.Count) return chunks;
            windowStart = Math.Max(windowStart + 1, windowEnd - overlapMessages);
        }

        ChunkRow Window(int fromIndex, int toIndex) => new(
            conversationId,
            lines[fromIndex].Seq,
            lines[toIndex - 1].Seq,
            string.Join('\n', lines.Skip(fromIndex).Take(toIndex - fromIndex).Select(line => line.Line)));
    }
}
