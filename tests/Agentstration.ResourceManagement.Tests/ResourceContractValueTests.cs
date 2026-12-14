using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.ResourceManagement.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class ResourceContractValueTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public void ScopeReferencesUseCanonicalStablePaths()
    {
        var tenantId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var workspaceId = Guid.Parse("22222222-2222-2222-2222-222222222222");

        Assert.AreEqual("/instance", ResourceScopeRef.Instance.Value);
        Assert.AreEqual($"/tenants/{tenantId:D}", ResourceScopeRef.Tenant(tenantId).Value);
        Assert.AreEqual($"/workspaces/{workspaceId:D}", ResourceScopeRef.Workspace(workspaceId).Value);
        Assert.AreEqual(ResourceScopeRef.Workspace(workspaceId), ResourceScopeRef.Parse($"/workspaces/{workspaceId:D}"));
        Assert.IsFalse(ResourceScopeRef.TryParse($"/workspaces/{workspaceId:D}".ToUpperInvariant(), out _));
    }

    [TestMethod]
    public void ResourceReferenceRoundTripsNameAndOptionalScope()
    {
        var local = JsonSerializer.Deserialize<ResourceReference>("{\"name\":\"profile-a\"}", JsonOptions);
        var remote = JsonSerializer.Deserialize<ResourceReference>("{\"name\":\"profile-b\",\"scopeRef\":\"/tenants/11111111-1111-1111-1111-111111111111\"}", JsonOptions);

        Assert.IsNotNull(local);
        Assert.AreEqual("profile-a", local.Name);
        Assert.IsNull(local.ScopeRef);
        Assert.IsNotNull(remote);
        Assert.AreEqual("profile-b", remote.Name);
        Assert.AreEqual(ResourceScopeRef.Tenant(Guid.Parse("11111111-1111-1111-1111-111111111111")), remote.ScopeRef);
    }

    [TestMethod]
    public void GovernanceClassifiesAllSupportedOriginsWithoutBootstrap()
    {
        var values = new[]
        {
            ResourceGovernance.User,
            ResourceGovernance.Core("agentstration.core", "1.0.0"),
            ResourceGovernance.Pack("/instances/local/InstalledPack/sample", "publisher/sample", "1.0.0"),
            ResourceGovernance.Extension("/instances/local/ExtensionInstallation/sample", "publisher/sample", "1.0.0")
        };

        CollectionAssert.AreEqual(
            new[] { ResourceOriginKind.User, ResourceOriginKind.BuiltIn, ResourceOriginKind.Pack, ResourceOriginKind.Extension },
            values.Select(value => value.Origin.Kind).ToArray());
        Assert.IsFalse(Enum.GetNames<ResourceOriginKind>().Contains("Bootstrap", StringComparer.Ordinal));
    }
}
