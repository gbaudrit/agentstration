using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Asc.Samples.StructuredDocuments;

namespace Agentstration.Asc.Tests;

[TestClass]
public sealed class AscStructuredConformanceTests
{
    [TestMethod]
    [TestCategory("Unit")]
    public void MappedRecordCountUsesPublicationLimitAndNestedArraysKeepTheirBound()
    {
        var limits = new AscStructuredIngestionLimits { MaximumRecordsPerPublication = 3, MaximumJsonArrayItems = 2 };
        AscDocumentValidation.ValidateIngestionInput(Json("""{"items":[{},{},{}]}"""), "/items", limits);

        var overflow = Assert.Throws<AscException>(() => AscDocumentValidation.ValidateIngestionInput(
            Json("""{"items":[{},{},{},{}]}"""), "/items", limits));
        Assert.AreEqual("structured_ingestion_records_limit", overflow.Code);
        StringAssert.Contains(overflow.Message, "received 4 documents");
        StringAssert.Contains(overflow.Message, "limit is 3");

        var nested = Assert.Throws<AscException>(() => AscDocumentValidation.ValidateIngestionInput(
            Json("""{"items":[{"nested":[1,2,3]}]}"""), "/items", limits));
        Assert.AreEqual("limit_exceeded", nested.Code);
    }

    [TestMethod]
    [TestCategory("Component")]
    public void ProtectedBindingRoundTripsWithoutIngestionDefinitions()
    {
        var binding = StructuredSampleAccess.ModelBinding with { Source = null, Mapping = null, IngestionProfile = null };
        var materialized = AscValidation.Parse<AscModelBinding>(JsonSerializer.SerializeToElement(binding, AscContract.JsonOptions));
        var target = new AscDocumentSelection("sample") { Target = StructuredSampleAccess.ModelBinding.Target };
        AscStructuredEvidence.ValidateBinding(materialized, target);
        Assert.AreEqual(binding.Model.Digest, materialized.Model.Digest);
        Assert.IsNull(materialized.Mapping);
    }

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
