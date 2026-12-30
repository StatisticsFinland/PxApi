using System.Text.Json.Serialization;

namespace PxApi.Models.Search
{
    /// <summary>
    /// Specifies which fields the search engine should match against.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum SearchTarget
    {
        /// <summary>
        /// Search table-level content fields lexically.
        /// </summary>
        Content,

        /// <summary>
        /// Search classificatory variable names lexically.
        /// </summary>
        Dimension,

        /// <summary>
        /// Search classificatory variable values lexically.
        /// </summary>
        Value,

        /// <summary>
        /// Search geographic variable values lexically.
        /// </summary>
        Geo,

        /// <summary>
        /// Search all lexical fields.
        /// </summary>
        All,

        /// <summary>
        /// Search the existing language index semantically.
        /// </summary>
        Semantic
    }

    internal static class SearchPagination
    {
        internal static long Offset(int page, int pageSize) => ((long)page - 1) * pageSize;
    }
}
