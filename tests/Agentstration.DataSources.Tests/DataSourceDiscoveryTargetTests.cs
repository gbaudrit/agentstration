using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Resources;

namespace Agentstration.DataSources.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class DataSourceDiscoveryTargetTests
{
    private static readonly Guid SourceUid = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid PrincipalId = new("00000000-0000-0000-0000-000000000002");
    private static readonly Guid TenantId = new("00000000-0000-0000-0000-000000000003");
    private static readonly Guid WorkspaceId = new("00000000-0000-0000-0000-000000000004");
    private static readonly Guid DiscoveryUid = new("00000000-0000-0000-0000-000000000005");
    private static readonly ResourceNamespace SourceNamespace = ResourceNamespace.Parse("analytics");
    private static readonly JsonElement Opaque = JsonSerializer.Deserialize<JsonElement>(
        """{"PascalCase":{"InnerKey":["value",42,true,null]},"pascalCase":"distinct","UPPER_CASE":false}""");
    private static readonly JsonElement Parameters = JsonSerializer.SerializeToElement(new { Query = Opaque });
    private static readonly JsonElement Configuration = JsonSerializer.SerializeToElement(new { ExtensionData = Opaque });

    [TestMethod]
    public void DiscoveryInputPreservesTheAcceptedCallerAndOpaqueJson()
    {
        var discovery = Discovery();

        var input = DataSourceDiscoveryService.FlowInput(discovery, discovery.Composition.Profile, WorkspaceId);

        AssertFlowFields(input);
        Assert.AreEqual("first-discovery", input.GetProperty("discoveryId").GetString());
    }

    [TestMethod]
    public void AcquisitionInputPreservesThePromotedTargetAndOpaqueJson()
    {
        var target = Target(Discovery());
        var acquisition = new DataSourceAcquisitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceAcquisition,
            Metadata = new() { Name = "selected-acquisition" },
            DataSourceScopeRef = target.DataSourceScopeRef,
            DataSourceUid = SourceUid,
            DataSourceName = "catalog",
            DataSourceNamespace = SourceNamespace,
            DataSourceGeneration = 3,
            Target = target,
            Composition = new() { Profile = target.Profile, Flow = target.Profile.AcquisitionFlow },
            SourceConfiguration = Configuration,
            Parameters = Parameters,
            FlowRunId = "acquire-run",
            State = DataSourceAcquisitionState.Pending,
            CorrelationId = "caller-correlation",
            RequestHash = "acquire-request",
            CreatedBy = PrincipalId,
            TenantId = TenantId,
            WorkspaceId = WorkspaceId,
            CreatedAt = DateTimeOffset.UnixEpoch
        };

        var input = DataSourceAcquisitionService.FlowInput(acquisition, WorkspaceId);

        AssertFlowFields(input);
        Assert.AreEqual("selected-acquisition", input.GetProperty("acquisitionId").GetString());
        var selected = input.GetProperty("target");
        Assert.AreEqual("documents", selected.GetProperty("choiceId").GetString());
        Assert.AreEqual(DiscoveryUid, selected.GetProperty("discoveryUid").GetGuid());
        Assert.IsTrue(JsonElement.DeepEquals(Opaque, selected.GetProperty("selector")));
        Assert.IsTrue(JsonElement.DeepEquals(input.GetProperty("profile"), selected.GetProperty("profile")));
    }

    [TestMethod]
    public void OnlyANewerSuccessfulDiscoveryOfTheSameSourceMakesThePinnedTargetStale()
    {
        var original = Discovery();
        var target = Target(original);
        var source = new DataSourceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Uid = SourceUid,
            Generation = target.DataSourceGeneration
        };
        var rediscovery = original with
        {
            Metadata = new() { Name = "rediscovery" },
            Uid = new("00000000-0000-0000-0000-000000000006"),
            CompletedAt = original.CompletedAt!.Value.AddMinutes(1)
        };
        var otherSource = rediscovery with
        {
            DataSourceUid = new("00000000-0000-0000-0000-000000000007"),
            CompletedAt = rediscovery.CompletedAt!.Value.AddMinutes(2)
        };
        var failed = rediscovery with
        {
            State = DataSourceDiscoveryState.Failed,
            CompletedAt = rediscovery.CompletedAt.Value.AddMinutes(1)
        };

        var latest = DataSourceTargetFreshness.LatestSuccessful(SourceUid, [otherSource, failed, original]);
        var current = DataSourceTargetFreshness.Evaluate(target, source, original.Composition.Profile, latest);
        Assert.IsFalse(current.Stale);
        Assert.IsEmpty(current.StalenessReasons);
        DataSourceTargetFreshness.EnsureCurrent(current);

        latest = DataSourceTargetFreshness.LatestSuccessful(SourceUid, [original, otherSource, rediscovery, failed]);
        var stale = DataSourceTargetFreshness.Evaluate(target, source, original.Composition.Profile, latest);
        Assert.IsTrue(stale.Stale);
        const string reason = "A newer successful discovery exists; explicitly reconcile or promote a new target.";
        CollectionAssert.AreEqual(new[] { reason }, stale.StalenessReasons.ToArray());
        var error = Assert.ThrowsExactly<DataSourceAcquisitionException>(() => DataSourceTargetFreshness.EnsureCurrent(stale));
        Assert.AreEqual("data_source_acquisition_target_stale", error.Code);
        Assert.AreEqual(reason, error.Message);
        Assert.AreEqual(original.Uid, stale.Target.DiscoveryUid);
        Assert.AreEqual(original.Name, stale.Target.DiscoveryId);
        Assert.AreEqual("documents", stale.Target.ChoiceId);
        Assert.IsTrue(JsonElement.DeepEquals(Opaque, stale.Target.Selector));
    }

    private static void AssertFlowFields(JsonElement input)
    {
        Assert.AreEqual("analytics/catalog", input.GetProperty("dataSourceId").GetString());
        Assert.AreEqual(SourceUid, input.GetProperty("dataSourceUid").GetGuid());
        Assert.AreEqual(3L, input.GetProperty("dataSourceGeneration").GetInt64());
        Assert.AreEqual("caller-correlation", input.GetProperty("correlationId").GetString());
        var caller = input.GetProperty("caller");
        Assert.AreEqual(PrincipalId, caller.GetProperty("principalId").GetGuid());
        Assert.AreEqual(TenantId, caller.GetProperty("tenantId").GetGuid());
        Assert.AreEqual(WorkspaceId, caller.GetProperty("workspaceId").GetGuid());
        var profile = input.GetProperty("profile");
        Assert.AreEqual("targeted", profile.GetProperty("name").GetString());
        Assert.IsFalse(profile.TryGetProperty("Name", out _));
        Assert.AreEqual("target-acquire", profile.GetProperty("acquisitionFlow").GetProperty("name").GetString());
        var schema = profile.GetProperty("definition").GetProperty("configurationSchema");
        Assert.IsTrue(schema.GetProperty("properties").TryGetProperty("ExtensionData", out _));
        Assert.IsTrue(JsonElement.DeepEquals(Opaque, schema.GetProperty("ExtensionHints")));
        Assert.IsTrue(JsonElement.DeepEquals(Configuration, input.GetProperty("sourceConfiguration")));
        Assert.IsTrue(JsonElement.DeepEquals(Parameters, input.GetProperty("parameters")));
    }

    private static DataSourceDiscoveryResource Discovery()
    {
        var acquire = new ResolvedDataSourceFlowBinding("target-acquire", SourceNamespace, "1.0.0", false,
            null, null, DataSourceFlowContracts.Acquisition, "acquire-digest");
        var discover = acquire with { Name = "target-discover", Contract = DataSourceFlowContracts.Discovery };
        var profile = new ResolvedDataSourceProfile
        {
            Name = "targeted",
            Namespace = SourceNamespace,
            ScopeRef = ResourceScopeRef.Instance,
            Uid = new("00000000-0000-0000-0000-000000000008"),
            Generation = 2,
            Version = "1.0.0",
            DefinitionHash = "profile-definition",
            DependencyHash = "profile-dependencies",
            AcquisitionFlow = acquire,
            DiscoveryFlow = discover,
            Definition = new()
            {
                DisplayName = "Targeted",
                AcquisitionFlow = new() { Name = acquire.Name },
                DiscoveryFlow = new() { Name = discover.Name },
                ConfigurationSchema = JsonSerializer.SerializeToElement(new
                {
                    type = "object",
                    properties = new { ExtensionData = new { type = "object" } },
                    ExtensionHints = Opaque
                })
            }
        };
        return new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceDiscovery,
            Metadata = new() { Name = "first-discovery" },
            Uid = DiscoveryUid,
            DataSourceScopeRef = ResourceScopeRef.Instance,
            DataSourceUid = SourceUid,
            DataSourceName = "catalog",
            DataSourceNamespace = SourceNamespace,
            DataSourceGeneration = 3,
            Composition = new() { Profile = profile, Flow = discover },
            SourceConfiguration = Configuration,
            Parameters = Parameters,
            FlowRunId = "discovery-run",
            State = DataSourceDiscoveryState.Succeeded,
            CorrelationId = "caller-correlation",
            RequestHash = "discovery-request",
            CreatedBy = PrincipalId,
            TenantId = TenantId,
            WorkspaceId = WorkspaceId,
            CreatedAt = DateTimeOffset.UnixEpoch,
            CompletedAt = DateTimeOffset.UnixEpoch.AddMinutes(1)
        };
    }

    private static DataSourceAcquisitionTargetResource Target(DataSourceDiscoveryResource discovery) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = DataSourceResourceKinds.DataSourceAcquisitionTarget,
        Metadata = new() { Name = "documents" },
        DisplayName = "Documents",
        DataSourceScopeRef = discovery.DataSourceScopeRef,
        DataSourceUid = discovery.DataSourceUid,
        DataSourceName = discovery.DataSourceName,
        DataSourceNamespace = discovery.DataSourceNamespace,
        DataSourceGeneration = discovery.DataSourceGeneration,
        DiscoveryId = discovery.Name,
        DiscoveryUid = discovery.Uid,
        ChoiceId = "documents",
        ChoiceDisplayName = "Documents",
        Selector = Opaque,
        Profile = discovery.Composition.Profile,
        PromotedAt = discovery.CompletedAt!.Value,
        PromotedBy = PrincipalId
    };
}
