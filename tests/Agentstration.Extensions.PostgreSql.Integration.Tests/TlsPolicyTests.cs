using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Agentstration.Extensions.PostgreSql.Tests;

[TestClass]
public sealed class TlsPolicyTests
{
    [TestMethod]
    public void InvalidHostPatternsAreRejectedByTheRegisteredOptionsBoundary()
    {
        foreach (var host in new[] { "*", "*.example.com", "postgres:5432", "https://database.example.com", "../outside" })
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["PostgreSqlDocuments:AllowedClients:0"] = "public-disposable-test-client",
                ["PostgreSqlDocuments:AllowedHostsWithoutTls:0"] = host
            }).Build();
            var services = new ServiceCollection();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddLogging();
            services.AddPostgreSqlDocuments(configuration);
            using var provider = services.BuildServiceProvider();
            Assert.Throws<OptionsValidationException>(() => { _ = provider.GetRequiredService<IOptions<PostgreSqlOptions>>().Value; });
        }
    }
}
