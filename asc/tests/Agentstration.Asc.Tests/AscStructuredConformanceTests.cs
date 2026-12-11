using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Asc.Samples.StructuredDocuments;

namespace Agentstration.Asc.Tests;

[TestClass]
public sealed class AscStructuredConformanceTests
{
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
}
