using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Schemas;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Security.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class StructuredModelAuthoringTests
{
    private static readonly ResourceNamespace Default = ResourceNamespace.Default;
    private static readonly JsonElement Feed = Json("""
        {
            "type":"object","properties":{
                "items":{"type":"array","items":{"type":"object","properties":{
                    "title":{"type":"string"},
                    "author":{"type":"object","properties":{"name":{"type":"string"},"email":{"type":"string"}}}
                }}}
            }
        }
        """);

    [TestMethod]
    public async Task GeneratedDefaultsReachTheReadModelAsTypedValuesAndExplicitNullRemainsNull()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var source = Json("""
            {"type":"object","properties":{
               "rank":{"type":"integer","default":7},
               "score":{"type":"number","default":12.125},
               "active":{"type":"boolean","default":true},
               "label":{"type":"string","default":"valid"},
               "when":{"type":"string","format":"date-time","default":"2026-03-01T10:20:30.123+01:00"},
               "note":{"type":["string","null"],"default":null},
               "author":{"type":"object","properties":{"name":{"type":"string","default":"\"quoted\""}}}
            }}
            """);
        var design = new StructuredModelPreviewRequest(new() { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = source } },
            new("", [new("rank"), new("score"), new("active"), new("label"), new("when"), new("note"), new("author", [new("name")])]),
            "Entry", "Entries");
        var preview = await fixture.Models.PreviewAsync(design, default);
        Assert.IsNotNull(preview.Model, JsonSerializer.Serialize(preview.Diagnostics));
        var definition = new AscModelDefinition(preview.Format, preview.Dialect, "1.0.0",
            AscStructuredEvidence.Digest(preview.Model.Value), preview.Model.Value);
        var model = new CsdlDocumentModel(new(new("store", "entries", "revision", definition.Digest),
            "Entries", definition, null, null, null));
        var defaults = model.HistoricalDefaults();
        Assert.AreEqual(7L, defaults.GetProperty("rank").GetProperty("value").GetInt64());
        Assert.AreEqual(12.125m, defaults.GetProperty("score").GetProperty("value").GetDecimal());
        Assert.IsTrue(defaults.GetProperty("active").GetProperty("value").GetBoolean());
        Assert.AreEqual("valid", defaults.GetProperty("label").GetProperty("value").GetString());
        Assert.AreEqual("2026-03-01T10:20:30.123+01:00", defaults.GetProperty("when").GetProperty("value").GetString());
        Assert.IsTrue(defaults.GetProperty("note").GetProperty("missing").GetBoolean());
        Assert.IsFalse(defaults.GetProperty("note").TryGetProperty("value", out _));
        Assert.AreEqual("\"quoted\"", defaults.GetProperty("author").GetProperty("fields").GetProperty("name").GetProperty("value").GetString());

        var stored = model.ValidateTargetRecord(Json("""{"Id":"00112233-4455-6677-8899-aabbccddeeff","rank":null,"active":false}"""));
        Assert.AreEqual(JsonValueKind.Null, stored.Value.GetProperty("rank").ValueKind);
        Assert.IsFalse(stored.Value.GetProperty("active").GetBoolean());
        Assert.IsFalse(stored.Value.TryGetProperty("score", out _));
    }

    [TestMethod]
    public async Task PublishedAndInlineInputsProduceTheSameModelWithDistinctImmutableProvenance()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var schemas = fixture.Schemas;
        var source = await schemas.CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SchemaResourceKinds.Schema,
            Metadata = new() { Name = "rss" },
            Definition = new() { DisplayName = "RSS", Format = SchemaFormatIds.JsonSchema, Content = Feed }
        }, default);
        var first = await schemas.PublishAsync(fixture.Owner, Default, "rss", "1.0.0", default);
        var reference = new SchemaVersionReference { Name = "rss", Version = first.Value.Version, ScopeRef = fixture.Owner };
        var design = new StructuredModelPreviewRequest(new() { Reference = reference },
            new("/items", [new("author", [new("name")])]), "Entry", "Entries");
        var models = fixture.Models;
        var writes = fixture.Resources.Writes;
        var preview = await models.PreviewAsync(design, default);
        var inline = await models.PreviewAsync(design with
        {
            Source = new() { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = Feed } }
        }, default);
        Assert.IsNotNull(preview.Model, JsonSerializer.Serialize(preview.Diagnostics));
        Assert.IsNotNull(inline.Model);
        Assert.IsTrue(JsonElement.DeepEquals(preview.Model.Value, inline.Model.Value));
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(preview.Mapping), JsonSerializer.SerializeToElement(inline.Mapping)));
        Assert.AreEqual("name", preview.Mapping!.Properties.Single().Children.Single().SourceName);
        var evidence = preview.Evidence.GetProperty("source");
        Assert.AreEqual(first.Value.SchemaUid, evidence.GetProperty("schemaUid").GetGuid());
        Assert.AreEqual(first.Value.DefinitionHash, evidence.GetProperty("definitionHash").GetString());
        Assert.AreEqual(first.Value.Version, evidence.GetProperty("source").GetProperty("version").GetString());
        Assert.AreNotEqual(preview.Fingerprint, inline.Fingerprint);
        var create = new CreateStructuredModelSchemaRequest("entries", "Entries", Default, design, preview.Fingerprint);
        var stale = await Assert.ThrowsExactlyAsync<SchemaValidationException>(() =>
            models.CreateSchemaAsync(create with { Design = design with { EntitySet = "Other" } }, default));
        Assert.AreEqual("structured_model_preview_stale", stale.Code);
        var foreign = reference with { ScopeRef = ResourceScopeRef.Workspace(Guid.NewGuid()) };
        var denied = await Assert.ThrowsExactlyAsync<SchemaBindingResolutionException>(() =>
            models.CreateSchemaAsync(create with { Design = design with { Source = new() { Reference = foreign } } }, default));
        Assert.AreEqual("schema_reference_forbidden", denied.Code);
        Assert.AreEqual(writes, fixture.Resources.Writes);

        var saved = await models.CreateSchemaAsync(create, default);
        await schemas.PutAsync(fixture.Owner, Default, "rss", source.Value.Definition with
        {
            Content = Json("""{"type":"object","properties":{"other":{"type":"string"}}}""")
        }, source.ETag, default);
        var second = await schemas.PublishAsync(fixture.Owner, Default, "rss", "2.0.0", default);
        Assert.AreNotEqual(first.Value.DefinitionHash, second.Value.DefinitionHash);
        var retained = await schemas.GetExactAsync(fixture.Owner, Default, "entries", default);
        Assert.AreEqual(saved.Value.Uid, retained!.Value.Uid);
        Assert.IsTrue(JsonElement.DeepEquals(preview.Model.Value, retained.Value.Definition.Content));
        Assert.IsTrue(JsonElement.DeepEquals(preview.Evidence, retained.Value.Definition.SourceEvidence!.Value));
        Assert.AreEqual(preview.Fingerprint, (await models.PreviewAsync(design, default)).Fingerprint);
    }

    [TestMethod]
    [DataRow("type", "incompatible_type")]
    [DataRow("cardinality", "incompatible_cardinality")]
    [DataRow("required", "unmapped_required_target")]
    [DataRow("key", "invalid_business_key")]
    [DataRow("invalid-default", "unsupported_default")]
    [DataRow("default", null)]
    public async Task ExistingModelChecksTheSelectedContractWithoutRegeneratingIt(string change, string? expected)
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var title = change switch
        {
            "type" => """{"$Type":"Edm.Boolean","$Nullable":true}""",
            "cardinality" => """{"$Type":"Edm.String","$Collection":true,"$Nullable":true}""",
            _ => """{"$Type":"Edm.String","$Nullable":true}"""
        };
        var additional = change switch
        {
            "required" => ""","rank":{"$Type":"Edm.Int32"}""",
            "default" => ""","rank":{"$Type":"Edm.Int32","$DefaultValue":7}""",
            _ => ""
        };
        var target = Model(title, additional, change == "key" ? "Edm.String" : "Edm.Guid");
        var source = change == "invalid-default"
            ? Json("""{"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{"title":{"type":"string","default":7}}}}}}""")
            : Feed;
        var design = new StructuredModelPreviewRequest(new() { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = source } },
            new("/items", [new("title")]), "Entry", "Entries", ExistingModel: target);
        var preview = await fixture.Models.PreviewAsync(design, default);
        Assert.IsNull(preview.Model);
        Assert.AreEqual(0, fixture.Resources.Writes);
        if (expected is null)
        {
            Assert.IsNotNull(preview.Mapping, JsonSerializer.Serialize(preview.Diagnostics));
            Assert.AreEqual("title", preview.Mapping.Properties.Single().SourceName);
        }
        else
        {
            Assert.IsNull(preview.Mapping);
            Assert.Contains(expected, preview.Diagnostics.Select(issue => issue.Code).ToArray());
        }
    }

    [TestMethod]
    public async Task AdoptionPreviewChecksDefaultsWithoutWritingAndRechecksTheProviderBeforeRetainingARevision()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var owner = fixture.Owner;
        var store = await fixture.CreateStoreAsync();
        var stores = fixture.Stores;
        var empty = await stores.GetAsync(owner, Default, store.Name, default);
        const string title = """{"$Type":"Edm.String","$Nullable":true}""";
        var first = await stores.AdoptAsync(owner, Default, store.Name, new("1.0.0", SchemaFormatIds.CsdlJson,
            Model(title)), empty.ETag, default);
        var original = first.Value.ModelRevisions.Single();
        var set = original.EntitySets.Single();
        var mapping = new DataMaterializationReference(new(owner, Default, DataMaterializationKinds.DataMaterialization, "feed"),
            Guid.NewGuid(), "1.0.0", "mapping-hash");
        var producer = new StoreProducerBinding(Guid.NewGuid(), new(new(new(owner, Default, "DataSource", "feed"), Guid.NewGuid(), 1),
            new(set.Uid), new(TimeSpan.FromMinutes(10), false), mapping),
            new(Guid.NewGuid(), "publication", "digest", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        fixture.Resources.Add(first.Value with { Producers = [producer] });

        var second = Candidate("2.0.0", ""","rank":{"$Type":"Edm.Int64","$Nullable":true,"$DefaultValue":7}""");
        var writes = fixture.Resources.Writes;
        var preview = await stores.PreviewAdoptionAsync(owner, Default, store.Name, second, first.ETag, default);
        Assert.AreEqual("1.0.0", preview.PreviousVersion);
        Assert.AreEqual(second.ExpectedSchemaHash, preview.DefinitionHash);
        Assert.AreEqual(new StoreModelChange("Entries", "rank", true, null, "7"), preview.Changes.Single());
        Assert.AreEqual(1, preview.ProducerCount);
        Assert.AreEqual(1, preview.MappingCount);
        Assert.AreEqual(1, preview.PublicationCount);
        Assert.AreEqual(writes, fixture.Resources.Writes);
        var b = await stores.AdoptAsync(owner, Default, store.Name, second, first.ETag, default);
        var third = Candidate("3.0.0", ""","rank":{"$Type":"Edm.Int64","$Nullable":true,"$DefaultValue":8}""");
        var changed = await stores.PreviewAdoptionAsync(owner, Default, store.Name, third, b.ETag, default);
        Assert.AreEqual(new StoreModelChange("Entries", "rank", false, "7", "8"), changed.Changes.Single());

        foreach (var refused in new[]
        {
            Candidate("3.0.0", ""","rank":{"$Type":"Edm.Int64","$Nullable":true,"$DefaultValue":"bad"}"""),
            Candidate("3.0.0", ""","rank":{"$Type":"Edm.Int64","$Nullable":true}"""),
            Candidate("3.0.0", ""","rank":{"$Type":"Edm.Int32","$Nullable":true,"$DefaultValue":8}""")
        })
        {
            var failure = await Assert.ThrowsExactlyAsync<StoreException>(() =>
                stores.PreviewAdoptionAsync(owner, Default, store.Name, refused, b.ETag, default));
            Assert.AreEqual("store_model_incompatible", failure.Code);
        }

        fixture.Provider.SetupSequence(port => port.CheckAsync(It.Is<StoreModelTarget>(target => target.Revision.Version == "3.0.0"),
            It.IsAny<StorageResolutionContext>(), default))
            .ThrowsAsync(new StoreException("store_provider_model_incompatible", "Refused."))
            .Returns(Task.CompletedTask);
        var rejected = await Assert.ThrowsExactlyAsync<StoreException>(() =>
            stores.AdoptAsync(owner, Default, store.Name, third, b.ETag, default));
        Assert.AreEqual("store_provider_model_incompatible", rejected.Code);
        Assert.AreEqual(writes + 1, fixture.Resources.Writes);
        var c = await stores.AdoptAsync(owner, Default, store.Name, third, b.ETag, default);
        Assert.AreEqual(writes + 2, fixture.Resources.Writes);
        Assert.AreEqual(store.Uid, c.Value.Uid);
        Assert.AreEqual(original, c.Value.ModelRevisions[0]);
        Assert.AreEqual(b.Value.ModelRevisions[1], c.Value.ModelRevisions[1]);
        Assert.AreEqual(set, c.Value.ModelRevisions[2].EntitySets.Single());
        Assert.AreEqual(producer, c.Value.Producers.Single());

        static AdoptStoreModelRequest Candidate(string version, string extra)
        {
            var binding = Model(title, extra);
            var definition = binding.Inline!;
            return new(version, definition.Format, binding,
                JsonSchemaSelection.DefinitionHash(definition.Format, definition.Dialect, definition.Content));
        }
    }

    [TestMethod]
    [DataRow("\"$Type\":\"Edm.String\",\"$MaxLength\":3", "\"abc\"", "\"abcd\"", "\"def\"")]
    [DataRow("\"$Type\":\"Edm.Decimal\",\"$Precision\":4,\"$Scale\":2", "1.25", "123.45", "99.99")]
    [DataRow("\"$Type\":\"Edm.Decimal\",\"$Precision\":4,\"$Scale\":2", "1.25", "1.234", "1.230")]
    [DataRow("\"$Type\":\"Edm.DateTimeOffset\",\"$Precision\":2", "\"2026-03-01T10:20:30.12Z\"",
        "\"2026-03-01T10:20:30.123Z\"", "\"2026-03-01T10:20:30.13Z\"")]
    public async Task AReplacementDefaultMustFitTheUnchangedPropertyFacets(
        string facets, string original, string invalid, string valid)
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var store = await fixture.CreateStoreAsync();
        var stores = fixture.Stores;
        var empty = await stores.GetAsync(fixture.Owner, Default, store.Name, default);
        var first = await stores.AdoptAsync(fixture.Owner, Default, store.Name, Candidate("1.0.0", original), empty.ETag, default);
        var writes = fixture.Resources.Writes;
        var refused = Candidate("2.0.0", invalid);
        var previewError = await Assert.ThrowsExactlyAsync<StoreException>(() =>
            stores.PreviewAdoptionAsync(fixture.Owner, Default, store.Name, refused, first.ETag, default));
        var adoptionError = await Assert.ThrowsExactlyAsync<StoreException>(() =>
            stores.AdoptAsync(fixture.Owner, Default, store.Name, refused, first.ETag, default));
        Assert.AreEqual("store_model_incompatible", previewError.Code);
        Assert.AreEqual(previewError.Code, adoptionError.Code);
        Assert.AreEqual(writes, fixture.Resources.Writes);
        var accepted = Candidate("2.0.0", valid);
        var preview = await stores.PreviewAdoptionAsync(fixture.Owner, Default, store.Name, accepted, first.ETag, default);
        Assert.AreEqual("title", preview.Changes.Single().PropertyPath);
        var second = await stores.AdoptAsync(fixture.Owner, Default, store.Name, accepted, first.ETag, default);
        Assert.AreEqual(writes + 1, fixture.Resources.Writes);
        Assert.AreEqual(first.Value.ModelRevisions.Single(), second.Value.ModelRevisions[0]);

        AdoptStoreModelRequest Candidate(string version, string literal)
        {
            var binding = Model($"{{{facets},\"$DefaultValue\":{literal}}}");
            var definition = binding.Inline!;
            return new(version, definition.Format, binding,
                JsonSchemaSelection.DefinitionHash(definition.Format, definition.Dialect, definition.Content));
        }
    }

    [TestMethod]
    public async Task BoundedAdoptionPreviewStillChecksEveryEntitySet()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var store = await fixture.CreateStoreAsync();
        var original = await fixture.Stores.GetAsync(fixture.Owner, Default, store.Name, default);
        var first = await fixture.Stores.AdoptAsync(fixture.Owner, Default, store.Name, Candidate("1.0.0", ""),
            original.ETag, default);
        var writes = fixture.Resources.Writes;
        var extra = string.Concat(Enumerable.Range(1, 36).Select(index => $",\"extra{index}\":{{\"$Nullable\":true}}"));
        var preview = await fixture.Stores.PreviewAdoptionAsync(fixture.Owner, Default, store.Name, Candidate("2.0.0", extra),
            first.ETag, default);
        Assert.IsTrue(preview.HasMoreChanges);
        Assert.HasCount(StoreModelAdoptionPreview.MaximumChanges, preview.Changes);
        Assert.AreEqual(writes, fixture.Resources.Writes);
        fixture.Provider.Verify(port => port.CheckAsync(It.Is<StoreModelTarget>(target => target.Revision.Version == "2.0.0"),
            It.IsAny<StorageResolutionContext>(), default), Times.Exactly(2));

        static AdoptStoreModelRequest Candidate(string version, string extra)
        {
            var definition = Model("""{"$Type":"Edm.String"}""", extra).Inline!;
            var content = Json(definition.Content.GetRawText().Replace("\"Entries\":",
                """
                "Other":{"$Collection":true,"$Type":"Fixture.Entry"},"Entries":
                """, StringComparison.Ordinal));
            return new(version, definition.Format, new() { Inline = definition with { Content = content } },
                JsonSchemaSelection.DefinitionHash(definition.Format, definition.Dialect, content));
        }
    }

    [TestMethod]
    public async Task AdoptionRejectsIncompatibleAndStaleChangesBeforePersistingAndKeepsHistoricalSetIdentity()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var owner = fixture.Owner;
        var empty = await fixture.CreateStoreAsync();
        const string title = """{"$Type":"Edm.String","$Nullable":true}""";
        var first = Model(title);
        var stores = fixture.Stores;
        var writes = fixture.Resources.Writes;
        var original = await stores.GetAsync(owner, Default, empty.Name, default);
        var adopted = await stores.AdoptAsync(owner, Default, empty.Name,
            new("1.0.0", SchemaFormatIds.CsdlJson, first), original.ETag, default);
        var revision = adopted.Value.ModelRevisions.Single();
        var set = revision.EntitySets.Single();
        var reference = new StoreReference(new(owner, Default, empty.Kind, empty.Name), empty.Uid, revision.Uid);

        Task<StoredResource<StoreResource>> AdoptAsync(SchemaBinding binding, string? etag = null, string? hash = null)
        {
            var definition = binding.Inline!;
            return stores.AdoptAsync(owner, Default, empty.Name, new("2.0.0", definition.Format, binding,
                hash ?? JsonSchemaSelection.DefinitionHash(definition.Format, definition.Dialect, definition.Content)),
                etag ?? adopted.ETag, default);
        }

        var compatible = Model(title, ""","rank":{"$Type":"Edm.Int32","$DefaultValue":7}""");
        Assert.AreEqual("store_revision_conflict",
            (await Assert.ThrowsExactlyAsync<StoreException>(() => AdoptAsync(compatible, etag: "stale"))).Code);
        Assert.AreEqual("store_model_preview_stale",
            (await Assert.ThrowsExactlyAsync<StoreException>(() => AdoptAsync(compatible, hash: "stale"))).Code);
        var renamed = first with
        {
            Inline = first.Inline! with
            {
                Content = Json(first.Inline.Content.GetRawText().Replace(
                    "\"title\"", "\"renamed\"", StringComparison.Ordinal))
            }
        };
        foreach (var rejected in new[]
        {
            renamed, Model("""{"$Type":"Edm.String"}"""), Model(title, keyType: "Edm.String"),
            Model(title, ""","rank":{"$Type":"Edm.Int32"}""")
        })
        {
            var error = await Assert.ThrowsExactlyAsync<StoreException>(() => AdoptAsync(rejected));
            Assert.AreEqual("store_model_incompatible", error.Code);
        }

        fixture.Provider.Setup(port => port.CheckAsync(It.Is<StoreModelTarget>(target => target.Revision.Version == "2.0.0"),
            It.IsAny<StorageResolutionContext>(), default)).ThrowsAsync(new StoreException("store_provider_model_incompatible", "Refused."));
        var disagreement = await Assert.ThrowsExactlyAsync<StoreException>(() => AdoptAsync(compatible));
        Assert.AreEqual("store_provider_model_incompatible", disagreement.Code);
        Assert.AreEqual(writes + 1, fixture.Resources.Writes);
        Assert.AreEqual(revision, (await stores.GetAsync(owner, Default, empty.Name, default)).Value.ModelRevisions.Single());

        fixture.Provider.Setup(port => port.CheckAsync(It.IsAny<StoreModelTarget>(), It.IsAny<StorageResolutionContext>(), default))
            .Returns(Task.CompletedTask);
        var updated = (await AdoptAsync(compatible)).Value;
        Assert.AreEqual(empty.Uid, updated.Uid);
        Assert.AreEqual(empty.Definition.Storage, updated.Definition.Storage);
        Assert.AreEqual(empty.Definition.ProfileVersion, updated.Definition.ProfileVersion);
        Assert.HasCount(2, updated.ModelRevisions);
        Assert.AreEqual(revision, updated.ModelRevisions[0]);
        Assert.AreNotEqual(revision.Uid, updated.ModelRevisions[1].Uid);
        Assert.AreEqual(set.Uid, updated.ModelRevisions[1].EntitySets.Single().Uid);

        var identity = new ResourceAccessIdentity(updated.Uid, owner, Default, updated.Kind, updated.Generation);
        fixture.Access.Setup(port => port.EvaluateAsync(identity, owner, ResourceAccessAction.Use, default))
            .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
        Assert.AreEqual(revision, (await stores.ResolveAsync(reference, set.Uid, default)).Revision);
        fixture.Access.Setup(port => port.EvaluateAsync(identity, owner, ResourceAccessAction.Use, default))
            .ReturnsAsync(new ResourceAccessDecision(false, ResourceAccessDecisionReasons.GrantMissing));
        Assert.AreEqual("store_use_denied", (await Assert.ThrowsExactlyAsync<StoreException>(() =>
            stores.ResolveAsync(reference, set.Uid, default))).Code);
        fixture.Resources.Add(updated with { Uid = Guid.NewGuid() });
        Assert.AreEqual("store_unavailable", (await Assert.ThrowsExactlyAsync<StoreException>(() =>
            stores.ResolveAsync(reference, set.Uid, default))).Code);
    }

    [TestMethod]
    public async Task InvalidCsdlFailsSchemaResolutionAndAValidUnsupportedScalarFailsProviderValidation()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var target = Model("""{"$Type":"Edm.Double","$Nullable":true}""");
        var design = new StructuredModelPreviewRequest(new() { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = Feed } },
            new("/items", [new("title")]), "Entry", "Entries", ExistingModel: target);
        var invalid = target with { Inline = target.Inline! with { Content = Json("""{"$Version":"4.0"}""") } };
        var malformed = await Assert.ThrowsExactlyAsync<SchemaBindingResolutionException>(() =>
            fixture.Models.PreviewAsync(design with { ExistingModel = invalid }, default));
        Assert.AreEqual("schema_definition_invalid", malformed.Code);

        var valid = await fixture.Models.PreviewAsync(design, default);
        Assert.IsNull(valid.Mapping);
        Assert.Contains("incompatible_type", valid.Diagnostics.Select(issue => issue.Code).ToArray());
        var body = target.Inline.Content;
        var definition = new AscModelDefinition(CsdlDocumentModel.Format, CsdlDocumentModel.Dialect,
            "1.0.0", AscStructuredEvidence.Digest(body), body);
        var binding = new AscModelBinding(new("feed", "entries", "revision", definition.Digest),
            "Entries", definition, null, null, null);
        var unsupported = Assert.ThrowsExactly<AscException>(() => new CsdlDocumentModel(binding));
        Assert.AreEqual("unsupported_model", unsupported.Code);
        Assert.AreEqual(0, fixture.Resources.Writes);
    }

    [TestMethod]
    public async Task MappingAndAnExplicitEvolutionDraftKeepTheExactAdoptionAndPublishedTarget()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var owner = fixture.Owner;
        var schema = Model("""{"$Type":"Edm.String","$Nullable":true}""").Inline!;
        var target = await fixture.Schemas.CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SchemaResourceKinds.Schema,
            Metadata = new() { Name = "entry-model" },
            Definition = new() { DisplayName = "Entry model", Format = schema.Format, Dialect = schema.Dialect, Content = schema.Content }
        }, default);
        var published = (await fixture.Schemas.PublishAsync(owner, Default, target.Value.Name, "1.0.0", default)).Value;
        var binding = new SchemaBinding { Reference = new() { ScopeRef = owner, Name = target.Value.Name, Version = published.Version } };
        var empty = await fixture.CreateStoreAsync();
        var before = await fixture.Stores.GetAsync(owner, Default, empty.Name, default);
        var adopted = await fixture.Stores.AdoptAsync(owner, Default, empty.Name,
            new("1.0.0", schema.Format, binding, published.DefinitionHash), before.ETag, default);
        var revision = adopted.Value.ModelRevisions.Single();
        var writes = fixture.Resources.Writes;
        var draft = new StructuredModelPreviewRequest(new() { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = Feed } },
            new("/items", [new("title")]), "Entry", "Entries", ExistingModel: binding);
        var preview = await fixture.Models.PreviewAsync(draft, default);
        Assert.IsNotNull(preview.Mapping, JsonSerializer.Serialize(preview.Diagnostics));
        Assert.IsNull(preview.Model);
        var evidence = preview.Evidence.GetProperty("target");
        Assert.AreEqual(revision.Model.SchemaUid, evidence.GetProperty("schemaUid").GetGuid());
        Assert.AreEqual(revision.Model.DefinitionHash, evidence.GetProperty("definitionHash").GetString());
        Assert.AreEqual(revision.Model.Source!.Version, evidence.GetProperty("source").GetProperty("version").GetString());

        var extended = draft with { Selection = new("/items", [new("title"), new("author", [new("name")])]) };
        var refused = await fixture.Models.PreviewAsync(extended, default);
        Assert.IsNull(refused.Mapping);
        Assert.Contains("unknown_target_property", refused.Diagnostics.Select(issue => issue.Code).ToArray());
        var proposal = extended with { ExistingModel = null };
        var evolution = await fixture.Models.PreviewAsync(proposal, default);
        Assert.IsNotNull(evolution.Model);
        Assert.AreEqual(writes, fixture.Resources.Writes);
        var saved = await fixture.Models.CreateSchemaAsync(new("entry-proposal", "Proposal", Default, proposal, evolution.Fingerprint), default);
        Assert.AreNotEqual(target.Value.Uid, saved.Value.Uid);
        Assert.AreEqual(writes + 1, fixture.Resources.Writes);
        Assert.AreEqual(adopted.ETag, (await fixture.Stores.GetAsync(owner, Default, empty.Name, default)).ETag);
        Assert.AreEqual(target.ETag, (await fixture.Schemas.GetExactAsync(owner, Default, target.Value.Name, default))!.ETag);
        Assert.AreEqual(preview.Fingerprint, (await fixture.Models.PreviewAsync(draft, default)).Fingerprint);
    }

    [TestMethod]
    public async Task BootstrapAndInteractiveAuthoringKeepTheSameNestedMappingAcrossAnEditAndReplay()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var owner = fixture.Owner;
        var operation = new BootstrapResourceOperationContext("records", Path.GetTempPath(), BootstrapProfileScope.Workspace,
            new(WorkspaceId: owner.TargetId));
        var content = Json("""
            {"type":"object","required":["tags","authors"],"properties":{
                "tags":{"type":"array","items":{"type":"string"}},
                "authors":{"type":"array","items":{"type":"object","properties":{"name":{"type":"string"}}}}
            }}
            """);
        var source = new SchemaBinding { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = content } };
        var design = new DataMaterializationPreviewRequest(new(source, new("", [new("tags"), new("authors", [new("name")])])), owner, Default);
        BootstrapResourceDocument Manifest(DataMaterializationDraft draft) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataMaterializationKinds.DataMaterialization,
            Metadata = new() { Name = "library", Namespace = Default },
            Definition = JsonSerializer.SerializeToElement(new { displayName = "Library", version = "1.0.0", draft }, JsonSerializerOptions.Web)
        };
        var service = fixture.Materializations;
        var handler = fixture.Bootstrap;
        var manifest = Manifest(design.Draft);
        var first = await service.PreviewAsync(design, default);
        Assert.IsNotNull(first.Fingerprint, JsonSerializer.Serialize(first.Diagnostics));
        var plan = await handler.PlanAsync(manifest, operation, new BootstrapPlanningContext(), default);
        Assert.AreEqual(BootstrapResourceDisposition.Create, plan.Disposition);
        var detail = Json(plan.Details!.Single().Description!);
        Assert.AreEqual(first.Fingerprint, detail.GetProperty("fingerprint").GetString());
        Assert.IsTrue(JsonElement.DeepEquals(first.Target!.Content, detail.GetProperty("model")));
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(first.Mapping, JsonSerializerOptions.Web), detail.GetProperty("mapping")));
        Assert.AreEqual(0, fixture.Resources.Writes);
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await handler.ApplyAsync(manifest, operation, default));
        var original = (await service.FindAsync(owner, Default, manifest.Metadata.Name, default))!;
        var version = original.Value.Versions.Single();
        Assert.AreEqual(first.Fingerprint, version.Fingerprint);
        var reference = DataMaterializationService.Reference(original.Value, version);
        var changed = design with { Draft = design.Draft with { Selection = new("", [new("tags")]) } };
        var updated = await service.PreviewAsync(changed, default);
        Assert.IsNotNull(updated.Fingerprint);
        var publish = new PublishDataMaterializationRequest(manifest.Metadata.Name, original.Value.DisplayName, "2.0.0", changed, updated.Fingerprint, "stale");
        Assert.AreEqual("data_materialization_revision_conflict", (await Assert.ThrowsExactlyAsync<StoreException>(
            () => service.PublishAsync(publish, default))).Code);
        var second = await service.PublishAsync(publish with { ExpectedETag = original.ETag }, default);
        Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await handler.ApplyAsync(manifest, operation, default));
        Assert.AreEqual("bootstrap_materialization_version_conflict", (await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => handler.ApplyAsync(Manifest(changed.Draft), operation, default))).Message);
        var edited = (await service.FindAsync(owner, Default, manifest.Metadata.Name, default))!.Value;
        Assert.AreEqual(second.Fingerprint, edited.Versions.Single(item => item.Version == "2.0.0").Fingerprint);
        Assert.AreEqual(2, fixture.Resources.Writes);
        Assert.HasCount(2, edited.Versions);
        var identity = new ResourceAccessIdentity(edited.Uid, owner, Default, edited.Kind, edited.Generation);
        fixture.Access.Setup(port => port.EvaluateAsync(identity, owner, ResourceAccessAction.Use, default))
            .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
        Assert.AreEqual(version, await service.ResolveAsync(reference, owner, default));
        Assert.AreEqual("tags", (await service.ResolveAsync(second, owner, default)).Mapping.Properties.Single().SourceName);
        Assert.AreEqual("data_materialization_version_unavailable", (await Assert.ThrowsExactlyAsync<StoreException>(
            () => service.ResolveAsync(reference with { Fingerprint = second.Fingerprint }, owner, default))).Code);
        var foreign = ResourceScopeRef.Workspace(Guid.NewGuid());
        fixture.Access.Setup(port => port.EvaluateAsync(identity, foreign, ResourceAccessAction.Use, default))
            .ReturnsAsync(new ResourceAccessDecision(false, ResourceAccessDecisionReasons.GrantMissing));
        Assert.AreEqual("data_materialization_use_denied", (await Assert.ThrowsExactlyAsync<StoreException>(
            () => service.ResolveAsync(reference, foreign, default))).Code);
        Assert.AreEqual(2, fixture.Resources.Writes);

        var tagsOnly = Manifest(changed.Draft) with { Metadata = new() { Name = "library-tags", Namespace = Default } };
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await handler.ApplyAsync(tagsOnly, operation, default));
        var imported = (await service.FindAsync(owner, Default, tagsOnly.Metadata.Name, default))!.Value.Versions.Single();
        Assert.AreEqual(second.Fingerprint, imported.Fingerprint);
        Assert.AreEqual("tags", imported.Mapping.Properties.Single().SourceName);
    }

    [TestMethod]
    public async Task ConfirmationResumesOnlyTheReviewedMappingAndRejectsADifferentDestinationOrAdoption()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var owner = fixture.Owner;
        var seeded = await fixture.CreateStoreAsync();
        var writes = fixture.Resources.Writes;
        fixture.Access.Setup(port => port.EvaluateAsync(It.IsAny<ResourceAccessIdentity>(), owner, ResourceAccessAction.Use, default))
            .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
        var source = new SchemaBinding { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = Feed } };
        var draft = new DataMaterializationPreviewRequest(new(source, new("/items", [new("title")])), owner, Default);
        var preview = await fixture.Materializations.PreviewAsync(draft, default);
        Assert.IsNotNull(preview.Fingerprint);
        var publish = new PublishDataMaterializationRequest("articles", "Articles", "1.0.0", draft, preview.Fingerprint);
        var create = new CreateStoreRequest(seeded.Name, seeded.Definition.DisplayName, owner, Default,
            ProfileVersion: seeded.Definition.ProfileVersion);
        var request = new ConfirmDataMaterializationRequest(publish, NewSpace: create, ModelVersion: "1.0.0");
        var failed = await Assert.ThrowsExactlyAsync<StoreException>(() => fixture.Bindings.ConfirmAsync(
            request with { Publication = publish with { ExpectedFingerprint = "stale" } }, default));
        Assert.AreEqual("data_materialization_preview_stale", failed.Code);
        Assert.AreEqual(writes, fixture.Resources.Writes);

        fixture.Provider.SetupSequence(port => port.CheckAsync(It.IsAny<StoreModelTarget>(), It.IsAny<StorageResolutionContext>(), default))
            .ThrowsAsync(new StoreException("store_provider_model_incompatible", "Refused."))
            .Returns(Task.CompletedTask)
            .Returns(Task.CompletedTask);
        var refused = await Assert.ThrowsExactlyAsync<StoreException>(() => fixture.Bindings.ConfirmAsync(request, default));
        Assert.AreEqual("store_provider_model_incompatible", refused.Code);
        Assert.AreEqual(writes + 1, fixture.Resources.Writes);
        var previous = (await fixture.Materializations.FindAsync(owner, Default, publish.Name, default))!.Value;
        var reviewed = DataMaterializationService.Reference(previous, previous.Versions.Single());
        Assert.IsEmpty((await fixture.Stores.GetAsync(owner, Default, seeded.Name, default)).Value.ModelRevisions);
        Assert.IsNotNull(create.ProfileVersion);
        foreach (var collision in new[]
        {
            create with { DisplayName = "Other" },
            create with { ProfileVersion = create.ProfileVersion with { Uid = Guid.NewGuid() } }
        })
        {
            Assert.AreEqual("data_materialization_destination_conflict", (await Assert.ThrowsExactlyAsync<StoreException>(
                () => fixture.Bindings.ConfirmAsync(request with { NewSpace = collision }, default))).Code);
            Assert.AreEqual(writes + 1, fixture.Resources.Writes);
        }
        var accepted = await fixture.Bindings.ConfirmAsync(request, default);
        Assert.AreEqual(reviewed, accepted.Materialization);
        Assert.AreEqual(seeded.Uid, accepted.Destination.Uid);
        Assert.AreEqual(accepted, await fixture.Bindings.ConfirmAsync(request, default));
        Assert.AreEqual(writes + 2, fixture.Resources.Writes);

        var changed = draft with { Draft = draft.Draft with { Selection = new("/items", [new("author", [new("name")])]) } };
        var alternative = await fixture.Materializations.PreviewAsync(changed, default);
        Assert.IsNotNull(alternative.Fingerprint);
        var mismatch = new ConfirmDataMaterializationRequest(publish with
        { Name = "incompatible", Design = changed, ExpectedFingerprint = alternative.Fingerprint }, accepted.Destination, accepted.EntitySetUid);
        Assert.AreEqual("data_materialization_destination_incompatible", (await Assert.ThrowsExactlyAsync<StoreException>(
            () => fixture.Bindings.ConfirmAsync(mismatch, default))).Code);
        Assert.AreEqual(writes + 2, fixture.Resources.Writes);
        Assert.AreEqual(accepted.Destination.ModelRevisionUid,
            (await fixture.Stores.GetAsync(owner, Default, seeded.Name, default)).Value.ModelRevisions.Single().Uid);

        var other = (await fixture.Stores.CreateAsync(create with { Name = "feed-copy" }, default)).Value;
        var beforeReuse = fixture.Resources.Writes;
        var reused = await fixture.Bindings.BindAsync(new(reviewed, NewSpace: create with { Name = other.Name },
            ModelVersion: "1.0.0"), default);
        Assert.AreEqual(accepted.Materialization, reused.Materialization);
        Assert.AreEqual(other.Uid, reused.Destination.Uid);
        Assert.AreNotEqual(accepted.Destination.ModelRevisionUid, reused.Destination.ModelRevisionUid);
        Assert.AreNotEqual(accepted.EntitySetUid, reused.EntitySetUid);
        Assert.AreEqual(beforeReuse + 1, fixture.Resources.Writes);
    }

    private static SchemaBinding Model(string title, string additional = "", string keyType = "Edm.Guid")
    {
        var content = Json($$$"""
            {
                "$Version":"4.01","$EntityContainer":"Fixture.Container",
                "Fixture":{
                    "Entry":{"$Kind":"EntityType","$Key":["Id"],"Id":{"$Type":"{{{keyType}}}"},"title":{{{title}}}{{{additional}}}},
                    "Container":{"$Kind":"EntityContainer","Entries":{"$Collection":true,"$Type":"Fixture.Entry"}}
                }
            }
            """);
        return new() { Inline = new() { Format = SchemaFormatIds.CsdlJson, Dialect = "4.01", Content = content } };
    }

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    private sealed class Fixture
    {
        private static readonly StoreOperationRequirement[] Operations = [new("check_model", AscDocuments.Profile, "1.0.0")];
        private readonly StoreProfileManagementService profiles;
        private readonly CurrentRequestContext context = new();
        private readonly RequestContext caller = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        public Fixture()
        {
            Resources = new(context);
            var hierarchy = new Mock<IResourceScopeResolver>(MockBehavior.Loose);
            hierarchy.Setup(port => port.ResolveAsync(Owner, default))
                .ReturnsAsync(new ResolvedResourceScope(new(1, Owner, ResourceScopeKind.Workspace, Owner.TargetKey, null), []));
            var authorization = new Mock<IAuthorizationService>(MockBehavior.Strict);
            authorization.Setup(port => port.EnsurePermissionAsync(caller, AuthorizationPermissions.ResourcesWrite, default))
                .Returns(Task.CompletedTask);
            var scopes = new ResourceScopeOperationService(context, context, authorization.Object, null!, null!, hierarchy.Object);
            var use = new DescendantResourceUseAuthorizer(hierarchy.Object);
            var formats = new SchemaFormatRegistry([new BuiltinJsonSchemaFormatHandler(), new BuiltinCsdlJsonFormatHandler()]);
            var audit = new Mock<ISecurityAuditWriter>(MockBehavior.Loose);
            audit.Setup(port => port.WriteAsync(It.IsAny<SecurityAuditWrite>(), default)).Returns(Task.CompletedTask);
            var clock = new FakeTimeProvider();
            Schemas = new(Resources, scopes, use, formats, audit.Object, clock);
            var resolver = new ManagementSchemaBindingResolver(Schemas, use, formats);
            Materializations = new(Resources, scopes, Access.Object, resolver, clock);
            Bootstrap = new(Materializations, resolver);
            Models = new StructuredModelAuthoring(resolver, scopes, Schemas);
            var storages = new Mock<IStorageResolver>();
            var implementation = new Mock<IStoreProfileImplementationResolver>();
            implementation.Setup(port => port.ValidateAsync(It.IsAny<ProtectedStorageContext>(), It.IsAny<StoreTypeVersionReference>(),
                It.IsAny<JsonElement>(), It.IsAny<IReadOnlyList<StoreOperationRequirement>>(), default))
                .ReturnsAsync(new StoreProfileImplementation(null!, null, "sha256:schema", Operations));
            profiles = new(Resources, scopes, Access.Object, storages.Object, resolver, implementation.Object, clock);
            Stores = new(Resources, scopes, resolver, storages.Object, Access.Object, Provider.Object,
                [new CsdlStoreModelFormat(new())], clock, profiles: profiles);
            Bindings = new(Materializations, Stores, Schemas, scopes);
        }

        public async Task<StoreResource> CreateStoreAsync()
        {
            var storage = new StorageRevisionReference(new(Owner, Default, "Storage", "shared"), Guid.NewGuid(), 1, "binding");
            var profile = await profiles.CreateAsync(new("documents",
                new("Documents", storage, new("fixture", "1.0.0", "sha256:type"), Json("{}"), Operations), Owner, Default), default);
            var published = await profiles.PublishAsync(Owner, Default, profile.Value.Name, "1.0.0", profile.ETag, default);
            var identity = new ResourceAccessIdentity(profile.Value.Uid, Owner, Default, StoreProfileKinds.Definition, profile.Value.Generation);
            Access.Setup(port => port.EvaluateAsync(identity, Owner, ResourceAccessAction.Use, default))
                .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
            return (await Stores.CreateAsync(new("feed", "Feed", Owner, Default,
                ProfileVersion: StoreProfileManagementService.Reference(published.Value)), default)).Value;
        }

        public Mock<IStoreProviderValidation> Provider { get; } = new(MockBehavior.Loose);
        public Mock<IResourceAccessPolicyService> Access { get; } = new(MockBehavior.Strict);
        public IDisposable Enter() => context.Push(caller);
        public ResourceScopeRef Owner => ResourceScopeRef.Workspace(caller.WorkspaceId);
        public MemoryResourceStore Resources { get; }
        public SchemaManagementService Schemas { get; }
        public DataMaterializationService Materializations { get; }
        public DataMaterializationBootstrapResourceHandler Bootstrap { get; }
        public IStructuredModelAuthoring Models { get; }
        public StoreService Stores { get; }
        public DataMaterializationBindingService Bindings { get; }
    }
}
