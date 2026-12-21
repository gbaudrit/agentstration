using Agentstration.Infrastructure.DataSources;
using Agentstration.Storage;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class PublicationStorageFailureTests
{
    [TestMethod]
    public void PublicLayoutRejectionStopsImmediatelyWithItsProviderDiagnostic()
    {
        const string message = "The sample provider requires a new layout.";
        var error = new StorageException("data_space_provider_sample.layout", message, 422) { IsPublicDiagnostic = true };

        var failure = PublicationStorageFailure.Classify(error, attempt: 1, maximumAttempts: 3);

        Assert.IsFalse(failure.CanRetry);
        Assert.AreEqual("data_space_provider_sample.layout", failure.Code);
        Assert.AreEqual(message, failure.TerminalMessage);
    }

    [TestMethod]
    [DataRow(503)]
    [DataRow(504)]
    public void TemporaryPublicFailureCanRetryUntilTheConfiguredBudgetIsExhausted(int status)
    {
        const string message = "The sample provider is busy.";
        var error = new StorageException("data_space_provider_sample.busy", message, status) { IsPublicDiagnostic = true };

        var waiting = PublicationStorageFailure.Classify(error, attempt: 2, maximumAttempts: 3);
        var exhausted = PublicationStorageFailure.Classify(error, attempt: 3, maximumAttempts: 3);

        Assert.IsTrue(waiting.CanRetry);
        Assert.AreEqual(message, waiting.PublicProviderMessage);
        Assert.IsFalse(exhausted.CanRetry);
        Assert.AreEqual("data_space_provider_sample.busy", exhausted.Code);
        Assert.AreEqual(message, exhausted.TerminalMessage);
    }

    [TestMethod]
    [DataRow("data_space_provider_sample.internal", 422, false, "Storage publication failed.")]
    [DataRow("data_space_provider_timeout", 504, true, "The Storage operation timed out. Check the extension's connectivity and load.")]
    public void PrivateFailureExposesOnlyItsSafeTerminalDiagnostic(string code, int status, bool canRetry, string diagnostic)
    {
        var error = new StorageException(code, "PRIVATE", status);

        var first = PublicationStorageFailure.Classify(error, attempt: 1, maximumAttempts: 3);
        var last = PublicationStorageFailure.Classify(error, attempt: 3, maximumAttempts: 3);

        Assert.AreEqual(canRetry, first.CanRetry);
        Assert.IsNull(first.PublicProviderMessage);
        Assert.IsFalse(last.CanRetry);
        Assert.AreEqual(code, last.Code);
        Assert.AreEqual(diagnostic, last.TerminalMessage);
    }
}
