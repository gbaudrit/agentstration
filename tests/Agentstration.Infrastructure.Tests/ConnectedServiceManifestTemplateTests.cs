using System.Text.Json;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class ConnectedServiceManifestTemplateTests
{
    [TestMethod]
    public async Task PreparesStandaloneNativeInputsWithExactReferencesAndAnIndependentDigest()
    {
        var scope = ResourceScopeRef.Workspace(Guid.Parse("9b10b80f-3404-487e-883a-7fd3ab5067f0"));
        var @namespace = ResourceNamespace.Parse("city");
        var parameter = new ResourceManifestBindingReference(scope, @namespace, ParameterResourceKinds.Parameter, "endpoint");
        var secret = new ResourceManifestBindingReference(scope, @namespace, SecretResourceKinds.Secret, "credentials");
        var validator = new ConnectedServiceManifestDefinitionValidator();
        var reader = new ResourceManifestCatalogReader([validator]);
        var manifest = ReadManifest(reader, scope);
        var resolver = new ExactReferenceMetadata(scope, @namespace, [parameter, secret]);
        var preparer = new ResourceManifestBindingPreparer(reader, resolver);
        ResourceManifestBindingSelection[] selections =
        [
            new("endpoint", new(Reference: parameter)),
            new("credentials", new(Reference: secret)),
            new("limit", new(Literal: JsonSerializer.SerializeToElement(4)))
        ];

        var first = await preparer.PrepareAsync(manifest, scope, null, selections, default);
        var reversed = await preparer.PrepareAsync(manifest, scope, null, selections.Reverse().ToArray(), default);
        var native = ResourceManifestSerializer.FromJsonStrict<ConnectedServiceProperties>(first.Document.Definition.GetRawText());

        Assert.AreEqual(parameter.Address.Address, native.Bindings[0].Parameter!.Address);
        Assert.AreEqual(scope, native.Bindings[0].Parameter!.ScopeRef);
        Assert.AreEqual(secret.Address.Address, native.Bindings[1].Secret!.Address);
        Assert.AreEqual(scope, native.Bindings[1].Secret!.ScopeRef);
        Assert.AreEqual(4, native.Bindings[2].Literal!.Value.GetInt32());
        Assert.AreEqual("credentials", manifest.Manifest.GetProperty("definition").GetProperty("bindings")[1]
            .GetProperty("secret").GetProperty("binding").GetString());
        Assert.AreEqual(first.EvidenceDigest, reversed.EvidenceDigest);
        Assert.AreNotEqual(manifest.Entry.CanonicalDigest, first.EvidenceDigest);
        var protectedEvidence = first.Bindings.Single(binding => binding.Kind == ResourceManifestBindingKind.SecretReference);
        Assert.IsNull(protectedEvidence.Literal);
        Assert.AreEqual("credentials", protectedEvidence.Native?.Name);

        selections[1] = new("credentials", new(Reference: secret with { Name = "unavailable" }));
        await Assert.ThrowsExactlyAsync<ResourceValidationException>(async () =>
            _ = await preparer.PrepareAsync(manifest, scope, null, selections, default));
    }

    private static CatalogResourceManifest ReadManifest(ResourceManifestCatalogReader reader, ResourceScopeRef scope)
    {
        var value = new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind = ConnectedServiceResourceKinds.ConnectedService,
            metadata = new { name = "nantes", @namespace = "city" },
            bindings = new ResourceManifestBindingSlot[]
            {
                new() { Name = "endpoint", Kind = ResourceManifestBindingKind.Resource, TargetKind = ParameterResourceKinds.Parameter },
                new() { Name = "credentials", Kind = ResourceManifestBindingKind.SecretReference },
                new() { Name = "limit", Kind = ResourceManifestBindingKind.WholeNumber }
            },
            definition = new
            {
                displayName = "Nantes",
                type = new ConnectedServiceTypeReference
                {
                    Type = new("web", scope, ResourceNamespace.Parse("city")),
                    TypeUid = Guid.Parse("652f46eb-bf59-4952-807b-def5abc7d61c"),
                    Version = "1.0.0",
                    SchemaDigest = "declared-type-digest"
                },
                options = new { },
                bindings = new object[]
                {
                    new { inputId = "endpoint", kind = "parameter", parameter = new { binding = "endpoint" } },
                    new { inputId = "credentials", kind = "secret", secret = new { binding = "credentials" } },
                    new { inputId = "limit", kind = "literal", literal = new { binding = "limit" } }
                }
            }
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web);
        using var document = JsonDocument.Parse(bytes);
        var entry = new ResourceManifestCatalogEntry
        {
            Identity = new(ConnectedServiceResourceKinds.ConnectedService, ResourceNamespace.Parse("city"), "nantes", "1.0.0"),
            Path = "nantes.json",
            ContentDigest = ResourceManifestCatalogReader.Digest(bytes),
            CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(document.RootElement)
        };
        return reader.ReadManifest(new(new("local", "city-services"), ResourceManifestCatalogReader.Digest("fixture index"u8)), entry, bytes);
    }

    private sealed class ExactReferenceMetadata(ResourceScopeRef scope, ResourceNamespace @namespace,
        IReadOnlyList<ResourceManifestBindingReference> authorized) : IResourceManifestBindingReferenceResolver
    {
        public Task<ResourceIdentitySnapshot?> ResolveAsync(ScopedResourceAddress consumer,
            ResourceManifestBindingReference reference, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (consumer.ScopeRef != scope || consumer.Namespace != @namespace || !authorized.Contains(reference))
                return Task.FromResult<ResourceIdentitySnapshot?>(null);
            var uid = reference.Kind == ParameterResourceKinds.Parameter
                ? Guid.Parse("8da120ed-c1c0-4ce9-a01b-46741474e481")
                : Guid.Parse("bbffeb1c-dfc8-43b6-9add-b8901ee851f7");
            ResourceIdentitySnapshot snapshot = new(uid, scope, @namespace, reference.Kind, reference.Name, 1, null, "revision-1");
            return Task.FromResult<ResourceIdentitySnapshot?>(snapshot);
        }
    }
}
