using Agentstration.Stores;
using Agentstration.Storage;

namespace Agentstration.Infrastructure.DataSources;

internal sealed record PublicationStorageFailure(string Code, string? PublicProviderMessage, bool CanRetry)
{
    internal string TerminalMessage =>
        PublicProviderMessage ?? StoreProviderDiagnostics.Message(Code) ?? "Storage publication failed.";

    internal static PublicationStorageFailure Classify(StorageException error, int attempt, int maximumAttempts) =>
        new(error.Code, error.IsPublicDiagnostic ? error.Message : null,
            attempt < maximumAttempts && error.StatusCode is 503 or 504);
}
