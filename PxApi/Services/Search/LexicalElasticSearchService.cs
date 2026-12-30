using System.Diagnostics.CodeAnalysis;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Core.Search;
using PxApi.Configuration;
using PxApi.Exceptions;
using PxApi.Models.Search;

namespace PxApi.Services.Search
{
    /// <summary>Elasticsearch-backed lexical search.</summary>
    [ExcludeFromCodeCoverage(Justification = "SDK-dependent members are tested indirectly; pure helpers are covered by unit tests.")]
    public class LexicalElasticSearchService(ElasticsearchClient client, SearchConfig searchConfig) : ISearchService
    {
        private static readonly string[] SourceFields = [ElasticSearchHelpers.FieldDatabase, "title", "note"];

        /// <inheritdoc />
        public async Task CheckHealthAsync(CancellationToken ct)
        {
            // Ping requires cluster-level monitor privileges; a size-0 search only needs index read privileges.
            string index = ElasticSearchHelpers.GetIndexName(searchConfig, AppSettings.Active.Localization.DefaultLanguage);
            SearchResponse<ElasticsearchDocument> response = await client.SearchAsync<ElasticsearchDocument>(s => s
                .Indices(index)
                .Size(0)
                .Query(q => q.MatchAll(_ => { })),
                ct);
            if (!response.IsValidResponse)
                throw new SearchUnavailableException("Search backend health check failed.");
        }

        /// <inheritdoc />
        public Task<SearchHitResponse> SearchAsync(string query, SearchTarget target, string lang, int page, int pageSize, CancellationToken ct)
            => SearchCoreAsync(null, query, target, lang, page, pageSize, ct);

        /// <inheritdoc />
        public Task<SearchHitResponse> SearchDatabaseAsync(string databaseId, string query, SearchTarget target, string lang, int page, int pageSize, CancellationToken ct)
            => SearchCoreAsync(databaseId, query, target, lang, page, pageSize, ct);

        private async Task<SearchHitResponse> SearchCoreAsync(string? databaseId, string query, SearchTarget target, string lang, int page, int pageSize, CancellationToken ct)
        {
            if (target == SearchTarget.Semantic)
                throw new ArgumentException("Semantic searches must use the semantic search service.", nameof(target));

            string[] queryFields = ElasticSearchHelpers.GetQueryFields(target);
            long offset = SearchPagination.Offset(page, pageSize);
            SearchRequestDescriptor<ElasticsearchDocument> descriptor = new();
            descriptor
                .Indices(ElasticSearchHelpers.GetIndexName(searchConfig, lang))
                .From((int)Math.Min(offset, int.MaxValue))
                .Size(pageSize)
                .Source(new SourceConfig(new SourceFilter { Includes = SourceFields }));

            if (databaseId is null)
            {
                descriptor.Query(q => q.MultiMatch(mm => mm.Query(query).Fields(queryFields)));
            }
            else
            {
                descriptor.Query(q => q.Bool(b => b
                    .Must(must => must.MultiMatch(mm => mm.Query(query).Fields(queryFields)))
                    .Filter(filter => filter.Term(t => t.Field(new Field(ElasticSearchHelpers.FieldDatabase)).Value(databaseId)))));
            }

            descriptor.Highlight(ElasticSearchHelpers.BuildHighlight(target));
            SearchResponse<ElasticsearchDocument> response = await ElasticSearchHelpers.ExecuteAsync(client, descriptor, ct);
            long totalItems = response.HitsMetadata?.Total?.Match(totalHits => totalHits?.Value ?? 0, value => value) ?? 0;
            return ElasticSearchHelpers.BuildResponse(response, ElasticSearchHelpers.MapHits(response.Hits), query, target, lang, page, pageSize, (int)totalItems);
        }
    }
}
