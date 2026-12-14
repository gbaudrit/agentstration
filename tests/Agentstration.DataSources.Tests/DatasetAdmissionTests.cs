using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Resources;

namespace Agentstration.DataSources.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class DatasetAdmissionTests
{
    [TestMethod]
    public void OperationParametersMustContainTheRequiredDataset()
    {
        var schema = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","required":["dataset"],"properties":{"dataset":{"type":"string"}},"additionalProperties":false}
            """);

        var error = Assert.ThrowsExactly<DataSourceValidationException>(() => DataSourceDatasetCompositionService.ValidateValue(
            schema, JsonSerializer.SerializeToElement(new { })));

        Assert.AreEqual("data_source_parameters_invalid", error.Code);
        DataSourceDatasetCompositionService.ValidateValue(schema, JsonSerializer.SerializeToElement(new { dataset = "alpha" }));
    }

    [TestMethod]
    [DataRow("../")]
    [DataRow("/")]
    [DataRow("foreign")]
    [DataRow("a/../../")]
    [DataRow("datasets/other/")]
    public void DatasetPartitionRejectsUnboundedOrReservedPrefixes(string prefix)
    {
        var source = Dataset(prefix);

        var error = Assert.ThrowsExactly<DataSourceValidationException>(() => DataSourceDatasetCompositionService.Partition(source));

        Assert.AreEqual("data_source_rule_invalid", error.Code);
    }

    [TestMethod]
    [DataRow(false, "data_source_connection_override")]
    [DataRow(true, "data_source_composition_required")]
    public void DatasetAdmissionRejectsConnectionConfigurationAndLegacyProfile(bool useLegacyProfile, string code)
    {
        var source = Dataset("permitted/");
        DataSourceManagementService.Validate(source);
        var invalid = useLegacyProfile
            ? source.Definition with { Profile = new("legacy") }
            : source.Definition with { Configuration = JsonSerializer.SerializeToElement(new { credential = "override" }) };

        var error = Assert.ThrowsExactly<DataSourceValidationException>(() => DataSourceManagementService.Validate(source with { Definition = invalid }));

        Assert.AreEqual(code, error.Code);
    }

    private static DataSourceResource Dataset(string prefix)
    {
        var operation = new ConnectedServiceOperationRevisionReference(
            new(ResourceScopeRef.Instance, ResourceNamespace.Default, "ConnectedServiceOperation", "fixture-read"), Guid.NewGuid(), 1, "digest");
        return new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSource,
            Metadata = new() { Name = "dataset" },
            ScopeRef = ResourceScopeRef.Instance,
            Uid = Guid.NewGuid(),
            Definition = new()
            {
                DisplayName = "Dataset",
                Dataset = new(new(new(ResourceScopeRef.Instance, ResourceNamespace.Default, "Storage", "fixture-storage"), Guid.NewGuid(), 1, "binding"),
                    new(Prefix: prefix), new(operation, JsonSerializer.SerializeToElement(new { dataset = "alpha" })))
            }
        };
    }
}
