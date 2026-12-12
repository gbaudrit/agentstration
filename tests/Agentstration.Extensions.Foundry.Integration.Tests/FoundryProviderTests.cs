using System.Net.Http.Json;
using System.Reflection;
using Agentstration.Aep.Abstractions;
using Agentstration.Extensions.Foundry;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Agentstration.ModelProviders.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class FoundryProviderTests
{
    [TestMethod]
    public async Task ManifestDeclaresExactContributionValueRequirementsWithoutProcessConfiguration()
    {
        await using var host = new WebApplicationFactory<FoundryAepModelProvider>();
        using var client = host.CreateClient();
        var manifest = await client.GetFromJsonAsync<AepManifest>(AepProtocol.DiscoveryPath, AepProtocol.JsonOptions);

        Assert.IsNotNull(manifest);
        Assert.AreEqual("Agentstration.Extensions.Foundry", manifest.Extension.Id);
        Assert.AreEqual(typeof(FoundryAepModelProvider).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0],
            manifest.Extension.Version);
        Assert.IsTrue(manifest.Capabilities.ContainsKey(AepCapabilityNames.ValueRequirements));
        Assert.IsTrue(manifest.Capabilities.ContainsKey(AepCapabilityNames.BoundValues));
        Assert.AreEqual(AepProtocol.SecretAccessVersion,
            manifest.Capabilities[AepCapabilityNames.SecretAccess].Version);
        var requirements = manifest.ValueRequirements!.OrderBy(value => value.Id, StringComparer.Ordinal).ToArray();
        CollectionAssert.AreEqual(new[]
        {
            "authenticationMode", "credential", "inferenceEndpoint", "managedIdentityClientId", "projectEndpoint",
            "workloadIdentityClientId", "workloadIdentityTenantId", "workloadIdentityTokenFile"
        }, requirements.Select(value => value.Id).ToArray());
        Assert.IsTrue(requirements.All(value => value.ContributionKind == AepContributionKinds.ModelProvider
            && value.ContributionId == "microsoft-foundry" && value.Type == AepValueType.Text));
        Assert.AreEqual(AepValueProtection.Secured, requirements.Single(value => value.Id == "credential").Protection);
        Assert.IsFalse(requirements.Single(value => value.Id == "credential").Required);
        foreach (var id in new[] { "projectEndpoint", "inferenceEndpoint", "authenticationMode" })
            Assert.IsTrue(requirements.Single(value => value.Id == id).Required);
        Assert.AreEqual("uri", requirements.Single(value => value.Id == "projectEndpoint").Format);
        Assert.AreEqual("uri", requirements.Single(value => value.Id == "inferenceEndpoint").Format);
        CollectionAssert.AreEqual(
            new[] { "ApiKey", "ManagedIdentity", "WorkloadIdentity", "Development" },
            requirements.Single(value => value.Id == "authenticationMode").AllowedValues!
                .Select(value => value.GetString()).ToArray());
    }
}
