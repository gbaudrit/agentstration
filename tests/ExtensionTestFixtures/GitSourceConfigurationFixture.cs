using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Extensions.Git;
using Microsoft.Extensions.Options;

namespace Agentstration.SourceProviders.Git.Tests;

public sealed partial class GitSourceProviderTests
{
    private static GitSourceProvider Provider(
        string temporaryRoot,
        bool allowLocal = true,
        long maximumRepositoryBytes = 32 * 1024 * 1024) => new(Options.Create(new GitSourceProviderOptions
        {
            AllowLocalRepositories = allowLocal,
            TemporaryDirectory = Path.Combine(temporaryRoot, "provider-work"),
            MaximumRepositoryBytes = maximumRepositoryBytes,
            ResolveTimeoutSeconds = 10
        }));

    private static AepVersionedOptions Configuration(
        string repository,
        string? reference,
        string? rootPath = null,
        string? credentialsRef = null)
    {
        var values = new Dictionary<string, string?> { ["repository"] = repository };
        if (reference is not null) values["ref"] = reference;
        if (rootPath is not null) values["rootPath"] = rootPath;
        if (credentialsRef is not null) values["credentialsRef"] = credentialsRef;
        var contract = GitSourceOptionContracts.SourceChannel.Versions.Single();
        return new(GitSourceOptionContracts.SourceChannelOptionSet, contract.Version, contract.SchemaDigest,
            JsonSerializer.SerializeToElement(values));
    }
}
