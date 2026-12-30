using Microsoft.OpenApi;
using PxApi.Configuration;
using PxApi.Models.Search;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace PxApi.OpenApi.SchemaFilters
{
    /// <summary>Limits documented search targets to those available in the current configuration.</summary>
    public sealed class SearchTargetSchemaFilter : ISchemaFilter
    {
        /// <inheritdoc />
        public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
        {
            if (context.Type == typeof(SearchTarget) && !AppSettings.Active.Search.SemanticEnabled &&
                schema is OpenApiSchema { Enum: not null } concreteSchema)
            {
                concreteSchema.Enum = concreteSchema.Enum
                    .Where(value => value?.GetValue<string>() != nameof(SearchTarget.Semantic))
                    .ToList();
            }
        }
    }
}
