using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Elastic.Clients.Elasticsearch;
using Moq;
using Px.Utils.Models.Data.DataValue;
using Px.Utils.Models.Data;
using Px.Utils.Models.Metadata;
using PxApi.Caching;
using PxApi.Configuration;
using PxApi.Controllers;
using PxApi.DataSources;
using PxApi.Filters;
using PxApi.Models;
using PxApi.Models.JsonStat;
using PxApi.Exceptions;
using PxApi.Services;
using PxApi.Services.Search;
using PxApi.Models.Search;
using PxApi.UnitTests.ModelBuilderTests;
using PxApi.UnitTests.Utils;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PxApi.UnitTests.Filters;

[TestFixture]
[NonParallelizable]
public class QueryLoggingIntegrationTests
{
    private WebApplication application = null!;
    private HttpClient client = null!;
    private readonly CompletionLogger logger = new();
    private Mock<ICachedDataSource> source = null!;
    private Mock<ISearchService> search = null!;
    private FailingJsonStatConverter serializer = null!;
    private int backendRequests;
    private int backendStatus;
    private JsonElement? backendTotal;
    private bool malformedBackendResponse;
    private string backendErrorType = "test_error";
    private string? backendRequestBody;
    private string? backendRequestPath;
    private bool backendTimedOut;
    private bool backendFailedShard;
    private JsonElement? backendHits;

    [SetUp]
    public async Task SetUp()
    {
        logger.Events.Clear();
        logger.Diagnostics.Clear();
        backendRequests = 0;
        backendStatus = 400;
        backendTotal = null;
        malformedBackendResponse = false;
        backendErrorType = "test_error";
        backendRequestBody = null;
        backendRequestPath = null;
        backendTimedOut = false;
        backendFailedShard = false;
        backendHits = null;
        Dictionary<string, string?> config = TestConfigFactory.Merge(TestConfigFactory.Base(), TestConfigFactory.MountedDb(0, "db", "."));
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing",
            ApplicationName = typeof(Program).Assembly.GetName().Name
        });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(config);
        TestConfigFactory.BuildAndLoad(config);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddProvider(logger);
        Program.AddServices(builder.Services);
        serializer = new FailingJsonStatConverter();
        builder.Services.Configure<JsonOptions>(options => options.JsonSerializerOptions.Converters.Insert(0, serializer));
        builder.Services.AddSingleton<ILogger<QueryCompletionMiddleware>>(logger);
        source = new Mock<ICachedDataSource>();
        DataBaseRef database = DataBaseRef.Create("db");
        PxFileRef file = PxFileRef.ValidateAndCreate("table", database);
        IReadOnlyMatrixMetadata metadata = TestMockMetaBuilder.GetMockMetadata();
        source.Setup(instance => instance.GetDataBaseReference("db")).Returns(database);
        source.Setup(instance => instance.GetAllDataBaseReferences()).Returns([database]);
        source.Setup(instance => instance.GetFileReferenceCachedAsync("table", database, It.IsAny<CancellationToken>())).ReturnsAsync(file);
        source.Setup(instance => instance.GetFileListCachedAsync(database, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ImmutableSortedDictionary<string, PxFileRef>.Empty.Add("table", file));
        source.Setup(instance => instance.GetMetadataCachedAsync(file, It.IsAny<CancellationToken>())).ReturnsAsync(metadata);
        source.Setup(instance => instance.GetDataCachedAsync(file, It.IsAny<IMatrixMap>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DoubleDataValue(1, DataValueType.Exists), new DoubleDataValue(2, DataValueType.Exists)]);
        builder.Services.RemoveAll<ICachedDataSource>();
        builder.Services.AddSingleton(source.Object);
        search = new Mock<ISearchService>();
        builder.Services.RemoveAll<ISearchService>();
        builder.Services.AddSingleton(search.Object);
        application = builder.Build();
        Program.ConfigureStartupLogging(application.Services);
        application.UseRouting();
        application.UseMiddleware<QueryCompletionMiddleware>();
        application.UseExceptionHandler("/error");
        application.MapControllers();
        application.MapPost("/test/untracked-415", () => Results.StatusCode(StatusCodes.Status415UnsupportedMediaType));
        application.MapGet("/test/failed-response", async (HttpContext context) =>
        {
            QueryObservation observation = QueryObservation.Get(context)!;
            observation.PreparedCells = 10;
            observation.ResponseExecutionStarted = true;
            await context.Response.WriteAsync("partial");
            await context.Response.Body.FlushAsync();
            throw new IOException("Test response write failed.");
        }).WithMetadata(new ControllerActionDescriptor { ControllerName = "Data" });
        application.MapPost("/test-elasticsearch/{**path}", async (HttpContext context) =>
        {
            Interlocked.Increment(ref backendRequests);
            backendRequestPath = context.Request.Path.Value;
            if (context.Request.Headers.ContentEncoding.Any(encoding => encoding?.Equals("gzip", StringComparison.OrdinalIgnoreCase) == true))
            {
                using GZipStream decompressor = new(context.Request.Body, CompressionMode.Decompress, leaveOpen: true);
                using StreamReader reader = new(decompressor, Encoding.UTF8);
                backendRequestBody = await reader.ReadToEndAsync(context.RequestAborted);
            }
            else
            {
                using StreamReader reader = new(context.Request.Body, Encoding.UTF8);
                backendRequestBody = await reader.ReadToEndAsync(context.RequestAborted);
            }
            context.Response.StatusCode = backendStatus;
            context.Response.Headers["X-Elastic-Product"] = "Elasticsearch";
            if (malformedBackendResponse)
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{");
                return;
            }
            if (backendStatus != 200)
            {
                await context.Response.WriteAsJsonAsync(new { error = new { type = backendErrorType, reason = "Test backend error." }, status = backendStatus });
                return;
            }
            Dictionary<string, object?> hits = new() { ["hits"] = backendHits.HasValue ? backendHits.Value : Array.Empty<object>() };
            if (backendTotal.HasValue) hits["total"] = backendTotal.Value;
            await context.Response.WriteAsJsonAsync(new { took = 1, timed_out = backendTimedOut, _shards = new { total = 1, successful = backendFailedShard ? 0 : 1, skipped = 0, failed = backendFailedShard ? 1 : 0 }, hits });
        });
        Assert.That(logger.Diagnostics.Where(entry => entry.Category == typeof(Program).FullName), Is.Empty);
        await application.StartAsync();
        string address = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        // Loopback requests must bypass environment proxies, which cannot reach this in-test listener.
        client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(address) };
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
    }

    [TearDown]
    public async Task TearDown()
    {
        client.Dispose();
        await application.StopAsync();
        await application.DisposeAsync();
    }

    [TestCase("GET")]
    [TestCase("HEAD")]
    [TestCase("OPTIONS")]
    public async Task DataRequest_EmitsExactlyOneEventAfterMvcExecution(string method)
    {
        using HttpRequestMessage request = new(new HttpMethod(method), "/data/databases/db/tables/table");
        using HttpResponseMessage response = await client.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();

        Dictionary<string, object?> completed = Completion();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(completed["operation"], Is.EqualTo("data"));
            Assert.That(completed["method"], Is.EqualTo(method));
            Assert.That(completed["outcome"], Is.EqualTo("success"));
            Assert.That(completed.ContainsKey("returned_cells"), Is.EqualTo(method == "GET"));
        }
    }

    [Test]
    public void ApplicationStarted_LogsActualBoundAddressAndEnvironment()
    {
        string address = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        Diagnostic[] startup = [.. logger.Diagnostics.Where(entry => entry.Category == typeof(Program).FullName)];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(startup.Select(entry => entry.Message), Is.EqualTo(new[]
            {
                $"Now listening on: {address}",
                "Application started. Hosting environment: Testing"
            }));
            Assert.That(startup.Select(entry => entry.Level), Is.All.EqualTo(LogLevel.Information));
            Assert.That(address, Does.Not.EndWith(":0"));
        }
    }

    [Test]
    public async Task GetAndPost_EquivalentSelections_PreserveSummary()
    {
        using HttpResponseMessage get = await client.GetAsync("/data/databases/db/tables/table");
        await get.Content.ReadAsByteArrayAsync();
        Dictionary<string, object?> getCompletion = Completion();
        logger.Events.Clear();
        using StringContent content = new("{}", Encoding.UTF8, "application/json");
        using HttpResponseMessage post = await client.PostAsync("/data/databases/db/tables/table", content);
        await post.Content.ReadAsByteArrayAsync();
        Dictionary<string, object?> postCompletion = Completion();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(get.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(post.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(postCompletion["requested_cells"], Is.EqualTo(getCompletion["requested_cells"]));
            Assert.That(postCompletion["dimensions_json"], Is.EqualTo(getCompletion["dimensions_json"]));
        }
    }

    [TestCase("HEAD", "db", 200, null)]
    [TestCase("OPTIONS", "db", 200, null)]
    [TestCase("HEAD", "missing", 404, "database_not_found")]
    [TestCase("OPTIONS", "missing", 404, "database_not_found")]
    public async Task TableProbes_RecordResolvedIdentityAndRejection(string method, string database, int status, string? reason)
    {
        using HttpRequestMessage request = new(new HttpMethod(method), $"/meta/databases/{database}/tables");
        using HttpResponseMessage response = await client.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        Dictionary<string, object?> completed = Completion();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((int)response.StatusCode, Is.EqualTo(status));
            Assert.That(completed["operation"], Is.EqualTo("tables"));
            Assert.That(completed["method"], Is.EqualTo(method));
            Assert.That(completed["requested_database_id"], Is.EqualTo(database));
            Assert.That(completed.GetValueOrDefault("database_id"), Is.EqualTo(status == 200 ? "db" : null));
            Assert.That(completed.GetValueOrDefault("error_code"), Is.EqualTo(reason));
            Assert.That(completed["outcome"], Is.EqualTo(status == 200 ? "success" : "rejected"));
            if (method == "HEAD")
            {
                Assert.That(completed["page"], Is.EqualTo(1));
                Assert.That(completed["page_size"], Is.EqualTo(50));
            }
            Assert.That(completed.ContainsKey("returned_tables"), Is.False);
        }
    }

    [TestCase("?page=0")]
    [TestCase("?pageSize=0")]
    [TestCase("?pageSize=101")]
    public async Task TableHead_InvalidPaging_RecordsSpecificRejection(string query)
    {
        using HttpRequestMessage request = new(HttpMethod.Head, "/meta/databases/db/tables" + query);
        using HttpResponseMessage response = await client.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(Completion()["error_code"], Is.EqualTo("invalid_paging"));
            Assert.That(Completion()["outcome"], Is.EqualTo("rejected"));
        }
    }

    [TestCase("/data/databases/missing/tables/table", 404, "database_not_found")]
    [TestCase("/data/databases/db/tables/missing", 404, "table_not_found")]
    [TestCase("/data/databases/db/tables/table?lang=missing", 400, "invalid_language")]
    [TestCase("/data/databases/db/tables/table?filters=bad", 400, "invalid_filter")]
    [TestCase("/meta/databases/db/tables?page=0", 400, "invalid_model")]
    [TestCase("/meta/search?q=population", 404, "feature_disabled")]
    public async Task Rejections_EmitOnceAndKeepOriginalOperation(string path, int status, string reason)
    {
        using HttpResponseMessage response = await client.GetAsync(path);
        await response.Content.ReadAsByteArrayAsync();
        Dictionary<string, object?> completed = Completion();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((int)response.StatusCode, Is.EqualTo(status));
            Assert.That(completed["error_code"], Is.EqualTo(reason));
            Assert.That(completed["outcome"], Is.EqualTo("rejected"));
            Assert.That(completed["operation"], Is.Not.EqualTo("error"));
            Assert.That(completed.ContainsKey("returned_cells"), Is.False);
            if (reason is "database_not_found" or "table_not_found" or "invalid_language")
                Assert.That(logger.Diagnostics.Where(entry => entry.Category == typeof(DataController).FullName && entry.Level == LogLevel.Debug), Is.Empty);
        }
    }

    [TestCase("text/plain")]
    [TestCase("application/xml")]
    public async Task UnsupportedContentType_EmitsOnceAndKeepsDataIdentity(string contentType)
    {
        using StringContent content = new("unsupported", Encoding.UTF8, contentType);
        using HttpResponseMessage response = await client.PostAsync("/data/databases/db/tables/table", content);
        await response.Content.ReadAsByteArrayAsync();
        Dictionary<string, object?> completed = Completion();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnsupportedMediaType));
            Assert.That(completed["operation"], Is.EqualTo("data"));
            Assert.That(completed["method"], Is.EqualTo("POST"));
            Assert.That(completed["route_template"], Is.EqualTo("data/databases/{database}/tables/{table}"));
            Assert.That(completed["requested_database_id"], Is.EqualTo("db"));
            Assert.That(completed["requested_table_id"], Is.EqualTo("table"));
            Assert.That(completed["status_code"], Is.EqualTo(415));
            Assert.That(completed["outcome"], Is.EqualTo("rejected"));
            Assert.That(completed["error_code"], Is.EqualTo("unsupported_content_type"));
            Assert.That(completed.ContainsKey("returned_cells"), Is.False);
        }
    }

    [TestCase("/test/untracked-415", 415)]
    [TestCase("/data/databases/db/tables/table/unmatched", 404)]
    public async Task UntrackedPost_DoesNotEmitCompletion(string path, int status)
    {
        using StringContent content = new("unsupported", Encoding.UTF8, "text/plain");
        using HttpResponseMessage response = await client.PostAsync(path, content);
        await response.Content.ReadAsByteArrayAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((int)response.StatusCode, Is.EqualTo(status));
            Assert.That(logger.Events, Is.Empty);
        }
    }

    [TestCase("{")]
    [TestCase("{\"dimension\":{}}")]
    [TestCase("{\"dimension\":{\"first\":2}}")]
    [TestCase("{\"dimension\":{\"type\":\"First\"}}")]
    [TestCase("{\"dimension\":{\"query\":[\"A\"]}}")]
    [TestCase("{\"dimension\":null}")]
    [TestCase("{\"dimension\":{\"type\":\"code\",\"query\":null}}")]
    [TestCase("{\"dimension\":{\"type\":\"from\",\"query\":null}}")]
    [TestCase("{\"dimension\":{\"type\":\"to\",\"query\":null}}")]
    [TestCase("{\"dimension\":{\"type\":\"first\",\"query\":null}}")]
    [TestCase("{\"dimension\":{\"type\":\"last\",\"query\":null}}")]
    [TestCase("{\"dimension\":{\"type\":\"code\",\"query\":[null]}}")]
    [TestCase("{\"dimension\":{\"type\":99,\"query\":1}}")]
    public async Task MalformedBody_Reexecution_PreservesDataIdentity(string body)
    {
        using StringContent content = new(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync("/data/databases/db/tables/table", content);
        await response.Content.ReadAsByteArrayAsync();
        Dictionary<string, object?> completed = Completion();
        Diagnostic[] failures = [.. logger.Diagnostics.Where(entry => entry.Exception is not null)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(completed["operation"], Is.EqualTo("data"));
            Assert.That(completed["requested_table_id"], Is.EqualTo("table"));
            Assert.That(completed["method"], Is.EqualTo("POST"));
            Assert.That(completed["outcome"], Is.EqualTo("rejected"));
            Assert.That(completed["error_code"], Is.EqualTo("invalid_model"));
            Assert.That(completed.ContainsKey("returned_cells"), Is.False);
            Assert.That(failures, Has.Length.EqualTo(1));
            Assert.That(failures[0].Exception, Is.TypeOf<InvalidModelException>());
            Assert.That(logger.Diagnostics.Where(entry => entry.Level >= LogLevel.Error), Is.Empty);
        }
    }

    [TestCase("text/csv", 200, "text/csv")]
    [TestCase("image/png", 406, null)]
    public async Task Negotiation_RecordsSelectedFormatOnly(string accept, int status, string? format)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "/data/databases/db/tables/table");
        request.Headers.Accept.ParseAdd(accept);
        using HttpResponseMessage response = await client.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        Dictionary<string, object?> completed = Completion();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((int)response.StatusCode, Is.EqualTo(status));
            Assert.That(completed.GetValueOrDefault("format"), Is.EqualTo(format));
            Assert.That(completed.ContainsKey("returned_cells"), Is.EqualTo(status == 200));
        }
    }

    [TestCase("GET")]
    [TestCase("POST")]
    public async Task EmptySelection_IsRejectedWithoutFetchingData(string method)
    {
        string dimension = TestMockMetaBuilder.GetMockMetadata().Dimensions[0].Code;
        string path = "/data/databases/db/tables/table";
        using HttpRequestMessage request = new(new HttpMethod(method), method == "GET"
            ? path + "?filters=" + Uri.EscapeDataString(dimension + ":code=REVIEW_UNKNOWN_CODE") : path);
        if (method == "POST") request.Content = new StringContent(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [dimension] = new { type = "code", query = new[] { "REVIEW_UNKNOWN_CODE" } }
        }), Encoding.UTF8, "application/json");

        using HttpResponseMessage response = await client.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();
        Dictionary<string, object?> completed = Completion();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(completed["outcome"], Is.EqualTo("rejected"));
            Assert.That(completed["error_code"], Is.EqualTo("invalid_filter"));
            Assert.That(completed.ContainsKey("returned_cells"), Is.False);
            Assert.That(logger.Diagnostics.Count(entry => entry.Exception is ArgumentException), Is.EqualTo(1));
            Assert.That(logger.Diagnostics.Where(entry => entry.Level >= LogLevel.Error), Is.Empty);
        }
        source.Verify(instance => instance.GetDataCachedAsync(It.IsAny<PxFileRef>(), It.IsAny<IMatrixMap>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Unauthorized_StopsBeforeActionButEmitsCompletion()
    {
        Dictionary<string, string?> config = TestConfigFactory.Base();
        config["Authentication:Data:Key"] = Guid.NewGuid().ToString("N");
        TestConfigFactory.BuildAndLoad(config);

        using HttpResponseMessage response = await client.GetAsync("/data/databases/db/tables/table");
        await response.Content.ReadAsByteArrayAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(Completion()["error_code"], Is.EqualTo("unauthorized"));
        }
    }

    [Test]
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task DownstreamDiagnostics_PreserveActionScopeAfterAuthentication(bool authenticationEnabled, bool rejected)
    {
        application.Configuration["LogOptions:AuditLog:Enabled"] = "true";
        if (authenticationEnabled)
        {
            string key = Guid.NewGuid().ToString("N");
            Dictionary<string, string?> config = TestConfigFactory.Merge(TestConfigFactory.Base(), TestConfigFactory.MountedDb(0, "db", "."));
            config["Authentication:Data:Key"] = key;
            config["Authentication:Data:HeaderName"] = "X-Test-Key";
            TestConfigFactory.BuildAndLoad(config);
            client.DefaultRequestHeaders.Add("X-Test-Key", key);
        }

        using HttpResponseMessage response = await client.GetAsync("/data/databases/db/tables/table" + (rejected ? "?filters=bad" : string.Empty));
        await response.Content.ReadAsByteArrayAsync();
        string category = (rejected ? typeof(DataController) : typeof(AuditLogService)).FullName!;
        Diagnostic diagnostic = logger.Diagnostics.Single(entry => entry.Category == category);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(rejected ? HttpStatusCode.BadRequest : HttpStatusCode.OK));
            Assert.That(diagnostic.Scope["controller"], Is.EqualTo(nameof(DataController)));
            Assert.That(diagnostic.Scope["action"], Is.EqualTo("GetData"));
            Assert.That(diagnostic.Scope.ContainsKey("function"), Is.False);
            Assert.That(diagnostic.Scope["request_id"], Is.EqualTo(Completion()["request_id"]));
            Assert.That(diagnostic.Scope["operation"], Is.EqualTo("data"));
            if (authenticationEnabled)
                Assert.That(logger.Diagnostics.Single(entry => entry.Category == typeof(PxApi.Authentication.ApiKeyAuthAttribute).FullName).Scope["controller"],
                    Is.EqualTo(nameof(PxApi.Authentication.ApiKeyAuthAttribute)));
        }
    }

    [TestCase("GET")]
    [TestCase("POST")]
    public async Task TooManyCells_RecordsDemandBeforeSelectionSummaryOrDataFetch(string method)
    {
        Dictionary<string, string?> config = TestConfigFactory.Base();
        config["QueryLimits:JsonStatMaxCells"] = "1";
        TestConfigFactory.BuildAndLoad(config);

        using HttpRequestMessage request = new(new HttpMethod(method), "/data/databases/db/tables/table");
        if (method == "POST") request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.SendAsync(request);
        await response.Content.ReadAsByteArrayAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((int)response.StatusCode, Is.EqualTo(413));
            Assert.That(Completion()["requested_cells"], Is.GreaterThan(1L));
            Assert.That(Completion()["error_code"], Is.EqualTo("too_many_cells"));
            Assert.That(Completion().ContainsKey("dimensions_json"), Is.False);
            Assert.That(Completion().ContainsKey("selection_classification_version"), Is.False);
            Assert.That(Completion().ContainsKey("returned_cells"), Is.False);
            source.Verify(instance => instance.GetDataCachedAsync(It.IsAny<PxFileRef>(), It.IsAny<IMatrixMap>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public async Task SerializerFailure_IsFailedEvenWhenErrorHandlerReturns400()
    {
        serializer.Fail = true;

        using HttpResponseMessage response = await client.GetAsync("/data/databases/db/tables/table");
        await response.Content.ReadAsByteArrayAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(Completion()["outcome"], Is.EqualTo("failed"));
            Assert.That(Completion()["error_code"], Is.EqualTo("serialization_failed"));
            Assert.That(Completion().ContainsKey("returned_cells"), Is.False);
            Diagnostic[] failures = [.. logger.Diagnostics.Where(entry => entry.Exception is not null)];
            Assert.That(failures, Has.Length.EqualTo(1));
            Assert.That(failures.Single().Category, Is.EqualTo(typeof(ErrorController).FullName));
        }
    }

    [Test]
    public void PartialWriteFailure_IsNotSuccessfulDespiteCommitted200()
    {
        Assert.CatchAsync<HttpRequestException>(async () =>
        {
            using HttpResponseMessage response = await client.GetAsync("/test/failed-response");
            await response.Content.ReadAsByteArrayAsync();
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Completion()["status_code"], Is.EqualTo(200));
            Assert.That(Completion()["outcome"], Is.EqualTo("failed"));
            Assert.That(Completion().ContainsKey("returned_cells"), Is.False);
            Diagnostic[] failures = [.. logger.Diagnostics.Where(entry => entry.Exception is not null)];
            Assert.That(failures, Has.Length.EqualTo(1));
            Assert.That(failures.Single().Category, Is.EqualTo(typeof(QueryCompletionMiddleware).FullName));
        }
    }

    [Test]
    public async Task Cancellation_RecordsUnknownCauseWithoutAssumingDisconnect()
    {
        source.Setup(instance => instance.GetDataCachedAsync(It.IsAny<PxFileRef>(), It.IsAny<IMatrixMap>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        using HttpResponseMessage response = await client.GetAsync("/data/databases/db/tables/table");
        await response.Content.ReadAsByteArrayAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That((int)response.StatusCode, Is.EqualTo(499));
            Assert.That(Completion()["outcome"], Is.EqualTo("cancelled"));
            Assert.That(Completion()["error_code"], Is.EqualTo("cancellation_unknown"));
            Assert.That(logger.Diagnostics.Where(entry => entry.Category == typeof(OperationCanceledExceptionFilter).FullName), Is.Empty);
        }
    }

    [Test]
    public async Task InvalidSearchParameters_RecordSpecificRejection()
    {
        application.Configuration["FeatureManagement:SearchController"] = "true";
        string[] routes = ["/meta/search", "/meta/databases/db/search"];
        string[] invalidQueries = ["", "?q=%20%20", "?q=" + new string('x', 401), "?scope=invalid&q=term", "?q=%3C%3E"];

        foreach (string route in routes)
        {
            foreach (string query in invalidQueries)
            {
                using HttpResponseMessage response = await client.GetAsync(route + query);
                await response.Content.ReadAsByteArrayAsync();
                Dictionary<string, object?> completed = Completion();

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
                    Assert.That(completed["error_code"], Is.EqualTo("invalid_search"));
                    Assert.That(completed["outcome"], Is.EqualTo("rejected"));
                }
                logger.Events.Clear();
            }
        }
    }

    [Test]
    public async Task SearchUnavailable_Emits503CompletionWithoutSearchText()
    {
        application.Configuration["FeatureManagement:SearchController"] = "true";
        search.Setup(instance => instance.SearchAsync(It.IsAny<string>(), It.IsAny<SearchTarget>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new SearchUnavailableException("Test backend unavailable."));

        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population");
        await response.Content.ReadAsByteArrayAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            Assert.That(Completion()["error_code"], Is.EqualTo("search_unavailable"));
            Assert.That(Completion()["search_target"], Is.EqualTo("content"));
            Assert.That(Completion().ContainsKey("search_text"), Is.False);
            Diagnostic[] failures = [.. logger.Diagnostics.Where(entry => entry.Exception is not null)];
            Assert.That(failures, Has.Length.EqualTo(1));
            Assert.That(failures.Single().Category, Is.EqualTo(typeof(SearchController).FullName));
        }
    }

    [Test]
    public async Task InvalidBinaryMetadata_LogsOnceAtErrorBoundaryWithStorageContext()
    {
        DataBaseRef database = DataBaseRef.Create("db");
        PxFileRef file = PxFileRef.ValidateAndCreate("table", database);
        DiagnosticBinaryConnector connector = new(database, application.Services.GetRequiredService<ILogger<BinaryBlobDataBaseConnector>>());
        source.Setup(instance => instance.GetMetadataCachedAsync(file, It.IsAny<CancellationToken>()))
            .Returns((PxFileRef referencedFile, CancellationToken token) => connector.ReadMetadataAsync(referencedFile, token));

        using HttpResponseMessage response = await client.GetAsync("/data/databases/db/tables/table");
        string body = await response.Content.ReadAsStringAsync();
        Diagnostic[] failures = [.. logger.Diagnostics.Where(entry => entry.Exception is not null)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
            Assert.That(Completion()["outcome"], Is.EqualTo("failed"));
            Assert.That(failures, Has.Length.EqualTo(1));
            Assert.That(failures.Single().Category, Is.EqualTo(typeof(ErrorController).FullName));
            Assert.That(failures.Single().Exception, Is.InstanceOf<InvalidDataException>());
            Assert.That(failures.Single().Exception!.InnerException, Is.InstanceOf<JsonException>());
            Assert.That(failures.Single().Exception!.Message, Does.Contain("meta/db/table_202501010000.meta.json"));
            Assert.That(failures.Single().Exception!.Message, Does.Contain("test-container"));
            Assert.That(body, Does.Not.Contain("test-container"));
            Assert.That(logger.Diagnostics.Count(entry => entry.Level >= LogLevel.Error), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task MissingBinaryData_LogsOnceAtControllerWithStorageContext()
    {
        DataBaseRef database = DataBaseRef.Create("db");
        PxFileRef file = PxFileRef.ValidateAndCreate("table", database);
        IReadOnlyMatrixMetadata metadata = TestMockMetaBuilder.GetMockMetadata();
        DiagnosticBinaryConnector connector = new(database, application.Services.GetRequiredService<ILogger<BinaryBlobDataBaseConnector>>());
        source.Setup(instance => instance.GetDataCachedAsync(file, It.IsAny<IMatrixMap>(), It.IsAny<CancellationToken>()))
            .Returns((PxFileRef referencedFile, IMatrixMap map, CancellationToken token) => connector.ReadDataAsync(referencedFile, map, metadata, token));

        using HttpResponseMessage response = await client.GetAsync("/data/databases/db/tables/table");
        string body = await response.Content.ReadAsStringAsync();
        Diagnostic[] failures = [.. logger.Diagnostics.Where(entry => entry.Exception is not null)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            Assert.That(Completion()["error_code"], Is.EqualTo("data_unavailable"));
            Assert.That(failures, Has.Length.EqualTo(1));
            Assert.That(failures.Single().Category, Is.EqualTo(typeof(DataController).FullName));
            Assert.That(failures.Single().Level, Is.EqualTo(LogLevel.Information));
            Assert.That(failures.Single().Exception, Is.InstanceOf<BinaryBlobSynchronizationException>());
            Assert.That(failures.Single().Exception!.Message, Does.Contain("test-container/bin/db/table"));
            Assert.That(body, Does.Not.Contain("test-container"));
            Assert.That(logger.Diagnostics.Where(entry => entry.Level >= LogLevel.Error), Is.Empty);
        }
    }

    [Test]
    public async Task MissingMetadataStorageFile_LogsOnceWithoutExposingStoragePath()
    {
        FileNotFoundException failure = new("Metadata blob missing from test-container.", "meta/db/table.meta.json");
        source.Setup(instance => instance.GetMetadataCachedAsync(It.IsAny<PxFileRef>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        using HttpResponseMessage response = await client.GetAsync("/meta/databases/db/tables/table");
        string body = await response.Content.ReadAsStringAsync();
        Diagnostic[] failures = [.. logger.Diagnostics.Where(entry => entry.Exception is not null)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(Completion()["operation"], Is.EqualTo("metadata"));
            Assert.That(Completion()["error_code"], Is.EqualTo("table_not_found"));
            Assert.That(failures, Has.Length.EqualTo(1));
            Assert.That(failures.Single().Category, Is.EqualTo(typeof(MetadataController).FullName));
            Assert.That(failures.Single().Exception, Is.SameAs(failure));
            Assert.That(body, Does.Not.Contain("test-container"));
            Assert.That(body, Does.Not.Contain(failure.FileName));
        }
    }

    [Test]
    public async Task MissingConnector_LogsOnceAtErrorBoundary()
    {
        using ServiceProvider provider = new ServiceCollection().BuildServiceProvider();
        DataBaseConnectorFactoryImpl factory = new(provider, application.Services.GetRequiredService<ILogger<DataBaseConnectorFactoryImpl>>());
        IReadOnlyMatrixMetadata metadata = TestMockMetaBuilder.GetMockMetadata();
        source.Setup(instance => instance.GetDataCachedAsync(It.IsAny<PxFileRef>(), It.IsAny<IMatrixMap>(), It.IsAny<CancellationToken>()))
            .Returns((PxFileRef referencedFile, IMatrixMap map, CancellationToken token) => factory.GetConnector(referencedFile.DataBase).ReadDataAsync(referencedFile, map, metadata, token));

        using HttpResponseMessage response = await client.GetAsync("/data/databases/db/tables/table");
        await response.Content.ReadAsByteArrayAsync();
        Diagnostic[] failures = [.. logger.Diagnostics.Where(entry => entry.Exception is not null)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
            Assert.That(Completion()["outcome"], Is.EqualTo("failed"));
            Assert.That(failures, Has.Length.EqualTo(1));
            Assert.That(failures.Single().Category, Is.EqualTo(typeof(ErrorController).FullName));
            Assert.That(failures.Single().Exception!.InnerException, Is.InstanceOf<InvalidOperationException>());
            Assert.That(failures.Single().Exception!.Message, Does.Contain("db"));
            Assert.That(logger.Diagnostics.Count(entry => entry.Level >= LogLevel.Error), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task InvalidSearchBackendResponse_LogsOnlyAtController()
    {
        UseLoopbackSearchBackend();

        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population");
        await response.Content.ReadAsByteArrayAsync();
        Diagnostic[] failures = [.. logger.Diagnostics.Where(entry => entry.Exception is not null)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            Assert.That(Completion()["error_code"], Is.EqualTo("search_unavailable"));
            Assert.That(backendRequests, Is.EqualTo(1));
            Assert.That(failures, Has.Length.EqualTo(1));
            Assert.That(failures.Single().Category, Is.EqualTo(typeof(SearchController).FullName));
            Assert.That(failures.Single().Exception!.Message, Is.EqualTo("Search backend returned an error."));
            Assert.That(((SearchUnavailableException)failures.Single().Exception!).StatusCode, Is.EqualTo(400));
            Assert.That(((SearchUnavailableException)failures.Single().Exception!).ErrorType, Is.EqualTo("test_error"));
            Assert.That(failures.Single().Message, Does.Contain("400").And.Contain("test_error"));
            Assert.That(failures.Single().Message, Does.Not.Contain("Test backend error."));
            Assert.That(logger.Diagnostics.Where(entry => entry.Category == typeof(LexicalElasticSearchService).FullName), Is.Empty);
            Assert.That(logger.Diagnostics.Count(entry => entry.Level >= LogLevel.Error), Is.EqualTo(1));
        }
    }

    [TestCase("{\"value\":12,\"relation\":\"eq\"}", 12L, "exact")]
    [TestCase("{\"value\":10000,\"relation\":\"gte\"}", 10000L, "lower_bound")]
    [TestCase("{\"value\":0,\"relation\":\"eq\"}", 0L, "exact")]
    [TestCase("7", 7L, "exact")]
    [TestCase(null, null, "unknown")]
    public async Task SearchBackendTotals_RealSdkMapping_PreservesObservedMeaning(string? totalJson, long? expectedTotal, string relation)
    {
        backendStatus = 200;
        backendTotal = totalJson is null ? null : JsonSerializer.Deserialize<JsonElement>(totalJson);
        UseLoopbackSearchBackend();

        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population&page=2&pageSize=10");
        await response.Content.ReadAsByteArrayAsync();
        Dictionary<string, object?> completed = Completion();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(completed["outcome"], Is.EqualTo("success"));
            Assert.That(completed.ContainsKey("total_matches"), Is.EqualTo(expectedTotal.HasValue));
            Assert.That(completed.GetValueOrDefault("total_matches"), Is.EqualTo(expectedTotal));
            Assert.That(completed["total_matches_relation"], Is.EqualTo(relation));
            Assert.That(completed["returned_matches"], Is.EqualTo(0));
            Assert.That(completed["page"], Is.EqualTo(2));
            Assert.That(completed["page_size"], Is.EqualTo(10));
            Assert.That(backendRequests, Is.EqualTo(1));
            Assert.That(logger.Diagnostics.Where(entry => entry.Level >= LogLevel.Error), Is.Empty);
        }
    }

    [TestCase("/meta/search?q=population&scope=content")]
    [TestCase("/meta/databases/db/search?q=population&scope=all")]
    public async Task LexicalSearch_UsesLexicalQueryForBothRoutes(string route)
    {
        backendStatus = 200;
        UseLoopbackSearchBackend();

        using HttpResponseMessage response = await client.GetAsync(route);
        using JsonDocument request = JsonDocument.Parse(backendRequestBody!);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(backendRequests, Is.EqualTo(1));
        Assert.That(request.RootElement.GetProperty("query").TryGetProperty(
            route.Contains("/databases/") ? "bool" : "multi_match", out _), Is.True);
    }

    [TestCase("/meta/search?q=population%20trend&scope=semantic&page=2&pageSize=10")]
    [TestCase("/meta/databases/db/search?q=population%20trend&scope=semantic")]
    public async Task SemanticSearch_UsesFixedKnnAndDatabasePrefilter(string route)
    {
        backendStatus = 200;
        UseLoopbackSearchBackend(semantic: true);

        using HttpResponseMessage response = await client.GetAsync(route);
        await response.Content.ReadAsByteArrayAsync();
        using JsonDocument body = JsonDocument.Parse(backendRequestBody!);
        JsonElement knn = body.RootElement.GetProperty("query").GetProperty("knn");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(body.RootElement.GetProperty("from").GetInt32(), Is.Zero);
            Assert.That(body.RootElement.GetProperty("size").GetInt32(), Is.EqualTo(200));
            Assert.That(knn.GetProperty("k").GetInt32(), Is.EqualTo(200));
            Assert.That(knn.GetProperty("num_candidates").GetInt32(), Is.EqualTo(400));
            Assert.That(knn.GetProperty("similarity").GetSingle(), Is.EqualTo(0.3f));
            Assert.That(knn.GetProperty("query_vector_builder").GetProperty("text_embedding").GetProperty("model_text").GetString(), Is.EqualTo("population trend"));
            Assert.That(backendRequestPath, Does.Contain("test-fi"));
            JsonElement filter = knn.GetProperty("filter").GetProperty("bool").GetProperty("should");
            JsonElement term = filter.ValueKind == JsonValueKind.Array ? filter[0] : filter;
            Assert.That(term.GetProperty("term").GetProperty("database").GetProperty("value").GetString(), Is.EqualTo("db"));
        }
    }

    [Test]
    public async Task SemanticSearch_CountsValidatedHitsBeforePaging()
    {
        backendStatus = 200;
        backendTotal = JsonSerializer.Deserialize<JsonElement>("{\"value\":200,\"relation\":\"gte\"}");
        backendHits = JsonSerializer.Deserialize<JsonElement>("""[{"_index":"test","_id":"table","_score":1,"_source":{"database":"db"}},{"_index":"test","_id":"table","_score":1,"_source":{"database":"db"}}]""");
        UseLoopbackSearchBackend(semantic: true);

        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population%20trend&scope=semantic&page=2&pageSize=1");
        string responseBody = await response.Content.ReadAsStringAsync();
        using JsonDocument responseJson = JsonDocument.Parse(responseBody);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(responseJson.RootElement.GetProperty("pagingInfo").GetProperty("totalItems").GetInt32(), Is.EqualTo(1));
            Assert.That(responseJson.RootElement.GetProperty("results").GetArrayLength(), Is.Zero);
            source.Verify(s => s.GetMetadataCachedAsync(It.IsAny<PxFileRef>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [TestCase(5, 2, 2, "eq", "/meta/search")]
    [TestCase(200, 10, 20, "gte", "/meta/databases/db/search")]
    public async Task SemanticSearch_LaterPagesReturnRankedResultsAndEnrichOnlyPage(
        int hitCount, int page, int pageSize, string relation, string route)
    {
        string[] tableIds = Enumerable.Range(1, hitCount).Select(i => $"table{i:D3}").ToArray();
        string[] expectedPage = tableIds.Skip((page - 1) * pageSize).Take(pageSize).ToArray();
        DataBaseRef database = DataBaseRef.Create("db");

        foreach (string id in tableIds)
        {
            PxFileRef file = PxFileRef.ValidateAndCreate(id, database);
            source.Setup(s => s.GetFileReferenceCachedAsync(id, database, It.IsAny<CancellationToken>()))
                .ReturnsAsync(file);
        }
        source.Setup(s => s.GetMetadataCachedAsync(It.IsAny<PxFileRef>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PxFileRef file, CancellationToken _) => TestMockMetaBuilder.GetMockMetadata(tableId: file.Id));
        backendStatus = 200;
        backendTotal = JsonSerializer.SerializeToElement(new { value = hitCount, relation });
        backendHits = JsonSerializer.SerializeToElement(tableIds.Select((id, i) => new
        {
            _index = "test",
            _id = id,
            _score = hitCount - i,
            _source = new { database = "db" }
        }));
        UseLoopbackSearchBackend(semantic: true);

        using HttpResponseMessage response = await client.GetAsync($"{route}?q=population&scope=semantic&page={page}&pageSize={pageSize}");
        using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        JsonElement paging = body.RootElement.GetProperty("pagingInfo");
        string?[] actualPage = body.RootElement.GetProperty("results").EnumerateArray()
            .Select(result => result.GetProperty("table").GetProperty("tableId").GetString()).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(paging.GetProperty("totalItems").GetInt32(), Is.EqualTo(hitCount));
            Assert.That(paging.GetProperty("currentPage").GetInt32(), Is.EqualTo(page));
            Assert.That(paging.GetProperty("pageSize").GetInt32(), Is.EqualTo(pageSize));
            Assert.That(actualPage, Is.EqualTo(expectedPage));
            source.Verify(s => s.GetMetadataCachedAsync(It.IsAny<PxFileRef>(), It.IsAny<CancellationToken>()), Times.Exactly(expectedPage.Length));
            source.Verify(s => s.GetMetadataCachedAsync(It.Is<PxFileRef>(file => !expectedPage.Contains(file.Id)), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public async Task SemanticSearch_EmptyBoundedRankingReportsZero()
    {
        backendStatus = 200;
        backendTotal = JsonSerializer.Deserialize<JsonElement>("""{"value":200,"relation":"gte"}""");
        UseLoopbackSearchBackend(semantic: true);
        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population%20trend&scope=semantic");
        using JsonDocument result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(result.RootElement.GetProperty("pagingInfo").GetProperty("totalItems").GetInt32(), Is.Zero);
        Assert.That(result.RootElement.GetProperty("results").GetArrayLength(), Is.Zero);
    }

    [Test]
    public async Task SemanticSearch_PageBeyondWindow_ReturnsBadRequestWithoutCallingBackend()
    {
        UseLoopbackSearchBackend(semantic: true);

        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population%20trend&scope=semantic&page=11&pageSize=20");
        string body = await response.Content.ReadAsStringAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(body, Does.Contain("200"));
            Assert.That(backendRequests, Is.Zero);
            Assert.That(Completion()["error_code"], Is.EqualTo("invalid_paging"));
        }
    }

    [Test]
    public async Task SemanticSearch_TimedOutResponseReturnsUnavailable()
    {
        backendStatus = 200;
        backendTimedOut = true;
        UseLoopbackSearchBackend(semantic: true);
        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population%20trend&scope=semantic");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [TestCase("/meta/search?q=test&scope=semantic")]
    [TestCase("/meta/databases/db/search?q=test&scope=semantic")]
    public async Task SemanticSearch_WhenDisabledReturnsUnavailableWithoutCallingBackend(string route)
    {
        UseLoopbackSearchBackend();
        using HttpResponseMessage response = await client.GetAsync(route);
        string body = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(body, Does.Contain("Semantic search is disabled"));
        Assert.That(backendRequests, Is.Zero);
    }

    [Test]
    public async Task SemanticSearch_GlobalRequestWithoutDatabasesReturnsUnavailable()
    {
        source.Setup(s => s.GetAllDataBaseReferences()).Returns([]);
        UseLoopbackSearchBackend(semantic: true);
        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=test&scope=semantic");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(backendRequests, Is.Zero);
    }

    [Test]
    public async Task SemanticSearch_GlobalRequestPrefiltersAllConfiguredDatabases()
    {
        backendStatus = 200;
        source.Setup(s => s.GetAllDataBaseReferences()).Returns([DataBaseRef.Create("db"), DataBaseRef.Create("other")]);
        UseLoopbackSearchBackend(semantic: true);
        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=test&scope=semantic");
        await response.Content.ReadAsByteArrayAsync();
        using JsonDocument request = JsonDocument.Parse(backendRequestBody!);
        JsonElement choices = request.RootElement.GetProperty("query").GetProperty("knn").GetProperty("filter").GetProperty("bool").GetProperty("should");
        string?[] databases = choices.EnumerateArray().Select(c => c.GetProperty("term").GetProperty("database").GetProperty("value").GetString()).ToArray();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(databases, Is.EquivalentTo(new[] { "db", "other" }));
    }

    [TestCase("/meta/search?q=test&scope=semantic&lang=sv", "test-sv")]
    [TestCase("/meta/databases/other/search?q=test&scope=semantic&lang=fi", "test-fi")]
    public async Task SemanticSearch_UsesLanguageIndexForConfiguredDatabase(string route, string index)
    {
        source.Setup(s => s.GetDataBaseReference("other")).Returns(DataBaseRef.Create("other"));
        backendStatus = 200;
        UseLoopbackSearchBackend(semantic: true);
        using HttpResponseMessage response = await client.GetAsync(route);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(backendRequestPath, Does.Contain(index));
    }

    [Test]
    public async Task SemanticSearch_BackendErrorDoesNotFallBackToLexical()
    {
        UseLoopbackSearchBackend(semantic: true);
        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=test&scope=semantic");
        using JsonDocument request = JsonDocument.Parse(backendRequestBody!);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(backendRequests, Is.EqualTo(1));
        Assert.That(request.RootElement.GetProperty("query").TryGetProperty("knn", out _), Is.True);
    }

    [Test]
    public async Task SemanticSearch_FailedShardReturnsUnavailable()
    {
        backendStatus = 200;
        backendFailedShard = true;
        UseLoopbackSearchBackend(semantic: true);
        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population%20trend&scope=semantic");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [Test]
    public async Task SemanticSearch_OnlyMissingTablesReturnsEmptyResults()
    {
        backendStatus = 200;
        backendHits = JsonSerializer.Deserialize<JsonElement>("""[{"_index":"test","_id":"missing","_score":1,"_source":{"database":"db"}}]""");
        UseLoopbackSearchBackend(semantic: true);
        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population%20trend&scope=semantic");
        using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(body.RootElement.GetProperty("pagingInfo").GetProperty("totalItems").GetInt32(), Is.Zero);
        Assert.That(body.RootElement.GetProperty("results").GetArrayLength(), Is.Zero);
        Assert.That(logger.Diagnostics.Count(entry => entry.Level == LogLevel.Warning &&
            entry.Category == typeof(SemanticElasticSearchService).FullName), Is.EqualTo(1));
        source.Verify(s => s.GetMetadataCachedAsync(It.IsAny<PxFileRef>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestCase("/meta/search")]
    [TestCase("/meta/databases/db/search")]
    public async Task SemanticSearch_SkipsMissingTablesBeforeDeduplicationAndPaging(string route)
    {
        DataBaseRef database = DataBaseRef.Create("db");
        PxFileRef table2 = PxFileRef.ValidateAndCreate("table2", database);
        source.Setup(s => s.GetFileReferenceCachedAsync("table2", database, It.IsAny<CancellationToken>())).ReturnsAsync(table2);
        source.Setup(s => s.GetMetadataCachedAsync(table2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestMockMetaBuilder.GetMockMetadata(tableId: "table2"));
        backendStatus = 200;
        backendHits = JsonSerializer.Deserialize<JsonElement>("""[{"_index":"test","_id":"missing1","_score":6,"_source":{"database":"db"}},{"_index":"test","_id":"table","_score":5,"_source":{"database":"db"}},{"_index":"test","_id":"missing2","_score":4,"_source":{"database":"db"}},{"_index":"test","_id":"table2","_score":3,"_source":{"database":"db"}},{"_index":"test","_id":"table","_score":2,"_source":{"database":"db"}},{"_index":"test","_id":"missing3","_score":1,"_source":{"database":"db"}}]""");
        UseLoopbackSearchBackend(semantic: true);

        using HttpResponseMessage response = await client.GetAsync($"{route}?q=population&scope=semantic&page=2&pageSize=1");
        using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(body.RootElement.GetProperty("pagingInfo").GetProperty("totalItems").GetInt32(), Is.EqualTo(2));
        JsonElement results = body.RootElement.GetProperty("results");
        Assert.That(results.GetArrayLength(), Is.EqualTo(1));
        Assert.That(results[0].GetProperty("table").GetProperty("tableId").GetString(), Is.EqualTo("table2"));
        Assert.That(logger.Diagnostics.Count(entry => entry.Level == LogLevel.Warning &&
            entry.Category == typeof(SemanticElasticSearchService).FullName), Is.EqualTo(1));
        source.Verify(s => s.GetMetadataCachedAsync(It.IsAny<PxFileRef>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task SemanticSearch_BrokenTableStillReturnsInternalServerError()
    {
        DataBaseRef database = DataBaseRef.Create("db");
        PxFileRef file = PxFileRef.ValidateAndCreate("table", database);
        source.Setup(s => s.GetMetadataCachedAsync(file, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Broken metadata"));
        backendStatus = 200;
        backendHits = JsonSerializer.Deserialize<JsonElement>("""[{"_index":"test","_id":"missing","_score":2,"_source":{"database":"db"}},{"_index":"test","_id":"table","_score":1,"_source":{"database":"db"}}]""");
        UseLoopbackSearchBackend(semantic: true);

        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population&scope=semantic");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        source.Verify(s => s.GetMetadataCachedAsync(file, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task SemanticSearch_TableLookupFailureStillReturnsInternalServerError()
    {
        DataBaseRef database = DataBaseRef.Create("db");
        source.Setup(s => s.GetFileReferenceCachedAsync("table", database, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Table lookup failed"));
        backendStatus = 200;
        backendHits = JsonSerializer.Deserialize<JsonElement>("""[{"_index":"test","_id":"table","_score":1,"_source":{"database":"db"}}]""");
        UseLoopbackSearchBackend(semantic: true);

        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population&scope=semantic");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
    }

    [TestCase("/meta/search?q=population&scope=semantic", "unknown")]
    [TestCase("/meta/databases/db/search?q=population&scope=semantic", "unknown")]
    [TestCase("/meta/search?q=population&scope=semantic", "")]
    [TestCase("/meta/databases/db/search?q=population&scope=semantic", "")]
    public async Task SemanticSearch_UnknownDatabaseHitReturnsServiceUnavailable(string route, string database)
    {
        backendStatus = 200;
        backendHits = JsonSerializer.SerializeToElement(new[]
        {
            new
            {
                _index = "test",
                _id = "table",
                _score = 1,
                _source = new { database }
            }
        });
        UseLoopbackSearchBackend(semantic: true);

        using HttpResponseMessage response = await client.GetAsync(route);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        Assert.That(await response.Content.ReadAsStringAsync(), Does.Contain("Search is temporarily unavailable."));
    }

    [Test]
    public async Task SemanticSearch_CustomLimitsAndDisabledSimilarityAreSent()
    {
        backendStatus = 200;
        UseLoopbackSearchBackend(semantic: true, similarity: null, k: 100, numCandidates: 300, maxResults: 75, trackTotalHits: 80);
        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population%20trend&scope=semantic");
        await response.Content.ReadAsByteArrayAsync();
        using JsonDocument body = JsonDocument.Parse(backendRequestBody!);
        JsonElement knn = body.RootElement.GetProperty("query").GetProperty("knn");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(body.RootElement.GetProperty("size").GetInt32(), Is.EqualTo(75));
        Assert.That(body.RootElement.GetProperty("track_total_hits").GetInt32(), Is.EqualTo(80));
        Assert.That(knn.GetProperty("k").GetInt32(), Is.EqualTo(100));
        Assert.That(knn.GetProperty("num_candidates").GetInt32(), Is.EqualTo(300));
        Assert.That(knn.TryGetProperty("similarity", out _), Is.False);
    }

    [Test]
    public async Task SemanticSearch_EnrichesOnlySelectedResultAndPreservesHighlight()
    {
        backendStatus = 200;
        backendHits = JsonSerializer.Deserialize<JsonElement>("""[{"_index":"test","_id":"table","_score":1,"_source":{"database":"db"},"highlight":{"title":["<em>Population</em>"]}}]""");
        UseLoopbackSearchBackend(semantic: true);
        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population%20trend&scope=semantic");
        using JsonDocument body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(body.RootElement.GetProperty("query").GetProperty("target").GetString(), Is.EqualTo("Semantic"));
        Assert.That(body.RootElement.GetProperty("pagingInfo").GetProperty("totalItems").GetInt32(), Is.EqualTo(1));
        Assert.That(body.RootElement.GetProperty("results")[0].GetProperty("matches")[0].GetProperty("matchedText").GetString(), Is.EqualTo("<em>Population</em>"));
        source.Verify(s => s.GetMetadataCachedAsync(It.IsAny<PxFileRef>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task SemanticScope_TableIdStillUsesKnn()
    {
        backendStatus = 200;
        UseLoopbackSearchBackend(semantic: true);
        using HttpResponseMessage response = await client.GetAsync("/meta/databases/db/search?q=table&scope=semantic");
        await response.Content.ReadAsByteArrayAsync();
        using JsonDocument request = JsonDocument.Parse(backendRequestBody!);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(request.RootElement.GetProperty("query").TryGetProperty("knn", out _), Is.True);
        Assert.That(request.RootElement.GetProperty("query").TryGetProperty("ids", out _), Is.False);
    }

    [Test]
    public async Task SemanticScope_TableIdRejectsTimedOutResults()
    {
        backendStatus = 200;
        backendTimedOut = true;
        UseLoopbackSearchBackend(semantic: true);
        using HttpResponseMessage response = await client.GetAsync("/meta/databases/db/search?q=table&scope=semantic");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [TestCase("content", "title", false)]
    [TestCase("content", "title", true)]
    [TestCase("dimension", "classificatory_variable_names", true)]
    [TestCase("value", "classificatory_variable_values", true)]
    [TestCase("geo", "geo_variable_values", true)]
    [TestCase("all", "geo_variable_values", true)]
    public async Task ExistingScopes_RemainLexical(string scope, string expectedField, bool semanticEnabled)
    {
        backendStatus = 200;
        UseLoopbackSearchBackend(semantic: semanticEnabled);

        using HttpResponseMessage response = await client.GetAsync($"/meta/search?q=term&scope={scope}");
        await response.Content.ReadAsByteArrayAsync();
        using JsonDocument body = JsonDocument.Parse(backendRequestBody!);
        JsonElement multiMatch = body.RootElement.GetProperty("query").GetProperty("multi_match");
        JsonElement lexicalFields = multiMatch.GetProperty("fields");
        IEnumerable<string?> fieldNames = lexicalFields.ValueKind == JsonValueKind.Array
            ? lexicalFields.EnumerateArray().Select(field => field.GetString())
            : [lexicalFields.GetString()];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(body.RootElement.TryGetProperty("retriever", out _), Is.False);
            Assert.That(backendRequestPath, Does.Contain("test-fi"));
            Assert.That(fieldNames, Does.Contain(expectedField));
        }
    }

    [Test]
    public async Task DefaultScope_UsesLexicalContentEvenWhenSemanticSearchIsEnabled()
    {
        backendStatus = 200;
        UseLoopbackSearchBackend(semantic: true);
        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population");
        using JsonDocument result = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        using JsonDocument request = JsonDocument.Parse(backendRequestBody!);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(result.RootElement.GetProperty("query").GetProperty("target").GetString(), Is.EqualTo("Content"));
        Assert.That(request.RootElement.GetProperty("query").TryGetProperty("multi_match", out _), Is.True);
        Assert.That(backendRequestPath, Does.Contain("test-fi"));
    }

    [Test]
    public async Task LexicalSearch_DoesNotUseSemanticPagingLimit()
    {
        backendStatus = 200;
        backendTotal = JsonSerializer.Deserialize<JsonElement>("{\"value\":2500,\"relation\":\"eq\"}");
        UseLoopbackSearchBackend();

        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=term&scope=geo&page=101&pageSize=20");
        using JsonDocument responseJson = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        using JsonDocument request = JsonDocument.Parse(backendRequestBody!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(request.RootElement.GetProperty("from").GetInt32(), Is.EqualTo(2000));
            Assert.That(responseJson.RootElement.GetProperty("pagingInfo").GetProperty("totalItems").GetInt32(), Is.EqualTo(2500));
        }
    }

    [Test]
    public async Task MalformedSearchBackendResponse_PreservesSdkTransportException()
    {
        backendStatus = 200;
        malformedBackendResponse = true;
        UseLoopbackSearchBackend();

        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population");
        string body = await response.Content.ReadAsStringAsync();
        Diagnostic failure = logger.Diagnostics.Single(entry => entry.Exception is not null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            Assert.That(failure.Exception, Is.TypeOf<SearchUnavailableException>());
            Assert.That(failure.Exception!.InnerException, Is.Not.Null);
            Assert.That(failure.Category, Is.EqualTo(typeof(SearchController).FullName));
            Assert.That(JsonSerializer.Deserialize<string>(body), Is.EqualTo("Search is temporarily unavailable."));
            Assert.That(Completion()["error_code"], Is.EqualTo("search_unavailable"));
            Assert.That(backendRequests, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task SearchBackendErrorType_IsBoundedAndSanitized()
    {
        backendErrorType = new string('a', 140) + "\r\nforged";
        UseLoopbackSearchBackend();

        using HttpResponseMessage response = await client.GetAsync("/meta/search?q=population");
        await response.Content.ReadAsByteArrayAsync();
        Diagnostic failure = logger.Diagnostics.Single(entry => entry.Exception is not null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            Assert.That(((SearchUnavailableException)failure.Exception!).ErrorType, Is.EqualTo(new string('a', 128)));
            Assert.That(failure.Message, Does.Not.Contain("\r").And.Not.Contain("\n").And.Not.Contain("forged"));
        }
    }

    private void UseLoopbackSearchBackend(bool semantic = false, string? similarity = "0.30", int k = 200, int numCandidates = 400, int maxResults = 200, int trackTotalHits = 200)
    {
        application.Configuration["FeatureManagement:SearchController"] = "true";
        Dictionary<string, string?> values = new()
        {
            ["Search:IndexPrefix"] = "test",
            ["Search:SemanticEnabled"] = semantic.ToString(),
            ["Search:Semantic:Similarity"] = semantic ? similarity : null,
            ["Search:Semantic:K"] = k.ToString(),
            ["Search:Semantic:NumCandidates"] = numCandidates.ToString(),
            ["Search:Semantic:MaximumPageableResults"] = maxResults.ToString(),
            ["Search:Semantic:TrackTotalHits"] = trackTotalHits.ToString()
        };
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        ElasticsearchClientSettings settings = new ElasticsearchClientSettings(new Uri(client.BaseAddress!, "test-elasticsearch/")).MaximumRetries(0).DisableAutomaticProxyDetection();
        ElasticsearchClient elasticClient = new(settings);
        SearchConfig searchConfig = new(configuration.GetSection("Search"));
        SearchService backend = new(new LexicalElasticSearchService(elasticClient, searchConfig),
            new SemanticElasticSearchService(elasticClient, searchConfig, source.Object,
                application.Services.GetRequiredService<ILogger<SemanticElasticSearchService>>()));
        search.Setup(instance => instance.SearchAsync(It.IsAny<string>(), It.IsAny<SearchTarget>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((string query, SearchTarget target, string language, int page, int pageSize, CancellationToken token) => backend.SearchAsync(query, target, language, page, pageSize, token));
        search.Setup(instance => instance.SearchDatabaseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<SearchTarget>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((string database, string query, SearchTarget target, string language, int page, int pageSize, CancellationToken token) => backend.SearchDatabaseAsync(database, query, target, language, page, pageSize, token));
    }

    private sealed class DiagnosticBinaryConnector(DataBaseRef database, ILogger<BinaryBlobDataBaseConnector> connectorLogger)
        : BinaryBlobDataBaseConnector(database, "test-container", null!, connectorLogger)
    {
        internal override Task<IReadOnlyList<BlobListItem>> GetBlobItemsAsync(string prefix, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<BlobListItem>>([new("meta/db/table_202501010000.meta.json", "\"etag\"")]);

        internal override Task<Stream> OpenBlobReadStreamAsync(string blobName, CancellationToken ct = default)
            => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes("{")));

        internal override Task<bool> BlobExistsAsync(string blobName, CancellationToken ct = default)
            => Task.FromResult(false);
    }

    private sealed class FailingJsonStatConverter : JsonConverter<JsonStat2>
    {
        public bool Fail { get; set; }
        public override JsonStat2? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, JsonStat2 value, JsonSerializerOptions options)
        {
            if (Fail) throw new JsonException("Test serialization failed.");
            JsonSerializer.Serialize(writer, value, GlobalJsonConverterOptions.Default);
        }
    }

    private Dictionary<string, object?> Completion()
    {
        Assert.That(logger.Events.Count, Is.EqualTo(1));
        return logger.Events.Single();
    }

    private sealed record Diagnostic(string Category, LogLevel Level, string Message, Exception? Exception, Dictionary<string, object?> Scope);

    private sealed class CompletionLogger : ILogger<QueryCompletionMiddleware>, ILoggerProvider
    {
        private readonly LoggerExternalScopeProvider scopes = new();

        public ConcurrentQueue<Dictionary<string, object?>> Events { get; } = new();
        public ConcurrentQueue<Diagnostic> Diagnostics { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CategoryLogger(categoryName, this);
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => scopes.Push(state);
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Capture(typeof(QueryCompletionMiddleware).FullName!, logLevel, eventId, state, exception, formatter);

        private void Capture<TState>(string categoryName, LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (eventId.Name == "query_completed" && state is IEnumerable<KeyValuePair<string, object?>> properties)
                Events.Enqueue(properties.ToDictionary());
            else if (categoryName.StartsWith("PxApi.", StringComparison.Ordinal))
            {
                Dictionary<string, object?> scope = [];
                scopes.ForEachScope((state, captured) =>
                {
                    if (state is IEnumerable<KeyValuePair<string, object?>> values)
                        foreach (KeyValuePair<string, object?> value in values) captured[value.Key] = value.Value;
                }, scope);
                Diagnostics.Enqueue(new Diagnostic(categoryName, logLevel, formatter(state, exception), exception, scope));
            }
        }

        private sealed class CategoryLogger(string categoryName, CompletionLogger owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner.scopes.Push(state);
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => owner.Capture(categoryName, logLevel, eventId, state, exception, formatter);
        }
    }
}