using System;
using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace ConversationSearch.Plugins
{
    /// <summary>
    /// Copies the transcript of a closed Contact Center conversation to Azure Blob Storage, where the API reads it.
    /// Register on Create of annotation (note), post-operation, asynchronous. Unsecure configuration of the step: the
    /// container URL, for example https://contoso.blob.core.windows.net/transcripts. Authenticates with Power Platform
    /// managed identity, so there is no key or secret anywhere.
    /// </summary>
    public sealed class CopyTranscriptToBlobPlugin : IPlugin
    {
        private const string TranscriptTable = "msdyn_transcript";
        private const string ConversationLookup = "msdyn_liveworkitemidid";
        private const string StorageScope = "https://storage.azure.com/.default";
        private const string StorageApiVersion = "2023-11-03";

        // One client per sandbox worker, as the Dataverse guidance recommends; keep-alive off so connections recycle.
        private static readonly HttpClient Http = CreateHttpClient();

        private readonly string _containerUrl;

        public CopyTranscriptToBlobPlugin(string unsecureConfiguration, string secureConfiguration)
        {
            if (string.IsNullOrWhiteSpace(unsecureConfiguration))
                throw new InvalidPluginExecutionException(
                    "The step configuration is missing the container URL (https://<account>.blob.core.windows.net/transcripts).");
            _containerUrl = unsecureConfiguration.Trim();
        }

        public void Execute(IServiceProvider serviceProvider)
        {
            var context = (IPluginExecutionContext)serviceProvider.GetService(typeof(IPluginExecutionContext));
            var tracing = (ITracingService)serviceProvider.GetService(typeof(ITracingService));

            if (!(context.InputParameters.Contains("Target") && context.InputParameters["Target"] is Entity note)) return;
            if (!(note.GetAttributeValue<EntityReference>("objectid") is EntityReference transcript) ||
                transcript.LogicalName != TranscriptTable) return;

            var documentBody = note.GetAttributeValue<string>("documentbody");
            if (string.IsNullOrEmpty(documentBody))
            {
                tracing.Trace("The note for transcript {0} has no documentbody, so there is nothing to copy.", transcript.Id);
                return;
            }

            var conversationId = FindConversationId(serviceProvider, transcript);
            if (conversationId is null)
            {
                tracing.Trace("Transcript {0} is not linked to a conversation.", transcript.Id);
                return;
            }

            var blobUrl = TranscriptBlobPath.BlobUrl(_containerUrl, conversationId.Value, context.OperationCreatedOn);
            var identity = (IManagedIdentityService)serviceProvider.GetService(typeof(IManagedIdentityService));
            UploadBlob(blobUrl, Convert.FromBase64String(documentBody), identity.AcquireToken(new[] { StorageScope }));
            tracing.Trace("Transcript copied to {0}", blobUrl);
        }

        private static Guid? FindConversationId(IServiceProvider serviceProvider, EntityReference transcript)
        {
            var factory = (IOrganizationServiceFactory)serviceProvider.GetService(typeof(IOrganizationServiceFactory));
            var organizationService = factory.CreateOrganizationService(null);
            var transcriptRow = organizationService.Retrieve(transcript.LogicalName, transcript.Id, new ColumnSet(ConversationLookup));
            return transcriptRow.GetAttributeValue<EntityReference>(ConversationLookup)?.Id;
        }

        /// <summary>Put Blob with an Entra ID token. A failure throws, so the system job shows it and can be retried.</summary>
        private static void UploadBlob(string blobUrl, byte[] content, string accessToken)
        {
            using (var request = new HttpRequestMessage(HttpMethod.Put, blobUrl) { Content = new ByteArrayContent(content) })
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                request.Headers.Add("x-ms-version", StorageApiVersion);
                request.Headers.Add("x-ms-blob-type", "BlockBlob");
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

                using (var response = Http.SendAsync(request).GetAwaiter().GetResult())
                {
                    if (response.IsSuccessStatusCode) return;
                    var detail = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                    throw new InvalidPluginExecutionException(
                        $"Blob Storage returned {(int)response.StatusCode} when uploading {blobUrl}: {detail}");
                }
            }
        }

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            client.DefaultRequestHeaders.ConnectionClose = true;
            return client;
        }
    }
}
