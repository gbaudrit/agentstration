using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class StorageTypeManifestTests
{
    private const string Kind = StorageResourceKinds.StorageType;
    private const string Name = "hindsight";
    private const string Version = "1.0.0";
    private static readonly ResourceNamespace Publisher = new("agentstration.extensions.hindsight");
    private static readonly ScopedResourceAddress Target = new(ResourceScopeRef.Instance, Publisher, Kind, Name);
    private static readonly ScopedResourceAddress Installation = new(ResourceScopeRef.Instance, ResourceNamespace.Default,
        "ExtensionRegistration", "hindsight");

    [TestMethod]
    public async Task HindsightShapeLoadsAndPreparesWithoutAttestingAProviderAsync()
    {
        var reader = new ResourceManifestCatalogReader([new StorageTypeManifestDefinitionValidator()]);
        var definition = Definition();
        var verified = Read(reader, definition);
        var prepared = await new ResourceManifestBindingPreparer(reader).PrepareAsync(verified, ResourceScopeRef.Instance, null, null);
        Assert.AreEqual(ResourceManifestManagementIntent.ExtensionManaged, verified.Entry.ManagementIntent);
        Assert.AreEqual(Target, prepared.Target);
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(definition, JsonSerializerOptions.Web), prepared.Document.Definition));

        var native = WorkspaceBootstrapResource.Parse<StorageTypeResource>(prepared.Document) with { ScopeRef = ResourceScopeRef.Instance };
        var version = native.Definition.Versions.Single();
        Assert.IsNull(version.Contribution);
        Assert.IsNull(version.Asc);
        Assert.AreEqual(ConnectedServiceValueProtection.Secured, version.Requirements.Single(requirement => requirement.Id == "token").Protection);
        var resources = new Mock<IResourceStore>(MockBehavior.Strict);
        var scopes = new Mock<IResourceScopeResolver>(MockBehavior.Strict);
        scopes.Setup(resolver => resolver.ResolveAsync(ResourceScopeRef.Instance, default)).ReturnsAsync(
            new ResolvedResourceScope(new ResourceScope(1, ResourceScopeRef.Instance, ResourceScopeKind.Instance, "instance", null), []));
        var governance = new ResourceGovernanceContext();
        var service = new StorageTypeManagementService(resources.Object, null!, new(scopes.Object), governance,
            null!, null!, null!, null!);
        var unauthorized = await Assert.ThrowsExactlyAsync<ResourceGovernanceViolationException>(() => service.SynchronizeManagedAsync(native, default));
        Assert.AreEqual("resource_governance_authority_required", unauthorized.Code);
        resources.VerifyNoOtherCalls();

        resources.Setup(store => store.GetExactAsync<StorageTypeResource>(Target, default)).ReturnsAsync((StoredResource<StorageTypeResource>?)null);
        using var authority = governance.Push(ResourceGovernance.Extension(
            $"{Installation.ScopeRef.Value}/{Installation.Kind}/{Installation.Namespace}/{Installation.Name}", Publisher.Value, Version));
        var plan = new BootstrapPlanningContext();
        var handler = new StorageTypeBootstrapResourceHandler(service);
        var noProof = await Assert.ThrowsExactlyAsync<StorageException>(() => handler.PlanAsync(prepared.Document,
            new("hindsight", "profile.yml", BootstrapProfileScope.Instance), plan, default));
        Assert.AreEqual("storage_contribution_required", noProof.Code);
        Assert.IsFalse(plan.Contains(Kind, Name, Publisher.Value));
        resources.Verify(store => store.GetExactAsync<StorageTypeResource>(Target, default), Times.Once);
        resources.VerifyNoOtherCalls();
    }

    [TestMethod]
    [DataRow("configuration digest", "storage_type_digest_invalid")]
    [DataRow("envelope digest", "storage_type_digest_invalid")]
    [DataRow("remote schema ref", "storage_schema_invalid")]
    [DataRow("preferred version", "storage_type_versions_invalid")]
    [DataRow("disconnected requirements", "storage_requirements_invalid")]
    [DataRow("limit", "storage_capabilities_invalid")]
    [DataRow("forged evidence", "storage_contribution_invalid")]
    public void CatalogueRefusesInvalidOrUnauthenticatedStorageTypeDefinitions(string change, string code)
    {
        var definition = Definition();
        var version = definition["versions"]![0]!.AsObject();
        switch (change)
        {
            case "configuration digest": version["schemaDigest"] = "sha256:wrong"; break;
            case "envelope digest": version["envelopeSchemaDigest"] = "sha256:wrong"; break;
            case "remote schema ref": version["configurationSchema"]!["$ref"] = "https://example.invalid/schema"; break;
            case "preferred version": definition["preferredVersion"] = "2.0.0"; break;
            case "disconnected requirements": version["requiresConnectedService"] = false; break;
            case "limit": version["limits"]!["maximumPageSize"] = 0; break;
            case "forged evidence":
                version["contribution"] = JsonSerializer.SerializeToNode(
                new StorageContributionEvidence(Installation, Guid.Parse("c5bd2364-c18a-4a37-9c7e-dc0d0f1817d8"), 1,
                    Name, Version, StorageDigests.Schema(JsonSerializer.SerializeToElement(new { type = "object" }))), JsonSerializerOptions.Web); break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }

        var reader = new ResourceManifestCatalogReader([new StorageTypeManifestDefinitionValidator()]);
        var exception = Assert.ThrowsExactly<ResourceValidationException>(() => Read(reader, definition));
        Assert.AreEqual(code, exception.Issues.Single().Code);
    }

    private static JsonObject Definition()
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
        var digest = StorageDigests.Schema(schema);
        return JsonSerializer.SerializeToNode(new StorageTypeProperties
        {
            DisplayName = "Hindsight service",
            PreferredVersion = Version,
            Versions = [new()
            {
                Version = Version,
                SchemaDigest = digest,
                ConfigurationSchema = schema,
                EnvelopeSchemaDigest = digest,
                EnvelopeSchema = schema,
                RequiresConnectedService = true,
                Requirements =
                [
                    new("endpoint", true, ConnectedServiceValueType.Text, ConnectedServiceValueProtection.Standard),
                    new("token", true, ConnectedServiceValueType.Text, ConnectedServiceValueProtection.Secured)
                ],
                Limits = new(100, 25_000, 16_384)
            }]
        }, JsonSerializerOptions.Web)!.AsObject();
    }

    private static CatalogResourceManifest Read(ResourceManifestCatalogReader reader, JsonObject definition)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind = Kind,
            metadata = new { name = Name, @namespace = Publisher.Value },
            definition
        }, JsonSerializerOptions.Web);
        using var parsed = JsonDocument.Parse(bytes);
        var entry = new ResourceManifestCatalogEntry
        {
            Identity = new(Kind, Publisher, Name, Version),
            ManagementIntent = ResourceManifestManagementIntent.ExtensionManaged,
            Path = "hindsight.json",
            ContentDigest = ResourceManifestCatalogReader.Digest(bytes),
            CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(parsed.RootElement)
        };
        return reader.ReadManifest(new(new("fixture", "hindsight"), ResourceManifestCatalogReader.Digest("catalogue"u8)), entry, bytes);
    }
}
