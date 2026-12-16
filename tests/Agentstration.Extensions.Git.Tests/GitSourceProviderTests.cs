using Agentstration.Aep.AspNetCore;

namespace Agentstration.SourceProviders.Git.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed partial class GitSourceProviderTests
{
    [TestMethod]
    public async Task ProviderRejectsImplicitRefCredentialsAndUntrustedRepositoryForms()
    {
        var provider = Provider(Path.GetTempPath(), allowLocal: false);

        var missingRef = await Assert.ThrowsAsync<AepServerException>(() => provider.ResolveAsync(
            new(Configuration("https://example.invalid/repository.git", reference: null)), default));
        var credentials = await Assert.ThrowsAsync<AepServerException>(() => provider.ResolveAsync(
            new(Configuration("https://example.invalid/repository.git", "refs/heads/main", credentialsRef: "/instance/secrets/git")), default));
        var embeddedCredential = await Assert.ThrowsAsync<AepServerException>(() => provider.ResolveAsync(
            new(Configuration("https://token@example.invalid/repository.git", "refs/heads/main")), default));
        var shortRef = await Assert.ThrowsAsync<AepServerException>(() => provider.ResolveAsync(
            new(Configuration("https://example.invalid/repository.git", "main")), default));
        var localNetwork = await Assert.ThrowsAsync<AepServerException>(() => provider.ResolveAsync(
            new(Configuration("https://127.0.0.1/repository.git", "refs/heads/main")), default));

        Assert.AreEqual("git_configuration_invalid", missingRef.Code);
        Assert.AreEqual("git_credentials_unsupported", credentials.Code);
        Assert.AreEqual("git_repository_invalid", embeddedCredential.Code);
        Assert.AreEqual("git_ref_invalid", shortRef.Code);
        Assert.AreEqual("git_repository_invalid", localNetwork.Code);
    }
}
