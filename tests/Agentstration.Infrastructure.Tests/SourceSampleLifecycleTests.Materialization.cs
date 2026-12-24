using System.Text.Json;
using Agentstration.DataSpaces;
using Agentstration.Infrastructure.Schemas;
using Agentstration.Infrastructure.Storage;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class SourceSampleLifecycleTests
{
    [TestMethod]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    public async Task MaterializationPreviewUsesOnlyTheCapturedSampleAndKeepsItsSchemaRecommendationAtExpiry(int count)
    {
        var fixture = new Fixture();
        using var owner = fixture.Context.Push(fixture.Owner);
        var resolver = new ManagementSchemaBindingResolver(null!, null!, fixture.Formats);
        var materializations = new DataMaterializationService(fixture.Resources, null!, fixture.Access.Object, resolver, fixture.Clock);
        var samples = new DataMaterializationSamples(fixture.Service, materializations, null!, new(), new(), fixture.Clock);
        var source = new SchemaBinding
        {
            Inline = new()
            {
                Format = SchemaFormatIds.JsonSchema,
                Content = Json("""
                    {
                        "type":"object","properties":{
                            "dataset":{"type":"string"},
                            "items":{"type":"array","items":{"type":"object","required":["tags","authors"],"properties":{
                                "tags":{"type":"array","items":{"type":"string"}},
                                "authors":{"type":"array","items":{"type":"object","properties":{"name":{"type":"string"}}}}
                            }}}
                        }
                    }
                    """)
            }
        };
        var design = new DataMaterializationPreviewRequest(new(source), fixture.Scope, ResourceNamespace.Default);
        var before = await materializations.PreviewAsync(design, default);
        Assert.IsNotNull(before.Fingerprint, JsonSerializer.Serialize(before.Diagnostics));
        Assert.AreEqual("/items", before.Recommendation.Recommended?.SourcePointer);
        Assert.IsNotNull(before.Mapping);
        CollectionAssert.AreEquivalent(new[] { "tags", "authors" }, before.Mapping.Properties.Select(p => p.SourceName).ToArray());

        var raw = await fixture.Service.AcquireAsync(new(fixture.Acquisition), default);
        var input = Enumerable.Range(0, count).Select(i => new
        {
            tags = new[] { "tag-" + i, "shared" },
            authors = Enumerable.Range(0, i).Select(j => new { name = "author-" + j }).ToArray()
        }).ToArray();
        fixture.ReturnResponse(raw, JsonSerializer.Serialize(new { dataset = "feed", items = input }));
        await fixture.Service.ProcessNextAsync(default);
        var request = new PreviewDataMaterializationSampleRequest(raw.Id, design, before.Fingerprint);
        var preview = await samples.PreviewAsync(request, default);
        Assert.AreEqual(count, preview.ObservedCount);
        Assert.HasCount(count, preview.Records);
        for (var i = 0; i < count; i++)
        {
            Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(input[i].tags), preview.Records[i].GetProperty("tags")));
            Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(input[i].authors), preview.Records[i].GetProperty("authors")));
        }

        var edited = design with { Draft = design.Draft with { Selection = new("/items", [new("tags")]) } };
        var stale = await Assert.ThrowsExactlyAsync<DataSpaceException>(() =>
            samples.PreviewAsync(request with { Design = edited }, default));
        Assert.AreEqual("data_materialization_preview_stale", stale.Code);
        var revised = await materializations.PreviewAsync(edited, default);
        Assert.IsNotNull(revised.Fingerprint);
        Assert.AreEqual("tags", revised.Mapping!.Properties.Single().SourceName);
        Assert.IsFalse(revised.Target!.Content.GetProperty("Structured").GetProperty("Record").TryGetProperty("authors", out _));
        var selected = await samples.PreviewAsync(new(raw.Id, edited, revised.Fingerprint), default);
        Assert.HasCount(count, selected.Records);
        for (var i = 0; i < count; i++)
        {
            Assert.IsFalse(selected.Records[i].TryGetProperty("authors", out _));
            Assert.IsTrue(JsonElement.DeepEquals(preview.Records[i].GetProperty("tags"), selected.Records[i].GetProperty("tags")));
        }

        fixture.Clock.Now = raw.ExpiresAt;
        var expired = await Assert.ThrowsExactlyAsync<DataSpaceException>(() => samples.PreviewAsync(request, default));
        Assert.AreEqual("data_materialization_sample_unavailable", expired.Code);
        Assert.AreEqual(before.Fingerprint, (await materializations.PreviewAsync(design, default)).Fingerprint);
        Assert.AreEqual(0, fixture.Resources.Writes);
        fixture.VerifySingleAcquisition();
    }
}
