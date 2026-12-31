using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Artifacts.Contracts;
using Agentstration.Awp.Abstractions;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Storage;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Storage.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WorkerLeaseLossResumesAcceptedPublicationAcrossTheTerminalAcknowledgementBoundary(bool publicationAccepted)
    {
        var clock = new RecoveryClock();
        PublicationBarrier? publication = null;
        RegistrationInterruption? registrar = null;
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton(provider => ActivatorUtilities.CreateInstance<RuntimeWorkerAssignmentService>(provider, clock));
            services.AddSingleton<StoragePublicationGateway>();
            services.RemoveAll<IStoragePublicationGateway>();
            services.AddSingleton<IStoragePublicationGateway>(provider => publication = new(provider.GetRequiredService<StoragePublicationGateway>()));
            services.RemoveAll<IStoredArtifactRegistrar>();
            services.AddSingleton<IStoredArtifactRegistrar>(provider => registrar = new(provider.GetRequiredService<Agentstration.Artifacts.ArtifactManagementService>(), false));
        }));
        Fixture fixture;
        await using (var preparationWorker = await AwpTestWorker.StartAsync(factory))
            fixture = await PrepareAsync(factory.Services);
        string[] checkpoints = publicationAccepted ? ["after-register", "after-output"] : ["before-prepare", "after-source", "mid-transform", "child-source"];
        foreach (var checkpoint in checkpoints)
            await VerifyCheckpointRecoveryAsync(checkpoint, factory, fixture, clock, publication!, registrar!);
    }

    private static async Task VerifyCheckpointRecoveryAsync(string checkpoint,
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, Fixture fixture, RecoveryClock clock,
        PublicationBarrier publication, RegistrationInterruption registrar)
    {
        var preparesBefore = publication.Prepares;
        var sealsBefore = publication.Seals;
        var registrationsBefore = registrar.Calls;
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        using var scope = scopes.PushInstance(fixture.Context);
        var desired = Source("worker-recovery-" + checkpoint, fixture, JsonSerializer.SerializeToElement(new { dataset = "checkpoint" }));
        if (checkpoint == "mid-transform")
        {
            var call = new FlowCompositionCall
            {
                Function = new("json-project-builtin", "1.0.0", Owner),
                Parameters = JsonSerializer.SerializeToElement(new { properties = new[] { new { name = "dataset", path = "/dataset" } } })
            };
            desired = desired with { Definition = desired.Definition with { Dataset = desired.Definition.Dataset! with { Transformations = [call, call] } } };
        }
        var source = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired, default);
        var acquisitions = factory.Services.GetRequiredService<DataSourceAcquisitionService>();
        var accepted = await acquisitions.StartAsync(source.Value.Namespace, source.Value.Name, Owner, Empty, null, null, default);
        var assignments = factory.Services.GetRequiredService<RuntimeWorkerAssignmentService>();
        var repository = factory.Services.GetRequiredService<IFlowRepository>();
        var owner = accepted.Value.ScopeRef!.Value;
        var runId = accepted.Value.FlowRunId;
        var pending = (await repository.GetRunExactAsync(owner, runId, default))!.Value;
        var graph = pending.DefinitionSnapshot.Graph!;
        var stepName = checkpoint switch
        {
            "before-prepare" => "transformations",
            "after-source" => graph.Steps.OfType<FlowCallStepDefinition>().Single(step => step.CompositionPoint == "acquisition").Name,
            "mid-transform" => graph.Steps.OfType<ToolFlowStepDefinition>().First(step => step.FunctionBinding is not null).Name,
            "child-source" => "input",
            "after-register" => "publication-register",
            "after-output" => "output",
            _ => throw new ArgumentOutOfRangeException(nameof(checkpoint))
        };
        var pauseInChild = checkpoint == "child-source";
        var paused = new TaskCompletionSource<AwpAssignmentCommandContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        RuntimeAssignmentOwnershipProof firstOwnership;
        FlowStepRun[] savedSteps;
        FlowStepRun[] savedChildSteps;
        string savedChildId;
        string? registeredArtifact = null;
        // Interrupt only after the authority has persisted the actual step and its execution evidence.
        await using (var firstWorker = await AwpTestWorker.StartAsync(factory,
            inner => new RecoveryCheckpointHandler(inner, runId, stepName, pauseInChild, paused)))
        {
            AwpAssignmentCommandContext context;
            try
            {
                context = await paused.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (TimeoutException exception)
            {
                var attempted = (await repository.GetRunExactAsync(owner, runId, default))!.Value;
                var status = string.Join(", ", attempted.Steps.Select(step => $"{step.StepName}={step.Status} ({step.Error?.Code})"));
                throw new TimeoutException($"Worker did not reach {checkpoint} ({stepName}): {attempted.Status} ({attempted.Error?.Code}). {status}", exception);
            }
            var first = (await assignments.GetByTargetExactAsync(owner, RuntimeAssignmentTargetKind.FlowRun, runId, default))!.Value;
            firstOwnership = new()
            {
                WorkspaceId = first.WorkspaceId,
                ScopeRef = owner,
                AssignmentId = new(context.AssignmentId.Value),
                AttemptId = new(context.AttemptId.Value),
                WorkerId = new(context.WorkerId.Value),
                WorkerSessionId = new(context.SessionId.Value),
                FencingGeneration = context.FencingGeneration,
                OwnershipToken = context.OwnershipToken
            };
            savedChildId = first.ChildFlowRunIds.Single();
            var root = (await repository.GetRunExactAsync(owner, runId, default))!.Value;
            var child = (await repository.GetRunExactAsync(owner, savedChildId, default))!.Value;
            var completedStep = (pauseInChild ? child : root).Steps.Single(step => step.StepName == stepName);
            Assert.AreEqual(FlowStepRunStatus.Succeeded, completedStep.Status, checkpoint);
            savedSteps = root.Steps.Where(step => step.Status == FlowStepRunStatus.Succeeded && step.StepType != "output").ToArray();
            savedChildSteps = child.Steps.Where(step => step.Status == FlowStepRunStatus.Succeeded).ToArray();
            if (checkpoint is "after-register" or "after-output")
                registeredArtifact = (await acquisitions.GetAsync(accepted.Value.Namespace, accepted.Value.Name, default)).Value.Manifest!.Artifacts.Single().ArtifactId;
            clock.Advance(TimeSpan.FromSeconds(46));
            Assert.IsTrue((await assignments.ExpireLeasesAsync(10, default)).Count <= 1);
        }
        var failed = (await acquisitions.GetAsync(accepted.Value.Namespace, accepted.Value.Name, default)).Value;
        for (var attempt = 0; attempt < 300 && failed.State != DataSourceAcquisitionState.Failed; attempt++)
        {
            await Task.Delay(20);
            failed = (await acquisitions.GetAsync(accepted.Value.Namespace, accepted.Value.Name, default)).Value;
        }
        Assert.AreEqual(DataSourceAcquisitionState.Failed, failed.State);
        Assert.AreEqual("worker_lost", failed.ErrorCode);
        _ = await acquisitions.RetryAsync(failed.Namespace, failed.Name, null, default);
        await using var worker = await AwpTestWorker.StartAsync(factory);
        using var client = factory.CreateClient(); SelectConsoleContext(client, Owner);
        var completed = await WaitAsync(client, failed.Name);
        Assert.AreEqual(accepted.Value.Uid, completed.Uid);
        Assert.AreEqual(accepted.Value.FlowRunId, completed.FlowRunId);
        Assert.AreEqual(1, publication.Prepares - preparesBefore);
        Assert.AreEqual(1, publication.Seals - sealsBefore);
        Assert.AreEqual(1, registrar.Calls - registrationsBefore);
        if (registeredArtifact is not null) Assert.AreEqual(registeredArtifact, completed.Manifest!.Artifacts.Single().ArtifactId);
        Assert.AreEqual("checkpoint", await ReadDatasetAsync(client, completed.Name));
        using (scopes.Push(fixture.Context))
        {
            var root = (await repository.GetRunExactAsync(owner, runId, default))!.Value;
            Assert.AreEqual(FlowRunStatus.Succeeded, root.Status);
            CollectionAssert.AreEqual(new[] { savedChildId }, root.Steps.SelectMany(step => step.ChildFlowRunIds).Distinct().ToArray(),
                "Restored source checkpoints must not create a new operation child.");
            foreach (var saved in savedSteps)
                Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(saved), JsonSerializer.SerializeToElement(root.Steps.Single(step => step.StepName == saved.StepName))),
                    "Successful root checkpoints must remain unchanged.");
            var child = (await repository.GetRunExactAsync(owner, savedChildId, default))!.Value;
            Assert.AreEqual(FlowRunStatus.Succeeded, child.Status);
            foreach (var saved in savedChildSteps)
                Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(saved), JsonSerializer.SerializeToElement(child.Steps.Single(step => step.StepName == saved.StepName))),
                    "Successful child checkpoints must not execute again after transport interruption.");
        }
        var resumed = (await assignments.GetByTargetExactAsync(owner, RuntimeAssignmentTargetKind.FlowRun, runId, default))!.Value;
        Assert.HasCount(2, resumed.Attempts);
        Assert.AreEqual(firstOwnership.FencingGeneration + 1, resumed.FencingGeneration);
        await Assert.ThrowsAsync<RuntimeAssignmentException>(() => assignments.HeartbeatAsync(firstOwnership, default));
    }

    private sealed class RecoveryCheckpointHandler(HttpMessageHandler inner, string rootRunId, string stepName, bool pauseInChild,
        TaskCompletionSource<AwpAssignmentCommandContext> paused) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!paused.Task.IsCompleted && request.RequestUri?.AbsolutePath == AwpProtocol.AppendEventsPath && request.Content is not null)
            {
                var envelope = await request.Content.ReadFromJsonAsync<AwpEnvelope<AwpAppendEventsRequest>>(
                    AwpProtocol.JsonOptions, cancellationToken);
                if (envelope is not null && envelope.Payload.Events.Any(value => value.Kind == AwpExecutionEventKind.StepCompleted
                    && (value.Location.RunId != rootRunId) == pauseInChild && value.Location.FlowStep?.StepDefinitionId == stepName))
                {
                    using var response = await base.SendAsync(request, cancellationToken);
                    if (response.IsSuccessStatusCode)
                        paused.TrySetResult(envelope.Payload.Context);
                    else
                        paused.TrySetException(new HttpRequestException($"Could not persist {stepName}: {response.StatusCode}"));
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    throw new OperationCanceledException(cancellationToken);
                }
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class RecoveryClock : TimeProvider
    {
        private long offset;
        public override DateTimeOffset GetUtcNow() => TimeProvider.System.GetUtcNow().AddTicks(Interlocked.Read(ref offset));
        public void Advance(TimeSpan interval) => Interlocked.Add(ref offset, interval.Ticks);
    }
}
