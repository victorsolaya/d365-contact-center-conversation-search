using System.Globalization;
using System.Text.RegularExpressions;
using ConversationSearch.Ai;
using ConversationSearch.Ingest;
using ConversationSearch.Store;

namespace ConversationSearch.Search;

public sealed record Evidence(int Seq, string Quote);

public sealed record Verdict(bool Relevant, double Confidence, Evidence[] Evidence, string Reason);

/// <summary>Verifier agent: reads one whole conversation and decides, with citations, whether it meets the criteria.</summary>
public static partial class Verifier
{
    private const int MaxQuoteLength = 300;

    private const string VerdictJsonSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["relevant", "confidence", "evidence", "reason"],
          "properties": {
            "relevant": { "type": "boolean" },
            "confidence": { "type": "number" },
            "evidence": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["seq", "quote"],
                "properties": { "seq": { "type": "integer" }, "quote": { "type": "string" } }
              }
            },
            "reason": { "type": "string" }
          }
        }
        """;

    /// <summary>
    /// The whole visible transcript without templates goes in.
    /// Known limit: no trimming around the best chunks, so very long conversations cost more. Upgrade path: send
    /// only the windows around the best chunks when transcripts pass ~10k tokens.
    /// </summary>
    public static async Task<Verdict> VerifyAsync(AzureOpenAi azureOpenAi, string businessContext, string question,
        string criteria, IReadOnlyList<Message> messages, TokenUsage usage, CancellationToken cancellationToken)
    {
        var visibleMessages = messages
            .Where(message => message.Party != Party.Internal && !message.IsBoilerplate && message.Text.Length > 0)
            .ToList();
        if (visibleMessages.Count == 0) return new Verdict(false, 0, [], "The conversation has no messages to read.");

        var transcript = string.Join('\n', visibleMessages.Select(message =>
            $"[{message.Seq}] {Chunker.FormatLine(message.Party, message.SenderName, message.Text)}"));
        var verdict = await AzureOpenAi.CompleteJsonAsync<Verdict>(
            azureOpenAi.Mini,
            BuildSystemPrompt(businessContext),
            $"Question: {question}\nRule: {criteria}\n\nConversation:\n{transcript}",
            "verdict",
            VerdictJsonSchema,
            usage,
            cancellationToken);
        return KeepOnlyRealCitations(verdict, visibleMessages);
    }

    /// <summary>
    /// Grounding guardrail: the seq has to be one of the messages shown, and a quote that is not in that
    /// message (the model paraphrased) is replaced by the message itself.
    /// </summary>
    public static Verdict KeepOnlyRealCitations(Verdict verdict, IReadOnlyList<Message> messages)
    {
        var messagesBySeq = messages.ToDictionary(message => message.Seq);
        var evidence = verdict.Evidence
            .Where(citation => messagesBySeq.ContainsKey(citation.Seq))
            .DistinctBy(citation => citation.Seq)
            .Select(citation => GroundCitation(citation, messagesBySeq[citation.Seq].Text))
            .DistinctBy(citation => citation.Quote) // Customers often send the same message twice.
            .ToArray();
        return verdict with { Confidence = Math.Clamp(verdict.Confidence, 0, 1), Evidence = evidence };
    }

    private static Evidence GroundCitation(Evidence citation, string messageText)
    {
        var quote = citation.Quote.Trim().Trim('"', '«', '»', '“', '”');
        if (quote.Length > 0 && ContainsIgnoringCaseAndAccents(messageText, quote)) return citation with { Quote = quote };

        var wholeMessage = messageText.Length <= MaxQuoteLength ? messageText : messageText[..MaxQuoteLength] + "...";
        return citation with { Quote = wholeMessage };
    }

    private static bool ContainsIgnoringCaseAndAccents(string text, string quote) =>
        CultureInfo.InvariantCulture.CompareInfo.IndexOf(
            WhitespaceRuns().Replace(text, " "),
            WhitespaceRuns().Replace(quote, " "),
            CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    private static string BuildSystemPrompt(string businessContext) => $"""
        You check results for a search over the customer service conversations of {businessContext}. You get a
        question, a rule and one conversation; each message starts with its number in square brackets. Decide
        whether the conversation meets the rule.

        Be strict: it has to actually appear in the conversation, being plausible is not enough. The bot offering a
        menu or a list of options does not mean the topic was discussed, unless the customer picks it or asks
        about it.

        - relevant: true only if the conversation meets the rule.
        - confidence: from 0 to 1.
        - evidence: if it is relevant, 1 to 3 messages that prove it. seq is the message number and quote is a
          fragment copied word for word from that message (200 characters at most). If it is not relevant, [].
        - reason: one sentence in English explaining the decision.
        """;

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRuns();
}
