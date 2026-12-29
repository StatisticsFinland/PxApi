using System.Diagnostics.CodeAnalysis;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Core.Search;
using Elastic.Clients.Elasticsearch.QueryDsl;
using PxApi.Configuration;
using PxApi.Caching;
using PxApi.Exceptions;
using PxApi.Models;
using PxApi.Models.Search;
using PxApi.Utilities;
using MatchType = PxApi.Models.Search.MatchType;

namespace PxApi.Services.Search
{
    /// <summary>
    /// Represents an Elasticsearch field with an optional boost weight for query-time relevance tuning.
    /// </summary>
    /// <param name="Name">The Elasticsearch field name.</param>
    /// <param name="Boost">Optional boost multiplier. When null, no boost is applied.</param>
    internal record BoostedField(string Name, int? Boost = null)
    {
        /// <summary>
        /// Returns the field name with boost notation (e.g. "title^3") if a boost is set, otherwise just the field name.
        /// </summary>
        public string ToQueryField() => Boost.HasValue ? $"{Name}^{Boost.Value}" : Name;
    }

    /// <summary>
    /// Elasticsearch-backed implementation of <see cref="ISearchService"/>.
    /// Translates <see cref="SearchTarget"/> into lexical or semantic Elasticsearch
    /// queries and maps hits back to raw search hits for controller-level enrichment.
    /// </summary>
    [ExcludeFromCodeCoverage(Justification = "SDK-dependent members are tested indirectly; pure helpers are covered by unit tests.")]
    public class ElasticSearchService(ElasticsearchClient client, SearchConfig searchConfig, ICachedDataSource cachedDataSource) : ISearchService
    {
        private const string FieldTitle = "title";
        private const string FieldSource = "source";
        private const string FieldNote = "note";
        private const string FieldContentVariable = "content_variable";
        private const string FieldUsedFor = "used_for";
        private const string FieldClassificatoryVariableNames = "classificatory_variable_names";
        private const string FieldClassificatoryVariableValues = "classificatory_variable_values";
        private const string FieldGeoVariableValues = "geo_variable_values";
        private const string FieldDatabase = "database";
        private const string FieldSemanticContent = "semantic_content";

        private static readonly BoostedField[] ContentBoostedFields =
        [
            new(FieldTitle),
            new(FieldSource),
            new(FieldNote),
            new(FieldContentVariable, Boost: 2),
            new(FieldUsedFor, Boost: 10)
        ];

        private static readonly BoostedField[] DimensionBoostedFields = [new(FieldClassificatoryVariableNames)];
        private static readonly BoostedField[] ValueBoostedFields = [new(FieldClassificatoryVariableValues)];
        private static readonly BoostedField[] GeoBoostedFields = [new(FieldGeoVariableValues)];
        private static readonly BoostedField[] AllBoostedFields = [.. ContentBoostedFields, .. DimensionBoostedFields, .. ValueBoostedFields, .. GeoBoostedFields];

        private static readonly string[] SourceFields = [FieldDatabase, FieldTitle, FieldNote];



        /// <inheritdoc />
        public async Task CheckHealthAsync(CancellationToken ct)
        {
            // A zero-result search is used instead of client.PingAsync() because Ping
            // hits the cluster-level endpoint which requires monitor privileges that
            // the search API key does not have (returns 403). A size-0 match_all query
            // only needs the read/search index privilege the key already has.
            string index = GetIndexName(AppSettings.Active.Localization.DefaultLanguage);
            SearchResponse<ElasticsearchDocument> response = await client.SearchAsync<ElasticsearchDocument>(s => s
                .Indices(index)
                .Size(0)
                .Query(q => q.MatchAll(_ => { })),
                ct);
            if (!response.IsValidResponse)
            {
                throw new SearchUnavailableException("Search backend health check failed.");
            }
        }

        /// <inheritdoc />
        public async Task<SearchHitResponse> SearchAsync(
            string query,
            SearchTarget target,
            string lang,
            int page,
            int pageSize,
            CancellationToken ct)
        {
            return await SearchCoreAsync(null, query, target, lang, page, pageSize, ct);
        }

        /// <inheritdoc />
        public async Task<SearchHitResponse> SearchDatabaseAsync(
            string databaseId,
            string query,
            SearchTarget target,
            string lang,
            int page,
            int pageSize,
            CancellationToken ct)
        {
            return await SearchCoreAsync(databaseId, query, target, lang, page, pageSize, ct);
        }

        private async Task<SearchHitResponse> SearchCoreAsync(string? databaseId, string query, SearchTarget target, string lang, int page, int pageSize, CancellationToken ct)
        {
            bool semantic = target == SearchTarget.Semantic;
            if (semantic && SearchPagination.Offset(page, pageSize) >= searchConfig.MaximumPageableResults)
                throw new ArgumentOutOfRangeException(nameof(page), $"Semantic search supports paging through the first {searchConfig.MaximumPageableResults} results.");
            string[] databases = semantic
                ? databaseId is null ? [.. cachedDataSource.GetAllDataBaseReferences().Select(db => db.Id)] : [databaseId]
                : [];
            string index = semantic ? GetSemanticIndexName(lang, databases) : GetIndexName(lang);
            SearchRequestDescriptor<ElasticsearchDocument> descriptor = BuildSearchRequest(databaseId, query, target, index, page, pageSize, semantic, databases);
            return await ExecuteSearchAsync(descriptor, query, target, lang, page, pageSize, semantic, ct);
        }

        private string GetSemanticIndexName(string lang, IReadOnlyCollection<string> databases)
        {
            if (databases.Count == 0 || !searchConfig.SemanticIndices.TryGetValue(lang, out IReadOnlyDictionary<string, string>? indices))
                throw new SemanticSearchNotConfiguredException();
            string? index = null;
            foreach (string database in databases)
            {
                if (!indices.TryGetValue(database, out string? configured) ||
                    (index is not null && !string.Equals(index, configured, StringComparison.Ordinal)))
                    throw new SemanticSearchNotConfiguredException();
                index = configured;
            }
            return index!;
        }

        private SearchRequestDescriptor<ElasticsearchDocument> BuildSearchRequest(
            string? databaseId,
            string query,
            SearchTarget target,
            string index,
            int page,
            int pageSize,
            bool semantic,
            IReadOnlyCollection<string> databases)
        {
            string[] fields = GetFields(target);
            string[] queryFields = GetQueryFields(target);
            long offset = SearchPagination.Offset(page, pageSize);
            SearchRequestDescriptor<ElasticsearchDocument> descriptor = new();
            descriptor
                .Indices(index)
                .From(semantic ? 0 : (int)Math.Min(offset, int.MaxValue))
                .Size(semantic ? searchConfig.MaximumPageableResults : pageSize)
                .Source(new SourceConfig(new SourceFilter { Includes = semantic ? [FieldDatabase] : SourceFields }));

            if (semantic)
            {
                descriptor.AllowPartialSearchResults(false)
                    .TrackTotalHits(new TrackHits(searchConfig.TrackTotalHits))
                    .Query(new Query
                    {
                        Knn = new KnnQuery
                        {
                            Field = new Field(FieldSemanticContent),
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
                                        Term = new TermQuery { Field = new Field(FieldDatabase), Value = db }
                                    })]
                                }
                            }]
                        }
                    });
            }
            else
            {
                if (databaseId is null)
                {
                    descriptor.Query(q => q.MultiMatch(mm => mm.Query(query).Fields(queryFields)));
                }
                else
                {
                    descriptor.Query(q => q.Bool(b => b
                        .Must(must => must.MultiMatch(mm => mm.Query(query).Fields(queryFields)))
                        .Filter(filter => filter.Term(t => t.Field(new Field(FieldDatabase)).Value(databaseId)))));
                }
            }

            descriptor.Highlight(BuildHighlight(fields));
            return descriptor;
        }

        private async Task<SearchHitResponse> ExecuteSearchAsync(
            SearchRequestDescriptor<ElasticsearchDocument> descriptor,
            string query,
            SearchTarget target,
            string lang,
            int page,
            int pageSize,
            bool semantic,
            CancellationToken ct)
        {
            SearchResponse<ElasticsearchDocument> esResponse;
            try
            {
                esResponse = await client.SearchAsync<ElasticsearchDocument>(descriptor, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new SearchUnavailableException("Search backend is temporarily unavailable.", ex);
            }

            if (!esResponse.IsValidResponse)
            {
                int? statusCode = esResponse.ApiCallDetails?.HttpStatusCode;
                string? rawErrorType = esResponse.ElasticsearchServerError?.Error?.Type;
                string? errorType = rawErrorType is null ? null : InputSanitizer.SanitizeInput(rawErrorType, 128);
                throw new SearchUnavailableException(
                    "Search backend returned an error.", esResponse.ApiCallDetails?.OriginalException, statusCode, errorType);
            }
            if (semantic && (esResponse.TimedOut || esResponse.TerminatedEarly == true ||
                esResponse.Shards is null || esResponse.Shards.Failed != 0 ||
                esResponse.Shards.Successful != esResponse.Shards.Total || esResponse.HitsMetadata is null))
                throw new SearchUnavailableException("Search backend returned incomplete results.");

            long? observedTotal = esResponse.HitsMetadata?.Total?.Match(
                totalHits => totalHits?.Value ?? 0,
                value => value);
            long totalItems = observedTotal ?? 0;
            string totalRelation = esResponse.HitsMetadata?.Total?.Match(
                totalHits => totalHits?.Relation.ToString().Equals("eq", StringComparison.OrdinalIgnoreCase) == true ? "exact" : "lower_bound",
                _ => "exact") ?? "unknown";
            List<SearchHit> results = MapHits(esResponse.Hits);
            if (semantic)
            {
                if (results.Count != esResponse.Hits.Count)
                    throw new SearchUnavailableException("Search backend returned an invalid hit.");
                List<SearchHit> canonical = [];
                HashSet<(string Database, string Table)> seen = [];
                foreach (SearchHit hit in results)
                {
                    DataBaseRef db = cachedDataSource.GetDataBaseReference(hit.Database.Id)
                        ?? throw new InvalidOperationException("Search hit references an unknown database.");
                    PxFileRef file = await cachedDataSource.GetFileReferenceCachedAsync(hit.TableId, db, ct)
                        ?? throw new InvalidOperationException("Search hit references an unknown table.");
                    if (seen.Add((db.Id, file.Id)))
                        canonical.Add(hit);
                }
                totalItems = canonical.Count;
                long offset = SearchPagination.Offset(page, pageSize);
                results = offset >= canonical.Count ? [] : canonical.Skip((int)offset).Take(pageSize).ToList();
            }

            return new SearchHitResponse
            {
                ObservedTotalMatches = observedTotal,
                TotalMatchesRelation = totalRelation,
                Query = new SearchQueryInfo
                {
                    Q = query,
                    Target = target,
                    Lang = lang
                },
                Results = results,
                PagingInfo = new PagingInfo
                {
                    CurrentPage = page,
                    PageSize = pageSize,
                    TotalItems = (int)totalItems
                }
            };
        }

        internal static List<SearchHit> MapHits(IReadOnlyCollection<Hit<ElasticsearchDocument>> hits)
        {
            List<SearchHit> results = [];
            foreach (Hit<ElasticsearchDocument> hit in hits)
            {
                if (hit.Source is null || string.IsNullOrWhiteSpace(hit.Id)) continue;

                ElasticsearchDocument doc = hit.Source;
                List<MatchInfo>? matches = MapHighlights(hit.Highlight);

                SearchHit item = new()
                {
                    Score = hit.Score,
                    Database = new SearchDatabaseRef { Id = doc.Database, Name = doc.Database },
                    TableId = hit.Id,
                    Matches = matches
                };

                results.Add(item);
            }

            return results;
        }

        private static Highlight BuildHighlight(string[] fields)
        {
            return new Highlight
            {
                Fields = fields.ToDictionary(
                    f => new Field(f),
                    _ => new HighlightField())
            };
        }

        private static List<MatchInfo>? MapHighlights(IReadOnlyDictionary<string, IReadOnlyCollection<string>>? highlights)
        {
            if (highlights is null || highlights.Count == 0) return null;

            List<MatchInfo> matches = [];
            foreach (KeyValuePair<string, IReadOnlyCollection<string>> entry in highlights)
            {
                foreach (string fragment in entry.Value)
                {
                    matches.Add(new MatchInfo
                    {
                        Path = entry.Key,
                        MatchType = MatchType.Contains,
                        MatchedText = fragment
                    });
                }
            }

            return matches.Count > 0 ? matches : null;
        }

        internal static string[] GetFields(SearchTarget target)
        {
            return GetBoostedFields(target).Select(f => f.Name).ToArray();
        }

        internal static string[] GetQueryFields(SearchTarget target)
        {
            return GetBoostedFields(target).Select(f => f.ToQueryField()).ToArray();
        }

        private static BoostedField[] GetBoostedFields(SearchTarget target)
        {
            return target switch
            {
                SearchTarget.Content => ContentBoostedFields,
                SearchTarget.Dimension => DimensionBoostedFields,
                SearchTarget.Value => ValueBoostedFields,
                SearchTarget.Geo => GeoBoostedFields,
                SearchTarget.All => AllBoostedFields,
                SearchTarget.Semantic => AllBoostedFields,
                _ => ContentBoostedFields
            };
        }

        internal string GetIndexName(string lang)
        {
            return $"{searchConfig.IndexPrefix}-{lang}";
        }
    }
}
