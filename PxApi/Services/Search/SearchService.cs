using PxApi.Models.Search;

namespace PxApi.Services.Search
{
    /// <summary>Routes search requests to the lexical or semantic backend.</summary>
    public class SearchService(LexicalElasticSearchService lexical, SemanticElasticSearchService semantic) : ISearchService
    {
        /// <inheritdoc />
        public Task CheckHealthAsync(CancellationToken ct) => lexical.CheckHealthAsync(ct);

        /// <inheritdoc />
        public Task<SearchHitResponse> SearchAsync(string query, SearchTarget target, string lang, int page, int pageSize, CancellationToken ct)
            => target == SearchTarget.Semantic
                ? semantic.SearchAsync(null, query, lang, page, pageSize, ct)
                : lexical.SearchAsync(query, target, lang, page, pageSize, ct);

        /// <inheritdoc />
        public Task<SearchHitResponse> SearchDatabaseAsync(string databaseId, string query, SearchTarget target, string lang, int page, int pageSize, CancellationToken ct)
            => target == SearchTarget.Semantic
                ? semantic.SearchAsync(databaseId, query, lang, page, pageSize, ct)
                : lexical.SearchDatabaseAsync(databaseId, query, target, lang, page, pageSize, ct);
    }
}
