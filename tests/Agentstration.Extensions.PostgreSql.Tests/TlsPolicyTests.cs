namespace Agentstration.Extensions.PostgreSql.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class TlsPolicyTests
{
    [TestMethod]
    public void TlsRemainsRequiredByDefaultForLocalAndRemoteHosts()
    {
        var options = new PostgreSqlOptions();
        foreach (var host in new[] { "localhost", "127.0.0.1", "::1", "postgres-documents", "database.example.com" })
        {
            Assert.IsFalse(options.AllowsUnencryptedConnection(host));
        }
    }

    [TestMethod]
    public void LegacyLoopbackFlagDoesNotAuthorizeContainerOrRemoteHosts()
    {
        var options = new PostgreSqlOptions { AllowLoopbackWithoutTls = true };
        foreach (var host in new[] { "localhost", "127.0.0.1", "::1" })
        {
            Assert.IsTrue(options.AllowsUnencryptedConnection(host));
        }
        Assert.IsFalse(options.AllowsUnencryptedConnection("postgres-documents"));
        Assert.IsFalse(options.AllowsUnencryptedConnection("database.example.com"));
    }

    [TestMethod]
    public void ExplicitHostOptInMatchesOnlyThatExactHostIgnoringDnsCase()
    {
        var options = new PostgreSqlOptions { AllowedHostsWithoutTls = ["postgres-documents"] };
        Assert.IsTrue(options.AllowsUnencryptedConnection("POSTGRES-DOCUMENTS"));
        foreach (var host in new[] { "localhost", "postgres-documents.example.com", "postgres-documents:5432", "other" })
        {
            Assert.IsFalse(options.AllowsUnencryptedConnection(host));
        }
    }
}
