namespace PxApi.Configuration
{
    /// <summary>
    /// Configuration for Elasticsearch search backend.
    /// </summary>
    public class SearchConfig(IConfigurationSection configuration)
    {
        /// <summary>
        /// Elastic Cloud deployment identifier.
        /// </summary>
        public string CloudId { get; } = configuration.GetValue<string>(nameof(CloudId)) ?? string.Empty;

        /// <summary>
        /// Elasticsearch endpoint URL, used for deployments such as Elastic Cloud Serverless.
        /// </summary>
        public string EndpointUrl { get; } = configuration.GetValue<string>(nameof(EndpointUrl)) ?? string.Empty;

        /// <summary>
        /// API key for authenticating with the Elasticsearch cluster.
        /// This value is sourced from the <c>SEARCH_API_KEY</c> environment variable and is not read from the provided configuration section.
        /// </summary>
        public string ApiKey { get; } = Environment.GetEnvironmentVariable("SEARCH_API_KEY") ?? string.Empty;

        /// <summary>
        /// Index name prefix. The language code is appended as a suffix (e.g. <c>my-index-fi</c>).
        /// </summary>
        public string IndexPrefix { get; } = configuration.GetValue<string>(nameof(IndexPrefix)) ?? string.Empty;

        /// <summary>
        /// Optional HTTP proxy address for connecting to the Elasticsearch cluster (e.g. <c>http://proxy.example.com:8080</c>).
        /// When omitted or empty, no proxy is used.
        /// </summary>
        public string? ProxyAddress { get; } = configuration.GetValue<string>(nameof(ProxyAddress));

        /// <summary>Whether semantic search is enabled on the existing language indices.</summary>
        public bool SemanticEnabled { get; } = configuration.GetValue<bool>(nameof(SemanticEnabled));

        /// <summary>Maximum number of semantic neighbors.</summary>
        public int K { get; } = configuration.GetSection("Semantic").GetValue<int?>(nameof(K)) ?? 200;

        /// <summary>Semantic approximate nearest-neighbor candidate count.</summary>
        public int NumCandidates { get; } = configuration.GetSection("Semantic").GetValue<int?>(nameof(NumCandidates)) ?? 400;

        /// <summary>Optional minimum raw vector similarity.</summary>
        public double? Similarity { get; } = configuration.GetSection("Semantic").GetValue<double?>(nameof(Similarity));

        /// <summary>Maximum pageable semantic results.</summary>
        public int MaximumPageableResults { get; } = configuration.GetSection("Semantic").GetValue<int?>(nameof(MaximumPageableResults)) ?? 200;

        /// <summary>Elasticsearch total-hit tracking limit for semantic searches.</summary>
        public int TrackTotalHits { get; } = configuration.GetSection("Semantic").GetValue<int?>(nameof(TrackTotalHits)) ?? 200;

        /// <summary>Validate semantic settings without contacting Elasticsearch.</summary>
        public void Validate()
        {
            foreach (string key in new[] { nameof(K), nameof(NumCandidates), nameof(Similarity), nameof(MaximumPageableResults), nameof(TrackTotalHits) })
            {
                if (configuration.GetSection(key).Value is not null)
                    throw new InvalidOperationException($"Move Search:{key} to Search:Semantic:{key}.");
            }

            if (K < 1 || NumCandidates < K || NumCandidates > 10000 ||
                MaximumPageableResults < 1 || MaximumPageableResults > K ||
                TrackTotalHits < 1 || Similarity is < -1 or > 1 || double.IsNaN(Similarity ?? 0))
            {
                throw new InvalidOperationException("Invalid semantic search configuration: require 1 <= MaximumPageableResults <= K <= NumCandidates <= 10000, a positive TrackTotalHits, and cosine Similarity between -1 and 1.");
            }
        }
    }
}
