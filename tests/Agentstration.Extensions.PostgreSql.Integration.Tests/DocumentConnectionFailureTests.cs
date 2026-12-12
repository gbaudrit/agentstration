using System.Net;
using System.Net.Sockets;
using Agentstration.Asc.Abstractions;
using Agentstration.Extensions.PostgreSql;
using Npgsql;

namespace Agentstration.Extensions.PostgreSql.Tests;

[TestClass]
public sealed class DocumentConnectionFailureTests
{
    [TestMethod]
    public async Task MissingDatabaseIsAConfigurationFailureWithoutLeakingConnectionValues()
    {
        var configured = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_ASC_POSTGRES");
        if (string.IsNullOrEmpty(configured)) Assert.Inconclusive("The disposable PostgreSQL test connection is required.");
        var connection = new NpgsqlConnectionStringBuilder(configured)
        { Database = $"private_missing_{Guid.NewGuid():N}", Pooling = false };
        var provider = new PostgreSqlDocumentProvider(connection.ConnectionString, DocumentConformanceTests.Schema);

        var error = await Assert.ThrowsAsync<AscException>(() => provider.InitializeAsync(default));

        Assert.AreEqual("backend_database_missing", error.Code);
        Assert.AreEqual(AscProviderFailureKind.Rejected, error.ProviderFailure);
        Assert.DoesNotContain(connection.Database!, error.ToString());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ClosedDatabasePortRetainsConnectionRefusalWithoutConnectionValues(bool initialize)
    {
        using var reserved = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0)); // Reserved but not listening: deterministic refusal, no database required.
        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)reserved.LocalEndPoint!).Port,
            Database = "PRIVATE_DATABASE",
            Username = "PRIVATE_USER",
            Password = "PRIVATE_PASSWORD",
            SslMode = SslMode.Disable,
            Timeout = 1,
            Pooling = false
        };
        var provider = new PostgreSqlDocumentProvider(connection.ConnectionString, DocumentConformanceTests.Schema);
        var error = await Assert.ThrowsAsync<AscException>(async () =>
        {
            if (initialize) await provider.InitializeAsync(default);
            else
            {
                await using var host = await DocumentConformanceTests.Host.StartAsync(postgres: false, fixture: provider);
                _ = await host.Client.GetAsync(new("get", "document"));
            }
        });
        Assert.AreEqual("backend_connection_refused", error.Code);
        Assert.AreEqual(AscProviderFailureKind.Unavailable, error.ProviderFailure);
        Assert.Contains("PostgreSQL refused the connection", error.Message);
        Assert.DoesNotContain("PRIVATE", error.ToString());
        Assert.DoesNotContain("127.0.0.1", error.ToString());
    }
}
