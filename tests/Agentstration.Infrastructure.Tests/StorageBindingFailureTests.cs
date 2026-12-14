using System.Net;
using System.Text;
using Agentstration.Asc.Abstractions;
using Agentstration.DataSources;
using Agentstration.DataSpaces;
using Agentstration.Infrastructure.DataSources;
using Agentstration.Infrastructure.Storage;
using Agentstration.Storage;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class StorageBindingFailureTests
{
    [TestMethod]
    [TestCategory("Component")]
    [DataRow("sample.busy", 503, AscProviderFailureKind.Unavailable, true)]
    [DataRow("sample.deadline", 504, AscProviderFailureKind.Timeout, true)]
    [DataRow("sample.layout", 422, AscProviderFailureKind.Rejected, false)]
    public async Task ProtectedBindingClassifiesStructuredPublicationFailures(
        string reason, int status, AscProviderFailureKind kind, bool retry)
    {
        const string diagnostic = "The sample provider could not open the publication.";
        using var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent($$"""{"code":"{{reason}}","title":"{{diagnostic}}","providerFailure":"{{kind}}","detail":"PRIVATE"}""",
                Encoding.UTF8, "application/problem+json")
        };

        var provider = await Assert.ThrowsAsync<AscException>(() => StorageAscRemoteAdapter.EnsureDocumentBindingSuccessAsync(response, default));
        Assert.AreEqual(reason, provider.Code);
        Assert.AreEqual(kind, provider.ProviderFailure);
        Assert.AreEqual(diagnostic, provider.Message);
        var space = StructuredDataSpaceStorage.TranslateProviderError(provider);
        var storage = Assert.IsInstanceOfType<StorageException>(DataSourceDatasetAcquisitionService.TranslatePublicationError(space));
        var failure = PublicationStorageFailure.Classify(storage, attempt: 1, maximumAttempts: 3);

        Assert.AreEqual(status, storage.StatusCode);
        Assert.AreEqual("data_space_provider_" + reason, failure.Code);
        Assert.AreEqual(diagnostic, failure.PublicProviderMessage);
        Assert.AreEqual(diagnostic, failure.TerminalMessage);
        Assert.AreEqual(retry, failure.CanRetry);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void PrivateNonTransientPublicationFailureRemainsAnAcquisitionError()
    {
        var space = new DataSpaceException("data_space_provider_binding_refused", "Internal cause", 422);

        var error = Assert.IsInstanceOfType<DataSourceAcquisitionException>(DataSourceDatasetAcquisitionService.TranslatePublicationError(space));

        Assert.AreEqual(space.Code, error.Code);
        Assert.AreEqual(space.Message, error.Message);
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
