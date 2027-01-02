using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    [TestMethod]
    public async Task CanonicalNantesReopensBothJournalsAndStopsOnlyTheSelectedPackAfterRecovery()
    {
        using var interruption = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        await InspectCanonicalNantesPlansAsync(provisionHindsight: true, useEmbeddedCatalogue: true, interruptionAfterWorkspace: interruption);
    }

    private async Task AssertNantesConcurrentRecoveryAsync(BootstrapProfileSelection existing, BootstrapCompositionPreview existingPreview,
        BootstrapProfileSelection future, BootstrapCompositionPreview futurePreview, IServiceProvider native, TestClock clock,
        RequestContext actor, CancellationTokenSource interruption, CancellationToken token)
    {
        Assert.IsTrue(existingPreview.CanApply);
        Assert.IsTrue(futurePreview.CanApply);
        var firstWorker = native.GetRequiredService<BootstrapProfileManagementService>();
        var identities = native.GetRequiredService<IIdentityStore>();
        var contexts = native.GetRequiredService<IRequestContextScopeFactory>();
        var deployments = native.GetRequiredService<PackDeploymentService>();
        var approvalB = NantesApproval(future, futurePreview);
        var startedB = await firstWorker.StartAsync(approvalB, actor.PrincipalId, token);
        var nameB = startedB.Name;
        Assert.IsNull(await identities.FindWorkspaceByNameAsync(actor.TenantId, "nantes-b", token));

        await Assert.ThrowsAsync<OperationCanceledException>(() => firstWorker.ProcessNextAsync(interruption.Token));
        Assert.IsTrue(interruption.IsCancellationRequested);
        var interrupted = await ReadAsync(nameB);
        var checkpoint = interrupted.Definition.DeclarativeExecution!;
        var oldLease = checkpoint.Lease;
        Assert.IsNotNull(oldLease);
        var workspaceStep = checkpoint.Steps[0];
        Assert.AreEqual(BootstrapDeclarativeStepState.Running, workspaceStep.State);
        Assert.IsNull(workspaceStep.Receipt);
        Assert.IsNull(checkpoint.CreatedWorkspace);
        var workspaceB = await identities.FindWorkspaceByNameAsync(actor.TenantId, "nantes-b", token);
        Assert.IsNotNull(workspaceB);
        Assert.AreEqual(WorkspaceStatus.Active, workspaceB.Status);
        Assert.AreEqual(workspaceB.Id, checkpoint.ReservedWorkspaceUid);

        await using var restartScope = native.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        var restarted = ActivatorUtilities.CreateInstance<BootstrapProfileManagementService>(restartScope.ServiceProvider, new BootstrapApplicationLock());
        Assert.IsFalse(await restarted.ProcessNextAsync(token), "A replacement worker cannot take a live lease.");
        clock.Advance();
        var startedA = await firstWorker.StartAsync(NantesApproval(existing, existingPreview), actor.PrincipalId, token);
        var nameA = startedA.Name;
        Assert.AreNotEqual(nameA, nameB);

        // Each read uses its own observation scope. Closing those scopes does not own either execution.
        var observed = await Task.WhenAll(ReadAsync(nameA), ReadAsync(nameB));
        Assert.AreEqual(startedA.Uid, observed[0].Uid);
        Assert.AreEqual(startedB.Uid, observed[1].Uid);
        Assert.AreEqual(existingPreview.Digest, observed[0].Definition.Digest);
        Assert.AreEqual(futurePreview.Digest, observed[1].Definition.Digest);
        Assert.IsTrue(observed.All(item => item.Definition.Status == BootstrapApplicationStatus.Running));
        var receivedAfterLostResponse = await restarted.StartAsync(approvalB, actor.PrincipalId, token);
        Assert.AreEqual(interrupted.Uid, receivedAfterLostResponse.Uid);
        Assert.AreEqual(interrupted.ETag, receivedAfterLostResponse.ETag);

        clock.Advance();
        clock.Advance();
        Assert.IsTrue(await restarted.ProcessNextAsync(token));
        var recovered = (await ReadAsync(nameB)).Definition.DeclarativeExecution!;
        var reconciled = recovered.Steps[0];
        Assert.IsGreaterThan(oldLease.Fence, recovered.Fence);
        Assert.AreEqual(workspaceStep.Key, reconciled.Key);
        Assert.AreEqual(1, reconciled.Attempts);
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, reconciled.State);
        Assert.IsNotNull(reconciled.Receipt);
        Assert.AreEqual(workspaceB.Id, reconciled.Receipt.CreatedWorkspace?.WorkspaceId);
        var stale = Assert.ThrowsExactly<DeclarativeBootstrapException>(() =>
            BootstrapDeclarativeJournal.Commit(recovered, oldLease, reconciled.Id, reconciled.Receipt, clock.GetUtcNow()));
        Assert.AreEqual("bootstrap_execution_stale_fence", stale.Message);
        var readers = await CreateNantesReadersAsync(native, actor.TenantId, actor.WorkspaceId, workspaceB.Id, token);
        await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => restarted.GetApplicationAsync(nameA, readers.B.PrincipalId, token));
        await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => restarted.GetApplicationAsync(nameB, readers.A.PrincipalId, token));
        await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => restarted.CancelAsync(nameA, readers.B.PrincipalId, token));
        await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => restarted.CancelAsync(nameB, readers.A.PrincipalId, token));

        var pack = recovered.ApprovedPlan.PackDeployments!.Single().Archive.Identity;
        var ownerB = ResourceScopeRef.Workspace(workspaceB.Id);
        var ownerA = ResourceScopeRef.Workspace(actor.WorkspaceId);
        StoredResource<PackDeploymentResource>? admitted = null;
        for (var remaining = recovered.Steps.Count; remaining > 0; remaining--)
        {
            Assert.IsTrue(await restarted.ProcessNextAsync(token));
            admitted = await ReadDeploymentAsync(ownerB, pack);
            if (admitted?.Value.Definition.LatestAttempt.Effects.Any(effect => effect.Kind == PackDeploymentEffectKind.Managed) == true)
                break;
        }
        Assert.IsNotNull(admitted);
        Assert.IsTrue(admitted.Value.Definition.LatestAttempt.Effects.Any(effect => effect.Kind == PackDeploymentEffectKind.Managed));
        Assert.AreEqual(recovered.ApplicationId, admitted.Value.Definition.LatestAttempt.ApplicationId);
        Assert.AreEqual(PackDeploymentAttemptStatus.Running, admitted.Value.Definition.LatestAttempt.Status);
        Assert.IsNull(admitted.Value.Definition.Active);
        Assert.IsNull(await ReadDeploymentAsync(ownerA, pack));

        var beforeStop = await ReadAsync(nameB);
        var pending = beforeStop.Definition.DeclarativeExecution!.Steps.Where(step => step.State == BootstrapDeclarativeStepState.Pending).ToArray();
        Assert.IsNotEmpty(pending);
        var acknowledged = await restarted.CancelAsync(nameB, actor.PrincipalId, token);
        Assert.IsNotNull(acknowledged);
        Assert.IsTrue(acknowledged.Definition.CancellationRequested);
        Assert.AreEqual(BootstrapApplicationStatus.Running, acknowledged.Definition.Status);
        Assert.IsTrue(await restarted.ProcessNextAsync(token));
        var afterStop = await Task.WhenAll(ReadAsync(nameA), ReadAsync(nameB));
        Assert.AreEqual(observed[0].ETag, afterStop[0].ETag);
        Assert.AreEqual(BootstrapApplicationStatus.Cancelled, afterStop[1].Definition.Status);
        var stopped = afterStop[1].Definition.DeclarativeExecution!;
        Assert.AreEqual(workspaceB.Id, stopped.CreatedWorkspace?.WorkspaceId);
        foreach (var step in beforeStop.Definition.DeclarativeExecution.Steps.Where(step => step.Receipt is not null))
            Assert.AreEqual(step.Receipt, stopped.Steps.Single(item => item.Id == step.Id).Receipt);
        Assert.IsTrue(stopped.Steps.Where(step => pending.Any(before => before.Id == step.Id))
            .All(step => step.State == BootstrapDeclarativeStepState.Cancelled && step.Receipt is null && step.Attempts == 0));

        var terminal = await ReadDeploymentAsync(ownerB, pack);
        Assert.IsNotNull(terminal);
        Assert.IsNull(terminal.Value.Definition.Active);
        var terminalAttempt = terminal.Value.Definition.LatestAttempt;
        Assert.AreEqual(PackDeploymentAttemptStatus.Failed, terminalAttempt.Status);
        CollectionAssert.AreEqual(admitted.Value.Definition.LatestAttempt.Effects.ToArray(), terminalAttempt.Effects.ToArray());
        Assert.AreEqual(afterStop[1].ETag, (await restarted.StartAsync(approvalB, actor.PrincipalId, token)).ETag);
        Assert.AreEqual(afterStop[1].ETag, (await restarted.CancelAsync(nameB, actor.PrincipalId, token))?.ETag);
        Assert.IsNull(await ReadDeploymentAsync(ownerA, pack));
        Assert.IsTrue(await restarted.ProcessNextAsync(token));
        Assert.AreNotEqual(afterStop[0].ETag, (await ReadAsync(nameA)).ETag);
        Assert.AreEqual(afterStop[1].ETag, (await ReadAsync(nameB)).ETag);
        TestContext.WriteLine("Both canonical journals were observed and reopened by ID. B recovered the exact native Workspace after lease expiry, then stopped with its prior Pack effects. A was isolated from the stop and continued afterward.");

        async Task<BootstrapApplicationResource> ReadAsync(string name)
        {
            await using var observer = native.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
            var management = observer.ServiceProvider.GetRequiredService<BootstrapProfileManagementService>();
            var application = await management.GetApplicationAsync(name, actor.PrincipalId, token);
            Assert.IsNotNull(application);
            return application;
        }

        async Task<StoredResource<PackDeploymentResource>?> ReadDeploymentAsync(ResourceScopeRef owner, PackIdentity identity)
        {
            using var system = contexts.PushSystem();
            return await deployments.GetAsync(owner, identity, token);
        }
    }

    private static ApplyBootstrapProfilesRequest NantesApproval(BootstrapProfileSelection selection, BootstrapCompositionPreview preview) =>
        new(selection.Profiles, preview.Digest, selection.Target, selection.Bindings, RequestId: Guid.NewGuid())
        {
            Composition = selection.Composition,
            DeclarativePlanOptions = selection.DeclarativePlanOptions,
            Variant = selection.Variant,
            Inputs = selection.Inputs
        };

    private sealed class NantesWorkspaceInterruption(IWorkspaceProvisioner inner, CancellationTokenSource interruption) : IWorkspaceProvisioner
    {
        public async Task ProvisionAsync(Workspace workspace, CancellationToken cancellationToken)
        {
            await inner.ProvisionAsync(workspace, cancellationToken);
            if (workspace.Name == "nantes-b") interruption.Cancel();
        }
    }
}
