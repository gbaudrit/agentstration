using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.ResourceManagement.Tests;

[TestClass]
public sealed class ResourceManifestBindingTests
{
    private const string Kind = "BindingExample";
    private static readonly ResourceScopeRef Target = ResourceScopeRef.Workspace(Guid.Parse("af4a0571-044d-4cfe-8778-6a24d73dbf9e"));
    private static readonly ResourceScopeRef OtherWorkspace = ResourceScopeRef.Workspace(Guid.Parse("8fa856db-5f13-41be-8608-71f0c5284ce2"));
    private static readonly ResourceManifestBindingReference Store = new(Target, ResourceNamespace.Default, "Storage", "selected-storage", "3");
    private static readonly ResourceManifestBindingReference Secret = new(ResourceScopeRef.Instance, ResourceNamespace.Default, "Secret", "selected-secret");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Template = """
        {
          "apiVersion": "agentstration.io/v1",
          "kind": "BindingExample",
          "metadata": { "name": "example" },
          "bindings": [
            { "name": "title", "kind": "string", "default": { "literal": "immutable default" } },
            { "name": "enabled", "kind": "boolean", "default": { "literal": true } },
            { "name": "storage", "kind": "resource", "targetKind": "Storage" },
            { "name": "secret", "kind": "secretReference" },
            { "name": "timeout", "kind": "integer", "required": false }
          ],
          "definition": {
            "title": { "binding": "title" },
            "enabled": { "binding": "enabled" },
            "connections": [{ "storage": { "binding": "storage" }, "timeout": { "binding": "timeout" } }],
            "secret": { "binding": "secret" },
            "description": "Treat {{title}} as native text"
          }
        }
        """;

    [TestMethod]
    [DataRow("local")]
    [DataRow("source.example")]
    public async Task StandaloneUnitPreparesItsNativeDefinitionAndKeepsItsCatalogProof(string provider)
    {
        var fixture = new Fixture();
        var unit = fixture.Read(Template, provider);
        ResourceManifestBindingSelection[] profiles = [Scalar("title", "profile value"), Scalar("enabled", false)];
        ResourceManifestBindingSelection[] selections =
            [Ref("storage", Store), Ref("secret", Secret), Scalar("title", "chosen value")];

        var prepared = await fixture.Preparer.PrepareAsync(unit, Target, profiles, selections);
        var reordered = await fixture.Preparer.PrepareAsync(unit, Target, profiles.Reverse().ToArray(), selections.Reverse().ToArray());
        var changed = await fixture.Preparer.PrepareAsync(unit, Target, profiles, [.. selections.Take(2), Scalar("title", "another choice")]);
        var defaults = await fixture.Preparer.PrepareAsync(unit, Target, null, selections.Take(2).ToArray());

        Assert.AreEqual(provider, unit.Catalog.Identity.Provider);
        Assert.AreEqual(unit.Entry.ContentDigest, ResourceManifestCatalogReader.Digest(Encoding.UTF8.GetBytes(Template)));
        Assert.AreEqual(unit.Entry.CanonicalDigest, ResourceManifestCatalogReader.CanonicalDigest(unit.Manifest));
        Assert.AreEqual("title", unit.Manifest.GetProperty("definition").GetProperty("title").GetProperty("binding").GetString());
        Assert.AreEqual("chosen value", prepared.Document.Definition.GetProperty("title").GetString());
        Assert.AreEqual("immutable default", defaults.Document.Definition.GetProperty("title").GetString());
        Assert.IsFalse(prepared.Document.Definition.GetProperty("enabled").GetBoolean());
        Assert.AreEqual("Treat {{title}} as native text", prepared.Document.Definition.GetProperty("description").GetString());
        var connection = prepared.Document.Definition.GetProperty("connections")[0];
        Assert.AreEqual(Store.Name, connection.GetProperty("storage").GetProperty("name").GetString());
        Assert.IsFalse(connection.TryGetProperty("timeout", out _));
        var secret = prepared.Document.Definition.GetProperty("secret");
        Assert.AreEqual(Secret.Name, secret.GetProperty("address").GetProperty("name").GetString());
        Assert.AreEqual(Secret.ScopeRef.Value, secret.GetProperty("scopeRef").GetString());
        CollectionAssert.AreEqual(new[] { "enabled", "secret", "storage", "title" }, prepared.Bindings.Select(value => value.Name).ToArray());
        var secretEvidence = prepared.Bindings.Single(value => value.Name == "secret");
        Assert.IsNull(secretEvidence.Literal);
        Assert.AreEqual(Fixture.SecretUid, secretEvidence.Native!.Uid);
        Assert.AreEqual(prepared.EvidenceDigest, reordered.EvidenceDigest);
        Assert.AreNotEqual(prepared.EvidenceDigest, changed.EvidenceDigest);
        Assert.AreEqual(4, fixture.Validator.FullValidations);
    }

    [TestMethod]
    public async Task ReferenceDefaultsAreExactAndShadowedReferenceChoicesAreNotResolved()
    {
        var fixture = new Fixture();
        var document = JsonNode.Parse(Template)!;
        var declarations = document["bindings"]!.AsArray();
        declarations[2]!["default"] = JsonSerializer.SerializeToNode(new ResourceManifestBindingValue(Reference: Store), Json);
        declarations[3]!["default"] = JsonSerializer.SerializeToNode(new ResourceManifestBindingValue(Reference: Secret), Json);
        var unit = fixture.Read(document.ToJsonString());

        var defaults = await fixture.Preparer.PrepareAsync(unit, Target, null, null);
        var overridden = await fixture.Preparer.PrepareAsync(unit, Target,
            [Ref("storage", Store with { ScopeRef = OtherWorkspace })], [Ref("storage", Store)]);

        Assert.AreEqual(defaults.EvidenceDigest, overridden.EvidenceDigest);
        CollectionAssert.AreEqual(new[] { Secret, Store, Secret, Store }, fixture.Requests.ToArray());
    }

    [TestMethod]
    [DataRow("{\"binding\":\"absent\"}", "manifest_binding_use_invalid")]
    [DataRow("{\"binding\":4}", "manifest_binding_use_invalid")]
    [DataRow("{\"binding\":\"enabled\"}", "manifest_binding_unused")]
    [DataRow("{\"binding\":\"title\",\"extra\":true}", "manifest_binding_unused")]
    public void StrictReaderRejectsMalformedAndUndeclaredBindingUses(string newTitle, string code)
    {
        var fixture = new Fixture();
        var document = JsonNode.Parse(Template)!;
        document["definition"]!["title"] = JsonNode.Parse(newTitle);

        var error = Assert.ThrowsExactly<ResourceValidationException>(() => fixture.Read(document.ToJsonString()));

        Assert.AreEqual(code, error.Issues.Single().Code);
    }

    [TestMethod]
    public void FamilyOptInDoesNotOpenUnapprovedPositionsOrSkipUnrelatedValidation()
    {
        var fixture = new Fixture();
        var document = JsonNode.Parse(Template)!;
        document["definition"]!["description"] = new JsonObject { ["binding"] = "title" };
        var misplaced = Assert.ThrowsExactly<ResourceValidationException>(() => fixture.Read(document.ToJsonString()));
        Assert.AreEqual("fixture_template_invalid", misplaced.Issues.Single().Code);

        document["definition"]!["description"] = 123;
        var invalidNativeField = Assert.ThrowsExactly<ResourceValidationException>(() => fixture.Read(document.ToJsonString()));
        Assert.AreEqual("fixture_template_invalid", invalidNativeField.Issues.Single().Code);

        var unsupported = Assert.ThrowsExactly<ResourceValidationException>(() =>
            fixture.Read(Template, reader: new(new[] { new NativeOnlyValidator() })));
        Assert.AreEqual("manifest_binding_schema_unavailable", unsupported.Issues.Single().Code);

        document = JsonNode.Parse(Template)!;
        document.AsObject().Remove("bindings");
        var legacy = Assert.ThrowsExactly<ResourceValidationException>(() => fixture.Read(document.ToJsonString()));
        Assert.AreEqual("fixture_native_invalid", legacy.Issues.Single().Code);
    }

    [TestMethod]
    public void InvalidScopeInAReferenceDefaultUsesTheRedactedEnvelopeDiagnostic()
    {
        var fixture = new Fixture();
        var document = JsonNode.Parse(Template)!;
        var value = JsonSerializer.SerializeToNode(new ResourceManifestBindingValue(Reference: Secret), Json)!;
        value["reference"]!["scopeRef"] = "invalid-owner";
        document["bindings"]![3]!["default"] = value;

        var error = Assert.ThrowsExactly<ResourceValidationException>(() => fixture.Read(document.ToJsonString()));

        Assert.AreEqual("manifest_document_invalid", error.Issues.Single().Code);
        Assert.DoesNotContain("invalid-owner", error.Issues.Single().Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task SelectionsRejectConflictsWrongKindsAndProtectedLiteralsBeforeResolution()
    {
        var fixture = new Fixture();
        var unit = fixture.Read(Template);
        var storage = Ref("storage", Store);
        var secret = Ref("secret", Secret);
        foreach (var (selections, code) in new (ResourceManifestBindingSelection[], string)[]
        {
            ([storage, secret, secret], "manifest_binding_selection_conflict"),
            ([storage, secret, Scalar("other", false)], "manifest_binding_selection_unknown"),
            ([secret], "manifest_binding_required"),
            ([Ref("storage", Secret), secret], "manifest_binding_value_invalid"),
            ([storage, Scalar("secret", "ignored-literal")], "manifest_binding_value_invalid"),
            ([storage, Ref("secret", Secret with { ScopeRef = default })], "manifest_binding_value_invalid"),
            ([storage, Ref("secret", Secret with { Version = "2" })], "manifest_binding_value_invalid")
        })
        {
            var error = await Assert.ThrowsExactlyAsync<ResourceValidationException>(() =>
                fixture.Preparer.PrepareAsync(unit, Target, null, selections));
            Assert.AreEqual(code, error.Issues.Single().Code);
            Assert.DoesNotContain("ignored-literal", error.Issues.Single().Message, StringComparison.Ordinal);
        }
        Assert.AreEqual(0, fixture.Requests.Count);
    }

    [TestMethod]
    public async Task PreparationRejectsChangedPinsAndRequiresFullNativeValidation()
    {
        var fixture = new Fixture();
        var unit = fixture.Read(Template);
        var tampered = unit with { Manifest = JsonSerializer.SerializeToElement(new { definition = new { title = "tampered" } }) };
        var changed = await Assert.ThrowsExactlyAsync<ResourceValidationException>(() =>
            fixture.Preparer.PrepareAsync(tampered, Target, null, null));
        Assert.AreEqual("manifest_canonical_mismatch", changed.Issues.Single().Code);

        var invalid = await Assert.ThrowsExactlyAsync<ResourceValidationException>(() =>
            fixture.Preparer.PrepareAsync(unit, Target, null, [Ref("storage", Store), Ref("secret", Secret), Scalar("title", "")]));
        Assert.AreEqual("fixture_native_invalid", invalid.Issues.Single().Code);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AnUnusableOrMismatchedExactReferenceFailsWithoutChangingTheNativeUnit(bool mismatchedPin)
    {
        var fixture = new Fixture { ReturnMismatchedPin = mismatchedPin };
        var unit = fixture.Read(Template);
        var storage = mismatchedPin ? Store : Store with { ScopeRef = OtherWorkspace };

        var error = await Assert.ThrowsExactlyAsync<ResourceValidationException>(() =>
            fixture.Preparer.PrepareAsync(unit, Target, null, [Ref("storage", storage), Ref("secret", Secret)]));

        Assert.AreEqual("manifest_binding_reference_unavailable", error.Issues.Single().Code);
        Assert.AreEqual("storage", unit.Manifest.GetProperty("definition").GetProperty("connections")[0]
            .GetProperty("storage").GetProperty("binding").GetString());
        Assert.AreEqual(0, fixture.Validator.FullValidations);
    }

    [TestMethod]
    public async Task LogicalGraphBindingRetainsItsAddressWithoutInventingNativeEvidence()
    {
        var fixture = new Fixture { StorageNotInstalled = true };
        var unit = fixture.Read(Template);
        var declarations = new VerifiedDeclaration();
        ResourceManifestBindingSelection[] selections = [Ref("storage", Store), Ref("secret", Secret)];

        var planned = await fixture.Preparer.PrepareForGraphAsync(unit, Target, null, selections, declarations);
        var storage = planned.Bindings.Single(binding => binding.Name == "storage");
        Assert.AreEqual(Store, storage.DeclaredReference);
        Assert.IsNull(storage.Native);
        Assert.IsNull(storage.Literal);
        Assert.AreEqual(Store.Name, planned.Document.Definition.GetProperty("connections")[0].GetProperty("storage").GetProperty("name").GetString());
        Assert.IsNull(planned.Bindings.Single(binding => binding.Name == "secret").DeclaredReference);
        await Assert.ThrowsExactlyAsync<ResourceValidationException>(() => fixture.Preparer.PrepareAsync(unit, Target, null, selections));

        var crossScope = Store with { ScopeRef = OtherWorkspace };
        await Assert.ThrowsExactlyAsync<ResourceValidationException>(() => fixture.Preparer.PrepareForGraphAsync(unit,
            Target, null, [Ref("storage", crossScope), Ref("secret", Secret)], declarations));
        Assert.HasCount(1, declarations.Requests);

        var installed = await new Fixture().Preparer.PrepareAsync(unit, Target, null, selections);
        Assert.IsNotNull(installed.Bindings.Single(binding => binding.Name == "storage").Native);
        Assert.AreNotEqual(planned.EvidenceDigest, installed.EvidenceDigest);
    }

    private static ResourceManifestBindingSelection Scalar(string name, object value) => new(name, new(JsonSerializer.SerializeToElement(value)));
    private static ResourceManifestBindingSelection Ref(string name, ResourceManifestBindingReference reference) => new(name, new(Reference: reference));

    private sealed class Fixture : IResourceManifestBindingReferenceResolver
    {
        public static readonly Guid SecretUid = Guid.Parse("96e8e08d-030b-452f-bf43-88b6d59a707d");
        private static readonly Guid StorageUid = Guid.Parse("20b087e8-3df3-4ee7-bfa4-f799b26ce02c");
        public FixtureValidator Validator { get; } = new();
        public List<ResourceManifestBindingReference> Requests { get; } = [];
        public bool ReturnMismatchedPin { get; init; }
        public bool StorageNotInstalled { get; init; }
        public ResourceManifestBindingPreparer Preparer => new(new([Validator]), this);

        public CatalogResourceManifest Read(string contents, string provider = "local", ResourceManifestCatalogReader? reader = null)
        {
            using var json = JsonDocument.Parse(contents);
            var bytes = Encoding.UTF8.GetBytes(contents);
            return (reader ?? new([Validator])).ReadManifest(new(new(provider, "test"), ResourceManifestCatalogReader.Digest("index"u8)),
                new()
                {
                    Identity = new(Kind, ResourceNamespace.Default, "example", "1.0.0"),
                    Path = "unit.json",
                    ContentDigest = ResourceManifestCatalogReader.Digest(bytes),
                    CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(json.RootElement)
                }, bytes);
        }

        public Task<ResourceIdentitySnapshot?> ResolveAsync(
            ScopedResourceAddress consumer, ResourceManifestBindingReference reference, CancellationToken cancellationToken)
        {
            Requests.Add(reference);
            if (consumer.ScopeRef != Target || reference.ScopeRef == OtherWorkspace || StorageNotInstalled && reference.Kind == Store.Kind)
                return Task.FromResult<ResourceIdentitySnapshot?>(null);
            var uid = reference.Kind == Secret.Kind ? SecretUid : StorageUid;
            var name = ReturnMismatchedPin && reference.Kind == Store.Kind ? "wrong-resource" : reference.Name;
            return Task.FromResult<ResourceIdentitySnapshot?>(
                new(uid, reference.ScopeRef, reference.Namespace, reference.Kind, name, 5, reference.Version, "native-revision"));
        }
    }

    private sealed class VerifiedDeclaration : IResourceManifestBindingDeclarationResolver
    {
        public List<ResourceManifestBindingReference> Requests { get; } = [];

        public Task<bool> IsDeclaredAsync(ScopedResourceAddress consumer, ResourceManifestBindingReference reference,
            CancellationToken cancellationToken)
        {
            Requests.Add(reference);
            return Task.FromResult(consumer.ScopeRef == Target && reference == Store);
        }
    }

    private sealed class FixtureValidator : IResourceManifestBindingTemplateValidator
    {
        private static readonly IReadOnlyDictionary<string, ResourceManifestBindingKind> Permitted = new Dictionary<string, ResourceManifestBindingKind>
        {
            ["/title"] = ResourceManifestBindingKind.Text,
            ["/enabled"] = ResourceManifestBindingKind.Logical,
            ["/connections/0/storage"] = ResourceManifestBindingKind.Resource,
            ["/connections/0/timeout"] = ResourceManifestBindingKind.WholeNumber,
            ["/secret"] = ResourceManifestBindingKind.SecretReference
        };
        public string Kind => ResourceManifestBindingTests.Kind;
        public int FullValidations { get; private set; }

        public IReadOnlyList<ResourceManifestDefinitionIssue> ValidateTemplate(
            JsonElement definition, IReadOnlyList<ResourceManifestBindingUse> bindings) =>
            bindings.Any(binding => !Permitted.TryGetValue(binding.Path, out var kind) || kind != binding.Slot.Kind)
            || definition.GetProperty("description").ValueKind != JsonValueKind.String
                ? [new("fixture_template_invalid", "The binding does not match the authorized field or native template shape.")]
                : [];

        public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition)
        {
            FullValidations++;
            var title = definition.GetProperty("title");
            return title.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(title.GetString())
                || definition.GetProperty("secret").ValueKind != JsonValueKind.Object
                ? [new("fixture_native_invalid", "The resulting native definition is invalid.")]
                : [];
        }

        public JsonElement WriteReference(ResourceManifestBindingUse binding, ResourceManifestBindingReference reference) =>
            JsonSerializer.SerializeToElement(new ResourceReference(reference.Name, reference.ScopeRef, reference.Namespace), Json);
    }

    private sealed class NativeOnlyValidator : IResourceManifestDefinitionValidator
    {
        public string Kind => ResourceManifestBindingTests.Kind;
        public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition) => [];
    }
}
