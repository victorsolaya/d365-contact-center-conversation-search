using System.Text.Json;
using ConversationSearch.Ingest;
using ConversationSearch.Store;

namespace ConversationSearch.Tests;

/// <summary>Real transcript shapes with made-up data: newest message first, wrapped in [{ "Content": "<array as string>" }].</summary>
public class IngestTests
{
    private static readonly string[] BotPatterns = ["Microsoft Copilot Studio"];

    private static readonly IngestOptions Options = new(
        TranscriptFolder: "unused",
        BoilerplateShare: 0.05,
        MaxChunkChars: 6000,
        ChunkChars: 4000,
        BotNameContains: BotPatterns,
        ContextFields: new ContextFieldNames(
            Queue: ["QueueName"],
            CustomerName: ["msdyn_CustomerName", "CustomerFirstName"],
            ContactId: ["msdyn_CustomerId", "ContactGuid"],
            TransferReason: ["TransferReason"]));

    private const string BotName = "Contoso WhatsApp (Microsoft Copilot Studio)";
    private const string BotId = "00000000-0000-0000-0000-00000000b07a";
    private const string AgentName = "Lucy Martin";
    private const string AgentId = "00000000-0000-0000-0000-0000000a6e47";
    private const string CustomerPhone = "447700900001";
    private const string CustomerApplicationId = "00000025-0000-0000-0000-000000000001";
    private const string ContactId = "5f2b8c1e-3d4a-4b6c-9e8f-0a1b2c3d4e5f";

    private const string Card = """{"text":"","attachments":[{"contentType":"application/vnd.microsoft.card.adaptive","content":{"type":"AdaptiveCard","body":[{"text":"Is there anything else I can help with?","type":"TextBlock"},{"actions":[{"type":"Action.Submit","title":"Yes"},{"type":"Action.Submit","title":"No"}],"type":"ActionSet"}]}}]}""";

    private static readonly object[] Messages =
    [
        new { createdDateTime = "2026-03-16T20:38:48+00:00", isControlMessage = true, content = "<deletemember/>", id = "1773693528621" },
        new { createdDateTime = "2026-03-16T20:38:29+00:00", isControlMessage = false, content = "Perfect, thanks Laura",
              from = new { user = new { displayName = AgentName, id = AgentId } },
              tags = "public", id = "1773693509293" },
        new { createdDateTime = "2026-03-16T20:38:10+00:00", isControlMessage = false, content = "Regular customer, take care",
              from = new { user = new { displayName = AgentName, id = AgentId } },
              tags = "private", id = "1773693490000" },
        new { createdDateTime = "2026-03-16T20:35:42+00:00", isControlMessage = false, content = "Transferring the conversation",
              from = new { user = new { displayName = BotName, id = BotId } },
              tags = """{"type":"Escalate","context":{}}""", id = "1773693342373" },
        new { createdDateTime = "2026-03-16T20:34:36+00:00", isControlMessage = false, content = "Here is our latest leaflet",
              from = new { user = new { displayName = BotName, id = BotId } },
              isVirtualAgent = true, id = "1773693276043" },
        new { createdDateTime = "2026-03-16T20:34:36+00:00", isControlMessage = false, content = Card,
              from = new { user = new { displayName = BotName, id = BotId } },
              isVirtualAgent = true, id = "1773693276001" },
        new { createdDateTime = "2026-03-16T20:34:00+00:00", isControlMessage = false,
              content = $$"""{"EventName":"channel/vnd.microsoft.setcontext","QueueName":"SUPPORT","ContactGuid":"{{ContactId}}","CustomerFirstName":"Laura","va_Topics":"[\"Leaflets\"]"}""",
              from = new { application = new { displayName = "__customer__", id = CustomerApplicationId } },
              tags = "ChannelId-whatsapp,OmnichannelContextMessage,Hidden", fromUserId = CustomerPhone, id = "1773693240000" },
        new { createdDateTime = "2026-03-16T20:33:55+00:00", isControlMessage = false, content = "Hello", contentType = "text",
              from = new { application = new { displayName = CustomerPhone, id = CustomerApplicationId } },
              tags = "ChannelId-whatsapp,FromCustomer", fromUserId = CustomerPhone, id = "1773693235193" },
        new { createdDateTime = "2026-03-16T20:33:55+00:00", isControlMessage = false,
              content = $$"""{"EventName":"startConversation","msdyn_Locale":"en-US","msdyn_CustomerPhoneNumber":"{{CustomerPhone}}","QueueName":""}""",
              from = new { application = new { displayName = "__customer__", id = CustomerApplicationId } },
              tags = "ChannelId-whatsapp,OmnichannelContextMessage,Hidden", fromUserId = CustomerPhone, id = "1773693235063" },
    ];

    private static readonly string Transcript =
        JsonSerializer.Serialize(new[] { new { Content = JsonSerializer.Serialize(Messages), Type = 0, annotationid = "x" } });

    private static List<TranscriptMessage> Parse()
    {
        Assert.True(TranscriptParser.TryParse(Transcript, out var messages));
        return messages;
    }

    [Fact]
    public void Parser_unwraps_the_content_string_and_keeps_the_text()
    {
        var messages = Parse();

        Assert.Equal(9, messages.Count);
        var greeting = messages.Single(message => message.Content == "Hello");
        Assert.Equal("1773693235193", greeting.Id);
        Assert.Equal("text", greeting.ContentType);
        Assert.Equal(CustomerPhone, greeting.FromUserId);
        Assert.Equal("application", greeting.FromType);
        Assert.True(messages.Single(message => message.Content == "Here is our latest leaflet").IsVirtualAgent);
    }

    [Fact]
    public void Parser_rejects_unknown_shapes()
    {
        Assert.False(TranscriptParser.TryParse("""{ "foo": 1 }""", out _));
        Assert.False(TranscriptParser.TryParse("not json", out _));
    }

    [Theory]
    [InlineData("", "Contoso (Microsoft Copilot Studio)", "user", null, false, SenderKind.Bot)]
    [InlineData("", "Another bot", "user", null, true, SenderKind.Bot)]
    [InlineData("", CustomerPhone, "application", CustomerPhone, false, SenderKind.Customer)]
    [InlineData("", "__customer__", "user", null, false, SenderKind.Customer)]
    [InlineData("", AgentName, "user", null, false, SenderKind.Agent)]
    [InlineData("private", AgentName, "user", null, false, SenderKind.Internal)]
    [InlineData("system,transfertoqueueinitiated", "__customer__", "user", null, false, SenderKind.System)]
    [InlineData("ChannelId-whatsapp,OmnichannelContextMessage,Hidden", "__customer__", "application", null, false, SenderKind.Hidden)]
    [InlineData("{\"type\":\"EndConversation\"}", "Contoso (Microsoft Copilot Studio)", "user", null, true, SenderKind.Event)]
    public void Classifier_without_systemuser(string tags, string senderName, string fromType, string? fromUserId,
        bool isVirtualAgent, SenderKind expected)
    {
        var message = new TranscriptMessage("1", DateTimeOffset.UtcNow, false, tags, "some-id", senderName, fromType,
            fromUserId, isVirtualAgent, "x", "text");

        Assert.Equal(expected, MessageClassifier.Classify(message, BotPatterns));
    }

    [Fact]
    public void Build_orders_messages_and_keeps_only_what_people_read()
    {
        var (conversation, messages) = Ingester.BuildConversation("c1", Parse(), Options, "folder")!.Value;

        Assert.Equal(new[] { Party.Customer, Party.Bot, Party.Bot, Party.Internal, Party.Agent }, messages.Select(message => message.Party));
        Assert.Equal(new[] { 0, 1, 2, 3, 4 }, messages.Select(message => message.Seq));
        Assert.Equal("Hello", messages[0].Text);
        Assert.Equal("Is there anything else I can help with? | Yes | No", messages[1].Text); // same second, lower id first
        Assert.Equal("Here is our latest leaflet", messages[2].Text);

        Assert.Equal("2026-03-16T20:33:55Z", conversation.StartedAt);
        Assert.Equal("2026-03-16T20:38:29Z", conversation.EndedAt);
        Assert.Equal(4, conversation.MessageCount);
        Assert.True(conversation.HasAgent);
        Assert.Equal(AgentName, conversation.AgentNames);
    }

    [Fact]
    public void Context_is_merged_and_later_non_empty_values_win()
    {
        var ordered = Parse().OrderBy(message => message.CreatedOn).ThenBy(message => long.Parse(message.Id!)).ToList();

        var context = ContextMetadata.From(ordered, Options.ContextFields);

        Assert.Equal("whatsapp", context.Channel);
        Assert.Equal("SUPPORT", context.Queue);            // blank in startConversation, set later
        Assert.Equal("en-US", context.Locale);             // only in the first payload
        Assert.Equal(CustomerPhone, context.CustomerPhone);
        Assert.Equal("Laura", context.CustomerName);       // second candidate key
        Assert.Equal(ContactId, context.ContactId);        // second candidate key
        Assert.Equal("[\"Leaflets\"]", context.Topics);
        Assert.Null(context.TransferReason);
    }

    [Fact]
    public void Anonymous_contact_is_not_an_id()
    {
        var hidden = new TranscriptMessage("1", DateTimeOffset.UtcNow, false, "OmnichannelContextMessage,Hidden", "x", "__customer__",
            "application", null, false, """{"ContactGuid":"anonymous"}""", "text");

        Assert.Null(ContextMetadata.From([hidden], Options.ContextFields).ContactId);
    }

    [Theory]
    [InlineData("""{"attachments":[{"contentType":"application/vnd.microsoft.card.adaptive","content":{"type":"AdaptiveCard","actions":[{"type":"Action.Submit","title":"Send"}],"body":[{"text":"Choose a language:","type":"TextBlock"},{"choices":[{"title":"English","value":"en"},{"title":"Welsh","value":"cy"}],"type":"Input.ChoiceSet"}]}}]}""",
        "Send | Choose a language: | English | Welsh")]
    [InlineData("Do you have crustless sliced bread?", "Do you have crustless sliced bread?")]
    [InlineData("""{"EventName":"startConversation"}""", """{"EventName":"startConversation"}""")]
    [InlineData("""{"attachments":[{"contentType":"application/vnd.microsoft.card.adaptive" broken""", """{"attachments":[{"contentType":"application/vnd.microsoft.card.adaptive" broken""")]
    public void Card_text(string content, string expected) => Assert.Equal(expected, AdaptiveCardText.ToText(content));

    [Fact]
    public void Normalize_drops_case_emojis_and_extra_spaces()
    {
        Assert.Equal("hello! welcome to customer service.",
            Boilerplate.Normalize("  Hello! 👋Welcome   to customer\nService. 👍🏽 "));
        Assert.Equal("1products/services", Boilerplate.Normalize("1️⃣Products/Services🥑"));
        Assert.Equal(Boilerplate.Normalize("Martha, *so we can help you better*, tell us"),
            Boilerplate.Normalize("Laura, *so we can help you better*, tell us"));
    }

    [Fact]
    public void Templates_are_texts_seen_in_enough_conversations()
    {
        var botMessages = new[]
        {
            ("c1", "Hello! 👋 Welcome"), ("c2", "hello!   welcome"), ("c3", "Hello! Welcome 😊"),
            ("c1", "Your order 123 leaves tomorrow"), ("c1", "Hello! Welcome"), // same conversation twice counts once
        };

        Assert.Equal(new[] { "hello! welcome" }, Boilerplate.FindTemplates(botMessages, conversationCount: 10, share: 0.3));
        Assert.Empty(Boilerplate.FindTemplates(botMessages, conversationCount: 10, share: 0.4));
        // Small corpus: a text seen in one conversation only is never a template.
        Assert.Equal(new[] { "hello! welcome" }, Boilerplate.FindTemplates(botMessages, conversationCount: 3, share: 0.05));
    }
}
