using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using PxApi.UnitTests.Utils;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace PxApi.UnitTests.OpenApi;

[TestFixture]
[NonParallelizable]
public class OpenApiMetadataTests
{
    [TearDown]
    public void ResetSettings() => TestConfigFactory.BuildAndLoad(TestConfigFactory.Base());

    [TestCase(null, null)]
    [TestCase("", null)]
    [TestCase("   ", null)]
    [TestCase(null, "https://example.invalid/license")]
    public void License_WithoutName_IsOmitted(string? name, string? url)
    {
        OpenApiInfo info = ConfigureDocument(name, url);

        Assert.That(info.License, Is.Null);
    }

    [TestCase(null)]
    [TestCase("https://example.invalid/license")]
    public void License_WithName_PreservesConfiguredMetadata(string? url)
    {
        OpenApiInfo info = ConfigureDocument("Sample license", url);

        Assert.That(info.License, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(info.License.Name, Is.EqualTo("Sample license"));
            Assert.That(info.License.Url, Is.EqualTo(url is null ? null : new Uri(url)));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SearchScopes_ReflectSemanticAvailability(bool semanticEnabled)
    {
        Dictionary<string, string?> settings = TestConfigFactory.Base();
        settings["FeatureManagement:SearchController"] = "true";
        settings["Search:EndpointUrl"] = "http://127.0.0.1:9200";
        settings["Search:IndexPrefix"] = "test";
        settings["Search:SemanticEnabled"] = semanticEnabled.ToString();

        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
            ApplicationName = typeof(Program).Assembly.GetName().Name
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(settings);
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        string? previousKey = Environment.GetEnvironmentVariable("SEARCH_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("SEARCH_API_KEY", "test-key");
            TestConfigFactory.BuildAndLoad(settings);
            Program.AddServices(builder.Services);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SEARCH_API_KEY", previousKey);
        }

        await using WebApplication app = builder.Build();
        app.UseSwagger(options => options.RouteTemplate = "/{documentName}/document.json");
        app.MapControllers();
        await app.StartAsync();
        string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using HttpClient client = new(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(address) };
        using HttpResponseMessage response = await client.GetAsync("/openapi/document.json");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement paths = document.RootElement.GetProperty("paths");
        foreach (string path in new[] { "/meta/search", "/meta/databases/{database}/search" })
        {
            JsonElement operation = paths.GetProperty(path).GetProperty("get");
            string? description = operation.GetProperty("parameters").EnumerateArray()
                .Single(parameter => parameter.GetProperty("name").GetString() == "scope")
                .GetProperty("description").GetString();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(operation.GetProperty("responses").GetProperty("500").GetProperty("description").GetString(),
                    Is.EqualTo("Matched table metadata could not be loaded."));
                if (semanticEnabled)
                {
                    Assert.That(description, Does.Contain("content (default), dimension, value, geo, all, or semantic"));
                    Assert.That(description, Does.Contain("ranks tables by meaning"));
                    Assert.That(description, Does.Contain("limited to a configured ranking"));
                }
                else
                {
                    Assert.That(description, Does.Contain("content (default), dimension, value, geo, or all"));
                    Assert.That(operation.GetRawText(), Does.Not.Contain("semantic").IgnoreCase);
                }
            }
        }

        JsonElement targetSchema = document.RootElement.GetProperty("components").GetProperty("schemas").GetProperty("SearchTarget");
        string?[] targets = targetSchema.GetProperty("enum").EnumerateArray().Select(value => value.GetString()).ToArray();
        Assert.That(targets.Contains("Semantic"), Is.EqualTo(semanticEnabled));
        Assert.That(targets, Does.Contain("Content").And.Contain("Dimension").And.Contain("Value").And.Contain("Geo").And.Contain("All"));
        if (!semanticEnabled)
            Assert.That(targetSchema.GetRawText(), Does.Not.Contain("semantic").IgnoreCase);
    }

    private static OpenApiInfo ConfigureDocument(string? name, string? url)
    {
        Dictionary<string, string?> settings = TestConfigFactory.Base();
        settings["OpenApi:LicenseName"] = name;
        settings["OpenApi:LicenseUrl"] = url;
        TestConfigFactory.BuildAndLoad(settings);
        ServiceCollection services = new();
        Program.AddServices(services);
        using ServiceProvider provider = services.BuildServiceProvider();
        SwaggerGenOptions options = provider.GetRequiredService<IOptions<SwaggerGenOptions>>().Value;
        return options.SwaggerGeneratorOptions.SwaggerDocs["openapi"];
    }
}
