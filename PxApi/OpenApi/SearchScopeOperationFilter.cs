using Microsoft.OpenApi;
using PxApi.Configuration;
using PxApi.Controllers;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace PxApi.OpenApi
{
    /// <summary>Describes the search scopes available in the current configuration.</summary>
    public sealed class SearchScopeOperationFilter : IOperationFilter
    {
        /// <inheritdoc />
        public void Apply(OpenApiOperation operation, OperationFilterContext context)
        {
            if (context.MethodInfo.DeclaringType != typeof(SearchController) ||
                context.MethodInfo.Name is not (nameof(SearchController.SearchAsync) or nameof(SearchController.SearchDatabaseAsync)))
                return;

            if (operation.Parameters?.FirstOrDefault(parameter => parameter.Name == "scope") is not OpenApiParameter scope)
                return;

            scope.Description = AppSettings.Active.Search.SemanticEnabled
                ? "Optional search scope: content (default), dimension, value, geo, all, or semantic. Semantic ranks tables by meaning; results and totals are limited to a configured ranking."
                : "Optional search scope: content (default), dimension, value, geo, or all.";
        }
    }
}
