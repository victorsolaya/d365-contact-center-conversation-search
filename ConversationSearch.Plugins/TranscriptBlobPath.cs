using System;
using System.Globalization;

namespace ConversationSearch.Plugins
{
    /// <summary>
    /// The blob layout the API reads: {container}/{yyyy}/{MM}/{conversationId}.json, where the month is the one the
    /// conversation closed in. Shared with the tests, which check that the API's poller understands it.
    /// </summary>
    public static class TranscriptBlobPath
    {
        public static string BlobUrl(string containerUrl, Guid conversationId, DateTime closedOnUtc) =>
            $"{containerUrl.TrimEnd('/')}/{closedOnUtc.ToString("yyyy'/'MM", CultureInfo.InvariantCulture)}/{conversationId:D}.json";
    }
}
