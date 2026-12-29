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

        /// <summary>Semantic index aliases, keyed by language and database.</summary>
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> SemanticIndices { get; } = ReadSemanticIndices(configuration);

        /// <summary>Maximum number of semantic neighbors.</summary>
        public int K { get; } = configuration.GetValue<int?>(nameof(K)) ?? 200;

        /// <summary>Semantic approximate nearest-neighbor candidate count.</summary>
        public int NumCandidates { get; } = configuration.GetValue<int?>(nameof(NumCandidates)) ?? 400;

        /// <summary>Optional minimum raw vector similarity.</summary>
        public double? Similarity { get; } = configuration.GetValue<double?>(nameof(Similarity));

        /// <summary>Maximum pageable semantic results.</summary>
        public int MaximumPageableResults { get; } = configuration.GetValue<int?>(nameof(MaximumPageableResults)) ?? 200;

        /// <summary>Elasticsearch total-hit tracking limit for semantic searches.</summary>
        public int TrackTotalHits { get; } = configuration.GetValue<int?>(nameof(TrackTotalHits)) ?? 200;

        /// <summary>Validate semantic settings without contacting Elasticsearch.</summary>
        public void Validate()
        {
            if (K < 1 || NumCandidates < K || NumCandidates > 10000 ||
                MaximumPageableResults < 1 || MaximumPageableResults > K ||
                TrackTotalHits < 1 || Similarity is < -1 or > 1 || double.IsNaN(Similarity ?? 0))
            {
                throw new InvalidOperationException("Invalid semantic search configuration: require 1 <= MaximumPageableResults <= K <= NumCandidates <= 10000, a positive TrackTotalHits, and cosine Similarity between -1 and 1.");
            }
        }

        private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> ReadSemanticIndices(IConfigurationSection configuration)
        {
            Dictionary<string, IReadOnlyDictionary<string, string>> indices = new(StringComparer.OrdinalIgnoreCase);
            foreach (IConfigurationSection language in configuration.GetSection(nameof(SemanticIndices)).GetChildren())
            {
                Dictionary<string, string> databases = new(StringComparer.OrdinalIgnoreCase);
                foreach (IConfigurationSection database in language.GetChildren())
                {
                    string? index = database.Value;
                    if (string.IsNullOrWhiteSpace(index) || index.Any(c => char.IsWhiteSpace(c) || c is ',' or '*' or '?'))
                        throw new InvalidOperationException("Each Search:SemanticIndices entry must name one index or alias.");
                    databases.Add(database.Key, index);
                }
                if (databases.Count == 0)
                    throw new InvalidOperationException("Each configured semantic language must contain at least one database index.");
                indices.Add(language.Key, databases);
            }
            return indices;
        }
    }
}
