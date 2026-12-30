using Elastic.Clients.Elasticsearch;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PxApi.Configuration;
using PxApi.Services;
using PxApi.Services.Search;
using PxApi.UnitTests.Utils;
using System.Text;

namespace PxApi.UnitTests.ConfigurationTests
{
    [TestFixture]
    public class AppSettingsTests
    {
        [Test]
        public void SearchConfig_SemanticValuesBindAndValidate()
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Search:SemanticEnabled"] = "true",
                ["Search:Semantic:K"] = "150",
                ["Search:Semantic:NumCandidates"] = "300",
                ["Search:Semantic:MaximumPageableResults"] = "100",
                ["Search:Semantic:TrackTotalHits"] = "100",
                ["Search:Semantic:Similarity"] = "0.30"
            }).Build();
            SearchConfig config = new(configuration.GetSection("Search"));
            config.Validate();
            Assert.That(config.SemanticEnabled, Is.True);
            Assert.That(config.K, Is.EqualTo(150));
            Assert.That(config.NumCandidates, Is.EqualTo(300));
            Assert.That(config.MaximumPageableResults, Is.EqualTo(100));
            Assert.That(config.TrackTotalHits, Is.EqualTo(100));
            Assert.That(config.Similarity, Is.EqualTo(0.30));
        }

        [TestCase("Search:Semantic:K", "0")]
        [TestCase("Search:Semantic:NumCandidates", "199")]
        [TestCase("Search:Semantic:MaximumPageableResults", "201")]
        [TestCase("Search:Semantic:TrackTotalHits", "0")]
        [TestCase("Search:Semantic:Similarity", "1.1")]
        public void SearchConfig_InvalidSemanticValuesAreRejected(string key, string value)
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();
            SearchConfig config = new(configuration.GetSection("Search"));
            Assert.Throws<InvalidOperationException>(config.Validate);
        }

        [TestCase("K", "150")]
        [TestCase("NumCandidates", "300")]
        [TestCase("MaximumPageableResults", "100")]
        [TestCase("TrackTotalHits", "100")]
        [TestCase("Similarity", "0.30")]
        public void SearchConfig_RejectsFlatSemanticValues(string key, string value)
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [$"Search:{key}"] = value }).Build();
            SearchConfig config = new(configuration.GetSection("Search"));

            var error = Assert.Throws<InvalidOperationException>(config.Validate);
            Assert.That(error!.Message, Does.Contain($"Search:Semantic:{key}"));
        }

        [Test]
        public void SearchConfig_DefaultsToDisabledSemanticSearchAndNoSimilarity()
        {
            IConfiguration configuration = new ConfigurationBuilder().Build();
            SearchConfig config = new(configuration.GetSection("Search"));
            config.Validate();
            Assert.That(config.SemanticEnabled, Is.False);
            Assert.That(config.Similarity, Is.Null);
        }

        [Test]
        public void SearchConfig_WhenEndpointUrlProvided_LoadsServerlessEndpoint()
        {
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Search:EndpointUrl"] = "https://search.example.test",
                    ["Search:IndexPrefix"] = "px"
                })
                .Build();

            SearchConfig searchConfig = new(configuration.GetSection("Search"));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(searchConfig.EndpointUrl, Is.EqualTo("https://search.example.test"));
                Assert.That(searchConfig.IndexPrefix, Is.EqualTo("px"));
            }
        }

        [Test]
        public void AppSettings_WhenCacheConfigurationProvided_ShouldLoadCacheSettings()
        {
            // Arrange
            const long expectedCacheSize = 134217728; // 128 MB
            Dictionary<string, string?> configData = TestConfigFactory.Merge(
                TestConfigFactory.Base(),
                TestConfigFactory.MountedDb(0, "TestDb", "datasource/root/"),
                new Dictionary<string, string?>
                {
                    ["Cache:MaxSizeBytes"] = expectedCacheSize.ToString(),
                    ["Cache:DefaultDataCellSize"] = "32",
                    ["Cache:DefaultUpdateTaskSize"] = "100",
                    ["Cache:DefaultFileListSize"] = "500000",
                    ["Cache:DefaultMetaSize"] = "300000",
                    ["Cache:DefaultAliasSize"] = "128"
                }
            );
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(configData)
                .Build();

            // Act
            AppSettings.Load(configuration);

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(AppSettings.Active.Cache.MaxSizeBytes, Is.EqualTo(expectedCacheSize));
                Assert.That(AppSettings.Active.Cache.DefaultDataCellSize, Is.EqualTo(32));
                Assert.That(AppSettings.Active.Cache.DefaultUpdateTaskSize, Is.EqualTo(100));
                Assert.That(AppSettings.Active.Cache.DefaultFileListSize, Is.EqualTo(500000));
                Assert.That(AppSettings.Active.Cache.DefaultMetaSize, Is.EqualTo(300000));
                Assert.That(AppSettings.Active.Cache.DefaultAliasSize, Is.EqualTo(128));
            }
        }

        [Test]
        public void AppSettings_WhenCacheConfigurationNotProvided_ShouldUseDefaultCacheSize()
        {
            // Arrange
            Dictionary<string, string?> configData = TestConfigFactory.Merge(
                TestConfigFactory.Base(),
                TestConfigFactory.MountedDb(0, "TestDb", "datasource/root/")
            );
            IConfiguration configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(configData)
                .Build();

            // Act
            AppSettings.Load(configuration);

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(AppSettings.Active.Cache.MaxSizeBytes, Is.EqualTo(524288000)); // 512 MB default
                Assert.That(AppSettings.Active.Cache.DefaultDataCellSize, Is.EqualTo(16));
                Assert.That(AppSettings.Active.Cache.DefaultUpdateTaskSize, Is.EqualTo(50));
                Assert.That(AppSettings.Active.Cache.DefaultFileListSize, Is.EqualTo(350000));
                Assert.That(AppSettings.Active.Cache.DefaultMetaSize, Is.EqualTo(200000));
                Assert.That(AppSettings.Active.Cache.DefaultAliasSize, Is.EqualTo(256));
            }
        }

        [TestFixture]
        [NonParallelizable]
        public class SearchStartupTests
        {
            private const string ApiKeyVariable = "SEARCH_API_KEY";
            private string? previousApiKey;

            [SetUp]
            public void SetUp()
            {
                previousApiKey = Environment.GetEnvironmentVariable(ApiKeyVariable);
                Environment.SetEnvironmentVariable(ApiKeyVariable, "synthetic-test-key");
            }

            [TearDown]
            public void TearDown()
            {
                Environment.SetEnvironmentVariable(ApiKeyVariable, null);
                try
                {
                    TestConfigFactory.BuildAndLoad(TestConfigFactory.Base());
                }
                finally
                {
                    Environment.SetEnvironmentVariable(ApiKeyVariable, previousApiKey);
                }
            }

            [TestCase(true)]
            [TestCase(false)]
            public void AddServices_WithValidSearchConnection_RegistersElasticsearch(bool useEndpoint)
            {
                string cloudId = "test:" + Convert.ToBase64String(Encoding.UTF8.GetBytes("example.test$node$kibana"));
                LoadSearchSettings(useEndpoint ? "" : cloudId, useEndpoint ? "https://search.example.test" : "", "px");
                ServiceCollection services = new();
                services.AddLogging();

                Program.AddServices(services);

                ElasticsearchClient client = (ElasticsearchClient)services.Single(s => s.ServiceType == typeof(ElasticsearchClient)).ImplementationInstance!;
                var authentication = client.Transport.Configuration.Authentication;
                Assert.That(authentication, Is.Not.Null);
                Assert.That(authentication.TryGetAuthorizationParameters(out string? apiKey), Is.True);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(services.Single(s => s.ServiceType == typeof(ISearchService)).ImplementationType,
                        Is.EqualTo(typeof(SearchService)));
                    Assert.That(services.Single(s => s.ServiceType == typeof(LexicalElasticSearchService)).Lifetime, Is.EqualTo(ServiceLifetime.Scoped));
                    Assert.That(services.Single(s => s.ServiceType == typeof(SemanticElasticSearchService)).Lifetime, Is.EqualTo(ServiceLifetime.Scoped));
                    Assert.That(client.Transport.Configuration.NodePool.Nodes.Single().Uri,
                        Is.EqualTo(new Uri(useEndpoint ? "https://search.example.test" : "https://node.example.test:443")));
                    Assert.That(authentication.AuthScheme, Is.EqualTo("ApiKey"));
                    Assert.That(apiKey, Is.EqualTo("synthetic-test-key"));
                }
                using ServiceProvider provider = services.BuildServiceProvider();
                using IServiceScope scope = provider.CreateScope();
                ISearchService searchService = scope.ServiceProvider.GetRequiredService<ISearchService>();
                Assert.That(searchService, Is.TypeOf<SearchService>());
                Assert.ThrowsAsync<PxApi.Exceptions.SemanticSearchDisabledException>(
                    async () => await searchService.SearchAsync("test", PxApi.Models.Search.SearchTarget.Semantic, "fi", 1, 20, CancellationToken.None));
            }

            [Test]
            public void AddServices_LexicalSearchResolvesWithoutCachedDataSource()
            {
                LoadSearchSettings("", "https://search.example.test", "px");
                ServiceCollection services = new();
                services.AddLogging();
                Program.AddServices(services);
                services.Remove(services.Single(s => s.ServiceType == typeof(PxApi.Caching.ICachedDataSource)));

                using ServiceProvider provider = services.BuildServiceProvider();
                using IServiceScope scope = provider.CreateScope();
                Assert.That(scope.ServiceProvider.GetRequiredService<LexicalElasticSearchService>(), Is.Not.Null);
            }

            [TestCase("", "", "px", "Exactly one of CloudId or EndpointUrl")]
            [TestCase("configured", "https://search.example.test", "px", "Exactly one of CloudId or EndpointUrl")]
            [TestCase("", "https://search.example.test", "", "IndexPrefix")]
            [TestCase("", "not-a-url", "px", "absolute HTTP or HTTPS URL")]
            [TestCase("", "ftp://search.example.test", "px", "absolute HTTP or HTTPS URL")]
            public void AddServices_WithInvalidSearchConnection_RejectsConfiguration(
                string cloudId, string endpoint, string indexPrefix, string expectedMessage)
            {
                LoadSearchSettings(cloudId, endpoint, indexPrefix);

                InvalidOperationException? exception = Assert.Throws<InvalidOperationException>(
                    () => Program.AddServices(new ServiceCollection()));

                Assert.That(exception!.Message, Does.Contain(expectedMessage));
            }

            [Test]
            public void AddServices_WithoutApiKey_RejectsSearchConfiguration()
            {
                Environment.SetEnvironmentVariable(ApiKeyVariable, null);
                LoadSearchSettings("", "https://search.example.test", "px");

                InvalidOperationException? exception = Assert.Throws<InvalidOperationException>(
                    () => Program.AddServices(new ServiceCollection()));

                Assert.That(exception!.Message, Does.Contain(ApiKeyVariable));
            }

            private static void LoadSearchSettings(string cloudId, string endpoint, string indexPrefix)
            {
                Dictionary<string, string?> settings = TestConfigFactory.Base();
                settings["FeatureManagement:SearchController"] = "true";
                settings["Search:CloudId"] = cloudId;
                settings["Search:EndpointUrl"] = endpoint;
                settings["Search:IndexPrefix"] = indexPrefix;
                TestConfigFactory.BuildAndLoad(settings);
            }
        }
    }
}