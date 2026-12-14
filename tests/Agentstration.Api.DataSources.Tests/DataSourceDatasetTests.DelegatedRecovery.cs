using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RevokedDelegationCannotResumeAnAcceptedAcquisitionOrProjection(bool project)
    {
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            var recoveryWorkers = services.Where(service => service.ServiceType == typeof(IHostedService)
                && service.ImplementationType?.Name is "DataSourceAcquisitionRecoveryWorker" or "KnowledgeProjectionWorker").ToArray();
            foreach (var worker in recoveryWorkers) services.Remove(worker);
        }));
        Fixture fixture;
        await using (var worker = await AwpTestWorker.StartAsync(factory))
            fixture = await PrepareAsync(factory.Services);
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        using var owner = scopes.PushInstance(fixture.Context);
        var source = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(
            Source("delegated-recovery", fixture, JsonSerializer.SerializeToElement(new { dataset = "delegated" })), default);
        var acquisitions = factory.Services.GetRequiredService<DataSourceAcquisitionService>();
        var projections = factory.Services.GetRequiredService<KnowledgeProjectionService>();
        var actions = project ? KnowledgePermissions.StartProjection : DataSourcePermissions.StartAcquisition;
        var created = await factory.Services.GetRequiredService<PersonalAccessTokenService>().CreateAsync(
            new("Recovery delegation", fixture.Context.WorkspaceId, [actions], DateTimeOffset.UtcNow.AddDays(1)) { ScopeRef = Owner }, default);
        var credentialId = created.Metadata.Id;
        var restriction = await factory.Services.GetRequiredService<IPersonalAccessTokenExecutionAuthorizer>()
            .RestoreAsync(credentialId, fixture.Context, Owner, actions, default);

        StoredResource<DataSourceAcquisitionResource>? acquisition = null;
        StoredResource<KnowledgeProjectionResource>? projection = null;
        if (project)
        {
            var knowledge = await factory.Services.GetRequiredService<KnowledgeSourceManagementService>().CreateAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = KnowledgeResourceKinds.KnowledgeSource,
                Metadata = new() { Name = "delegated-projection" },
                ScopeRef = Owner,
                Definition = new()
                {
                    DisplayName = "Delegated projection",
                    Output = new(fixture.Storage, new(Write: true)),
                    DataSources = [new() { Name = "input", DataSource = new(source.Value.Name, Owner) }],
                    ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner }
                }
            }, default);
            using var caller = scopes.PushInstance(fixture.Context with { Restriction = restriction });
            projection = await projections.AdmitAsync(new(knowledge.Value.Name, ScopeRef: Owner), new(), default);
            Assert.AreEqual(credentialId, projection.Value.DelegatingCredentialId);
        }
        else
        {
            using var caller = scopes.PushInstance(fixture.Context with { Restriction = restriction });
            acquisition = await acquisitions.StartAsync(source.Value.Namespace, source.Value.Name, Owner, Empty, null, null, default);
            Assert.AreEqual(credentialId, acquisition.Value.DelegatingCredentialId);
        }

        using var system = scopes.PushSystem();
        var runs = factory.Services.GetRequiredService<IFlowRepository>();
        var workspace = ResourceScopeRef.Workspace(fixture.Context.WorkspaceId);
        var runId = project ? projection!.Value.OrchestrationFlowRunId! : acquisition!.Value.FlowRunId;
        var runScope = await runs.GetRunScopeExactAsync(workspace, runId, default);
        Assert.IsNotNull(runScope);
        Assert.AreEqual(credentialId, runScope.DelegatingCredentialId);
        Assert.AreEqual(actions, runScope.DelegatingPermission);
        var flowAuthorization = factory.Services.GetRequiredService<IFlowRunExecutionScope>();
        await flowAuthorization.ValidateAsync(runScope, default);

        Assert.IsTrue(await factory.Services.GetRequiredService<IPersonalAccessTokenStore>()
            .RevokeAsync(credentialId, fixture.Context.PrincipalId, DateTimeOffset.UtcNow, default));
        await Assert.ThrowsExactlyAsync<FlowValidationException>(async () => await flowAuthorization.ValidateAsync(runScope, default));
        var store = factory.Services.GetRequiredService<IResourceStore>();
        if (project)
        {
            await projections.RecoverPendingAsync(default);
            var value = projection!.Value;
            var failed = await store.GetExactAsync<KnowledgeProjectionResource>(new(workspace, value.Namespace, value.Kind, value.Name), default);
            Assert.AreEqual("knowledge_projection_recovery_refused", failed?.Value.ErrorCode);
            Assert.IsNull(await runs.GetRunScopeExactAsync(workspace, projection.Value.ProjectionFlowRunId, default));
        }
        else
        {
            await acquisitions.RecoverPendingAsync(default);
            var value = acquisition!.Value;
            var failed = await store.GetExactAsync<DataSourceAcquisitionResource>(new(workspace, value.Namespace, value.Kind, value.Name), default);
            Assert.AreEqual("data_source_recovery_refused", failed?.Value.ErrorCode);
        }
    }
}
