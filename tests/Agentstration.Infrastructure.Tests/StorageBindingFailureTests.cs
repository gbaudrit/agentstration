using System.Net;
using System.Text;
using Agentstration.Asc.Abstractions;
using Agentstration.Infrastructure.Storage;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class StorageBindingFailureTests
{
    [TestMethod]
    [DataRow(503, AscProviderFailureKind.Unavailable)]
    [DataRow(504, AscProviderFailureKind.Timeout)]
    [DataRow(422, AscProviderFailureKind.Rejected)]
    public async Task ProtectedBindingPreservesAnExplicitPublicDiagnostic(int status, AscProviderFailureKind kind)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent($$"""{"code":"sample.layout","title":"Public diagnostic.","providerFailure":"{{kind}}","detail":"PRIVATE"}""",
                Encoding.UTF8, "application/problem+json")
        };
        var error = await Assert.ThrowsAsync<AscException>(() => StorageAscRemoteAdapter.EnsureDocumentBindingSuccessAsync(response, default));
        Assert.AreEqual("sample.layout", error.Code);
        Assert.AreEqual(kind, error.ProviderFailure);
        Assert.AreEqual("Public diagnostic.", error.Message);
    }

    [TestMethod]
    [DataRow(500, "PRIVATE INVALID JSON", "provider_unavailable")]
    [DataRow(422, "{\"code\":\"sample.layout\",\"title\":\"PRIVATE\"}", "binding_refused")]
    [DataRow(422, "{\"code\":\"invalid code\",\"title\":\"PRIVATE\",\"providerFailure\":\"Rejected\"}", "binding_refused")]
    [DataRow(422, "{\"code\":\"sample.layout\",\"title\":\"PRIVATE\",\"providerFailure\":\"Unavailable\"}", "binding_refused")]
    [DataRow(403, "{\"code\":\"sample.layout\",\"title\":\"PRIVATE\",\"providerFailure\":\"Rejected\"}", "forbidden")]
    public async Task ProtectedBindingRejectsUnmarkedOrInconsistentDiagnostics(int status, string body, string expected)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status)
        { Content = new StringContent(body, Encoding.UTF8, "application/problem+json") };
        var error = await Assert.ThrowsAsync<AscException>(() => StorageAscRemoteAdapter.EnsureDocumentBindingSuccessAsync(response, default));
        Assert.AreEqual(expected, error.Code);
        Assert.IsNull(error.ProviderFailure);
        Assert.DoesNotContain("PRIVATE", error.ToString());
    }

    [TestMethod]
    [DataRow(32, "binding_refused")]
    [DataRow(512, "sample.layout")]
    public async Task TheConfiguredReplyBudgetBoundsThePublicBindingDiagnostic(int maximumBytes, string expected)
    {
        using var response = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent(
                """{"code":"sample.layout","title":"A public diagnostic.","providerFailure":"Rejected"}""",
                Encoding.UTF8, "application/problem+json")
        };
        var error = await Assert.ThrowsAsync<AscException>(() =>
            StorageAscRemoteAdapter.EnsureDocumentBindingSuccessAsync(response, default, maximumBytes));
        Assert.AreEqual(expected, error.Code);
    }

    [TestMethod]
    public async Task OversizedFailureDoesNotExposeOrAcceptRemoteDetails()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        { Content = new StringContent(new string('x', 8192)) };
        var error = await Assert.ThrowsAsync<AscException>(() => StorageAscRemoteAdapter.EnsureDocumentBindingSuccessAsync(response, default));
        Assert.AreEqual("provider_unavailable", error.Code);
    }
}
