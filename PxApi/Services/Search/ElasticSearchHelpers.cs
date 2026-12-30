using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Core.Search;
using PxApi.Configuration;
using PxApi.Exceptions;
using PxApi.Models;
using PxApi.Models.Search;
using PxApi.Utilities;
using MatchType = PxApi.Models.Search.MatchType;

namespace PxApi.Services.Search
{
    internal record BoostedField(string Name, int? Boost = null)
    {
        public string ToQueryField() => Boost.HasValue ? $"{Name}^{Boost.Value}" : Name;
    }

    internal static class ElasticSearchHelpers
    {
        internal const string FieldDatabase = "database";
        private static readonly BoostedField[] ContentFields =
        [
            new("title"),
            new("source"),
            new("note"),
            new("content_variable", Boost: 2),
            new("used_for", Boost: 10)
        ];
        private static readonly BoostedField[] DimensionFields = [new("classificatory_variable_names")];
        private static readonly BoostedField[] ValueFields = [new("classificatory_variable_values")];
        private static readonly BoostedField[] GeoFields = [new("geo_variable_values")];
        private static readonly BoostedField[] AllFields = [.. ContentFields, .. DimensionFields, .. ValueFields, .. GeoFields];

        internal static string GetIndexName(SearchConfig config, string lang) => $"{config.IndexPrefix}-{lang}";

        internal static string[] GetFields(SearchTarget target) => GetBoostedFields(target).Select(f => f.Name).ToArray();

        internal static string[] GetQueryFields(SearchTarget target) => GetBoostedFields(target).Select(f => f.ToQueryField()).ToArray();

        private static BoostedField[] GetBoostedFields(SearchTarget target) => target switch
        {
            SearchTarget.Content => ContentFields,
            SearchTarget.Dimension => DimensionFields,
            SearchTarget.Value => ValueFields,
            SearchTarget.Geo => GeoFields,
            SearchTarget.All or SearchTarget.Semantic => AllFields,
            _ => ContentFields
        };

        internal static Highlight BuildHighlight(SearchTarget target) => new()
        {
            Fields = GetFields(target).ToDictionary(f => new Field(f), _ => new HighlightField())
        };

        internal static async Task<SearchResponse<ElasticsearchDocument>> ExecuteAsync(
            ElasticsearchClient client, SearchRequestDescriptor<ElasticsearchDocument> descriptor, CancellationToken ct)
        {
            SearchResponse<ElasticsearchDocument> response;
            try
            {
                response = await client.SearchAsync<ElasticsearchDocument>(descriptor, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new SearchUnavailableException("Search backend is temporarily unavailable.", ex);
            }

            if (!response.IsValidResponse)
            {
                int? statusCode = response.ApiCallDetails?.HttpStatusCode;
                string? rawErrorType = response.ElasticsearchServerError?.Error?.Type;
                string? errorType = rawErrorType is null ? null : InputSanitizer.SanitizeInput(rawErrorType, 128);
                throw new SearchUnavailableException(
                    "Search backend returned an error.", response.ApiCallDetails?.OriginalException, statusCode, errorType);
            }
            return response;
        }

        internal static SearchHitResponse BuildResponse(
            SearchResponse<ElasticsearchDocument> response, List<SearchHit> results, string query,
            SearchTarget target, string lang, int page, int pageSize, int totalItems)
        {
            long? observedTotal = response.HitsMetadata?.Total?.Match(
                totalHits => totalHits?.Value ?? 0,
                value => value);
            string totalRelation = response.HitsMetadata?.Total?.Match(
                totalHits => totalHits?.Relation.ToString().Equals("eq", StringComparison.OrdinalIgnoreCase) == true ? "exact" : "lower_bound",
                _ => "exact") ?? "unknown";
            return new SearchHitResponse
            {
                ObservedTotalMatches = observedTotal,
                TotalMatchesRelation = totalRelation,
                Query = new SearchQueryInfo { Q = query, Target = target, Lang = lang },
                Results = results,
                PagingInfo = new PagingInfo { CurrentPage = page, PageSize = pageSize, TotalItems = totalItems }
            };
        }

        internal static List<SearchHit> MapHits(IReadOnlyCollection<Hit<ElasticsearchDocument>> hits)
        {
            List<SearchHit> results = [];
            foreach (Hit<ElasticsearchDocument> hit in hits)
            {
                if (hit.Source is null || string.IsNullOrWhiteSpace(hit.Id)) continue;
                ElasticsearchDocument doc = hit.Source;
                results.Add(new SearchHit
                {
                    Score = hit.Score,
                    Database = new SearchDatabaseRef { Id = doc.Database, Name = doc.Database },
                    TableId = hit.Id,
                    Matches = MapHighlights(hit.Highlight)
                });
            }
            return results;
        }

        private static List<MatchInfo>? MapHighlights(IReadOnlyDictionary<string, IReadOnlyCollection<string>>? highlights)
        {
            if (highlights is null || highlights.Count == 0) return null;
            List<MatchInfo> matches = [];
            foreach (KeyValuePair<string, IReadOnlyCollection<string>> entry in highlights)
            {
                foreach (string fragment in entry.Value)
                {
                    matches.Add(new MatchInfo { Path = entry.Key, MatchType = MatchType.Contains, MatchedText = fragment });
                }
            }
            return matches.Count > 0 ? matches : null;
        }
    }
}
