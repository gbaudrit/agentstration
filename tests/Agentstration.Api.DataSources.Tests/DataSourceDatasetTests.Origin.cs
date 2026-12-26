using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task RetryFromUserSessionPreservesTheTriggerAndOccurrenceInTheReplacementFlow()
    {
        await using var factory = Factory();
        var services = factory.Services;
        var fixture = await PrepareAsync(services, discoverOperation: false);
        var scopes = services.GetRequiredService<IRequestContextScopeFactory>();
        var acquisitions = services.GetRequiredService<DataSourceAcquisitionService>();
        var flows = services.GetRequiredService<IFlowRepository>();
        var origin = new ExecutionOriginEvidence(new(InitiatorKind.Trigger, Guid.NewGuid()),
            new(InitiatorKind.Trigger, Guid.NewGuid()), [new(LogicalContextKind.Work, Guid.NewGuid())]);
        using var caller = scopes.PushInstance(fixture.Context);
        var source = (await services.GetRequiredService<DataSourceManagementService>().CreateAsync(
            Source("trigger-retry", fixture, JsonSerializer.SerializeToElement(new { dataset = "cancelled" })), default)).Value;
        DataSourceAcquisitionResource admitted;
        using (scopes.PushInstance(fixture.Context with { VerifiedOrigin = origin }))
            admitted = (await acquisitions.StartAsync(source.Namespace, source.Name, Owner, Empty, null, null, default)).Value;
        var workspace = admitted.ScopeRef!.Value;
        var original = (await flows.GetRunExactAsync(workspace, admitted.FlowRunId, default))!.Value;
        Assert.AreEqual(origin.Identity, original.VerifiedOrigin!.Identity);
        Assert.AreEqual(origin.Occurrence, original.VerifiedOrigin.Occurrence);
        await acquisitions.CancelAsync(admitted.Namespace, admitted.Name, default);
        var retried = (await acquisitions.RetryAsync(admitted.Namespace, admitted.Name, null, default)).Value;
        Assert.AreEqual(admitted.Name, retried.RetriedFrom);
        var replacement = (await flows.GetRunExactAsync(workspace, retried.FlowRunId, default))!.Value;
        Assert.IsNotNull(replacement.VerifiedOrigin);
        Assert.AreEqual(origin.Identity, replacement.VerifiedOrigin.Identity);
        Assert.IsTrue(origin.Contexts.All(replacement.VerifiedOrigin.Contexts.Contains));
        Assert.AreEqual(origin.Occurrence, replacement.VerifiedOrigin.Occurrence);
    }

    [TestMethod]
    public async Task WorkerCompletionPassesTheAdmittedOriginToHistoryMaintenance()
    {
        var history = new Mock<IDataSourceHistoryMaintenance>();
        var captured = new TaskCompletionSource<RequestContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        ICurrentRequestContext? context = null;
        history.Setup(value => value.MaintainAsync(It.IsAny<DataSourceAcquisitionResource>(), It.IsAny<CancellationToken>()))
            .Callback<DataSourceAcquisitionResource, CancellationToken>((_, _) => captured.TrySetResult(context!.Current))
            .Returns(Task.CompletedTask);
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton(history.Object)));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        context = factory.Services.GetRequiredService<ICurrentRequestContext>();
        var origin = new ExecutionOriginEvidence(new(InitiatorKind.Trigger, Guid.NewGuid()),
            new(InitiatorKind.Trigger, Guid.NewGuid()), [new(LogicalContextKind.Work, Guid.NewGuid())]);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>()
            .PushInstance(fixture.Context with { VerifiedOrigin = origin });
        var definition = Source("trigger-maintenance", fixture, JsonSerializer.SerializeToElement(new { dataset = "ephemeral" }));
        var source = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(definition with
        {
            Definition = definition.Definition with
            { Dataset = definition.Definition.Dataset! with { Storage = null, Lifecycle = new() { AllowDirect = true } } }
        }, default);
        var datasets = factory.Services.GetRequiredService<DataSourceDatasetAcquisitionService>();
        var accepted = await datasets.StartAsync(source.Value, Empty, null, "maintenance", default);
        Assert.AreEqual(origin.Identity, accepted.Value.VerifiedOrigin!.Identity);
        var callback = await captured.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.IsTrue(ExecutionOriginEvidence.SameInvocation(origin, callback.VerifiedOrigin));
        Assert.AreEqual(fixture.Context.PrincipalId, callback.PrincipalId);
    }
}
