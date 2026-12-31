using System.Diagnostics.CodeAnalysis;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Core.Search;
using Elastic.Clients.Elasticsearch.QueryDsl;
using PxApi.Caching;
using PxApi.Configuration;
using PxApi.Exceptions;
using PxApi.Models;
using PxApi.Models.Search;

namespace PxApi.Services.Search
{
    /// <summary>Elasticsearch-backed semantic search with PxApi table validation.</summary>
    [ExcludeFromCodeCoverage(Justification = "SDK-dependent members are tested indirectly.")]
    public class SemanticElasticSearchService(
        ElasticsearchClient client,
        SearchConfig searchConfig,
        ICachedDataSource cachedDataSource,
        ILogger<SemanticElasticSearchService> logger)
    {
        private static readonly string[] SourceFields = [ElasticSearchHelpers.FieldDatabase];

        /// <summary>Searches configured databases or one selected database.</summary>
        public async Task<SearchHitResponse> SearchAsync(string? databaseId, string query, string lang, int page, int pageSize, CancellationToken ct)
        {
            if (!searchConfig.SemanticEnabled)
                throw new SemanticSearchDisabledException();
            if (SearchPagination.Offset(page, pageSize) >= searchConfig.MaximumPageableResults)
                throw new ArgumentOutOfRangeException(nameof(page), $"Semantic search supports paging through the first {searchConfig.MaximumPageableResults} results.");

            string[] databases = databaseId is null
                ? [.. cachedDataSource.GetAllDataBaseReferences().Select(db => db.Id)]
                : [databaseId];
            if (databases.Length == 0)
                throw new SearchUnavailableException("Semantic search requires at least one configured database.");

            SearchRequestDescriptor<ElasticsearchDocument> descriptor = new();
            descriptor
                .Indices(ElasticSearchHelpers.GetIndexName(searchConfig, lang))
                .From(0)
                .Size(searchConfig.MaximumPageableResults)
                .Source(new SourceConfig(new SourceFilter { Includes = SourceFields }))
                .AllowPartialSearchResults(false)
                .TrackTotalHits(new TrackHits(searchConfig.TrackTotalHits))
                .Query(new Query
                {
                    Knn = new KnnQuery
                    {
                        Field = new Field("semantic_content"),
                        K = searchConfig.K,
                        NumCandidates = searchConfig.NumCandidates,
                        Similarity = (float?)searchConfig.Similarity,
                        QueryVectorBuilder = new QueryVectorBuilder { TextEmbedding = new TextEmbedding { ModelText = query } },
                        Filter = [new Query
                        {
                            Bool = new BoolQuery
                            {
                                Should = [.. databases.Select(db => new Query
                                {
                                    Term = new TermQuery { Field = new Field(ElasticSearchHelpers.FieldDatabase), Value = db }
                                })]
                            }
                        }]
                    }
                })
                .Highlight(ElasticSearchHelpers.BuildHighlight(SearchTarget.Semantic));

            SearchResponse<ElasticsearchDocument> response = await ElasticSearchHelpers.ExecuteAsync(client, descriptor, ct);
            if (response.TimedOut || response.TerminatedEarly == true ||
                response.Shards is null || response.Shards.Failed != 0 ||
                response.Shards.Successful != response.Shards.Total || response.HitsMetadata is null)
                throw new SearchUnavailableException("Search backend returned incomplete results.");

            List<SearchHit> results = ElasticSearchHelpers.MapHits(response.Hits);
            if (results.Count != response.Hits.Count)
                throw new SearchUnavailableException("Search backend returned an invalid hit.");

            List<SearchHit> canonical = [];
            HashSet<(string Database, string Table)> seen = [];
            int missingTables = 0;
            foreach (SearchHit hit in results)
            {
                DataBaseRef db = cachedDataSource.GetDataBaseReference(hit.Database.Id)
                    ?? throw new SearchUnavailableException("Search backend returned a hit with an unknown database.");
                PxFileRef? file = await cachedDataSource.GetFileReferenceCachedAsync(hit.TableId, db, ct);
                if (file is not PxFileRef resolvedFile)
                {
                    missingTables++;
                    continue;
                }
                if (seen.Add((db.Id, resolvedFile.Id)))
                    canonical.Add(hit);
            }
            if (missingTables > 0)
                logger.LogWarning("Skipped {MissingTableCount} semantic search hits referencing missing tables.", missingTables);

            long offset = SearchPagination.Offset(page, pageSize);
            results = offset >= canonical.Count ? [] : canonical.Skip((int)offset).Take(pageSize).ToList();
            return ElasticSearchHelpers.BuildResponse(response, results, query, SearchTarget.Semantic, lang, page, pageSize, canonical.Count);
        }
    }
}
