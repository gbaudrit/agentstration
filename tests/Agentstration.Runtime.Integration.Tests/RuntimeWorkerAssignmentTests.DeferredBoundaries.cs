using System.Text.Json;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Stores;
using Agentstration.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LosingTheSuspensionRequestBeforeCommitLeavesTheWorkerLeaseInForce(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        using var request = new CancellationTokenSource();
        var suspension = await PrepareSuspensionAsync(fixture, beforeResolve: request.Cancel);

        await Assert.ThrowsAsync<OperationCanceledException>(() => suspension.SendAsync(request.Token));

        var unchanged = (await fixture.Assignments.GetAsync(Workspace, fixture.AssignmentId, default))!.Value;
        Assert.AreEqual(RuntimeAssignmentState.Assigned, unchanged.State);
        Assert.IsEmpty(unchanged.Checkpoints);
        Assert.IsNull(unchanged.DeferredBatch);
        Assert.AreEqual(RuntimeRunState.Running, (await fixture.Runs.GetAsync(Workspace, fixture.RunId, default))!.Value.Status.State);
        fixture.Clock.Advance(unchanged.CurrentAttempt!.LeaseExpiresAt - fixture.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        var expired = (await fixture.Service.ExpireLeasesAsync(10, default)).Single();
        Assert.AreEqual(RuntimeRunState.Failed, expired.RunState);
        Assert.AreEqual("worker_lost", expired.Assignment.CurrentAttempt!.ErrorCode);
        Assert.AreEqual(0, fixture.Operations.ToolInvocations);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LostSuspensionAcknowledgementCanBeReplayedAfterAuthorityRestart(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        DeferredSuspension suspension;
        Guid workId;
        await using (var first = await database.OpenAsync())
        {
            suspension = await PrepareSuspensionAsync(first);
            _ = await suspension.SendAsync(default); // Simulate losing the response after the authority committed it.
            var stored = (await first.Assignments.GetAsync(Workspace, first.AssignmentId, default))!.Value;
            workId = stored.DeferredBatch!.Calls.Single().Id;
        }

        await using var restarted = await database.OpenAsync();
        var replay = suspension with { Execution = SuspensionExecution(restarted, suspension.Materials) };
        var acknowledgement = await replay.SendAsync(default);
        Assert.AreEqual(suspension.CheckpointId, acknowledgement.CheckpointId);
        Assert.AreEqual(JsonValueKind.Null, acknowledgement.Payload.ValueKind);
        var changed = replay with { Payload = JsonSerializer.SerializeToElement(new { session = "different" }) };
        await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() => changed.SendAsync(default));
        await Assert.ThrowsExactlyAsync<RuntimeAssignmentException>(() =>
            restarted.Service.HeartbeatAsync(suspension.Proof, default));
        var history = (await restarted.Assignments.GetAsync(Workspace, suspension.Proof.AssignmentId, default))!.Value;
        Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, history.State);
        Assert.AreEqual(RuntimeAssignmentAttemptState.Suspended, history.Attempts.Single().State);
        Assert.AreEqual(suspension.CheckpointId, history.Checkpoints.Single().CheckpointId);
        var call = history.DeferredBatch!.Calls.Single();
        Assert.AreEqual(workId, call.Id);
        Assert.AreEqual(suspension.Call.CallId, call.CallId);
        Assert.AreEqual(1, suspension.Materials.Resolutions);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RevokedApproverCannotCauseAnEffectAfterADurableDecision(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        var suspension = await PrepareSuspensionAsync(fixture, requiresApproval: true);
        await suspension.SendAsync(default);
        var approver = Guid.NewGuid();
        var approval = (await fixture.Service.ListToolInputsAsync(suspension.Proof.ExecutionScopeRef, fixture.RunId, default)).Single();
        await fixture.Service.RespondToToolInputAsync(suspension.Proof.ExecutionScopeRef, fixture.RunId, approval.Id, approver, true, default);
        var checkedPrincipals = new List<Guid>();
        var scopes = new ControlledExecutionScope((scope, _) =>
        {
            checkedPrincipals.Add(scope.PrincipalId);
            if (scope.PrincipalId == approver)
                throw new RuntimeRunValidationException("runtime_run_forbidden", "The approver no longer has access.");
            return ValueTask.CompletedTask;
        });

        await DeferredExecutor(fixture, suspension.Materials, scopes).DrainAsync(default);

        CollectionAssert.AreEqual(new[] { suspension.Materials.Material.PrincipalId, approver }, checkedPrincipals);
        Assert.AreEqual(0, fixture.Operations.ToolInvocations);
        var result = (await fixture.Assignments.GetAsync(Workspace, fixture.AssignmentId, default))!.Value;
        Assert.AreEqual(RuntimeAssignmentState.Pending, result.State);
        var call = result.DeferredBatch!.Calls.Single();
        Assert.AreEqual("deferred_tool_approval_unauthorized", call.OutcomeCode);
        using var body = JsonDocument.Parse(call.ProtectedResult!);
        Assert.AreEqual("error", body.RootElement.GetProperty("state").GetString());
        var events = await fixture.Runs.ListEventsAsync(Workspace, fixture.RunId, 0, default);
        Assert.AreEqual("deferred_tool_approval_unauthorized",
            events.Single(value => value.DeferredTool?.ErrorCode is not null).DeferredTool!.ErrorCode);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancellationWhileTheApprovedAttemptRevalidatesPreventsTheEffect(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var suspension = await PrepareSuspensionAsync(fixture, requiresApproval: true);
        await suspension.SendAsync(ct);
        var approver = Guid.NewGuid();
        var approval = (await fixture.Service.ListToolInputsAsync(suspension.Proof.ExecutionScopeRef, fixture.RunId, ct)).Single();
        await fixture.Service.RespondToToolInputAsync(suspension.Proof.ExecutionScopeRef, fixture.RunId, approval.Id, approver, true, ct);
        var revalidating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scopes = new ControlledExecutionScope(async (scope, token) =>
        {
            if (scope.PrincipalId != approver) return;
            revalidating.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });

        var dispatch = DeferredExecutor(fixture, suspension.Materials, scopes).DrainAsync(ct);
        try
        {
            await revalidating.Task.WaitAsync(ct);
            await fixture.Service.RequestCancellationAsync(Workspace, fixture.AssignmentId, ct);
        }
        finally
        {
            await dispatch;
        }

        Assert.AreEqual(0, fixture.Operations.ToolInvocations);
        var stored = (await fixture.Assignments.GetAsync(Workspace, fixture.AssignmentId, ct))!.Value;
        Assert.AreEqual(RuntimeAssignmentState.Cancelled, stored.State);
        Assert.AreEqual(RuntimeRunState.Cancelled, (await fixture.Runs.GetAsync(Workspace, fixture.RunId, ct))!.Value.Status.State);
        Assert.IsNull(stored.DeferredBatch!.Calls.Single().ProtectedResult);
        Assert.IsNull(await fixture.ClaimAsync(Guid.NewGuid(), Guid.NewGuid()));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CancellationMakesAnApprovalWithThePreviousAssignmentRevisionIneligible(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        var suspension = await PrepareSuspensionAsync(fixture, requiresApproval: true);
        await suspension.SendAsync(default);
        var beforeCancellation = (await fixture.Assignments.GetAsync(Workspace, fixture.AssignmentId, default))!;
        var pendingCall = beforeCancellation.Value.DeferredBatch!.Calls.Single();

        await fixture.Service.RequestCancellationAsync(Workspace, fixture.AssignmentId, default);

        var decision = new RuntimeDeferredToolDecision(true, Guid.NewGuid(), fixture.Clock.GetUtcNow());
        Assert.IsFalse(await fixture.Assignments.TryResolveDeferredApprovalAsync(beforeCancellation, pendingCall.Id, decision, default));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => fixture.Service.RespondToToolInputAsync(
            suspension.Proof.ExecutionScopeRef, fixture.RunId, pendingCall.Id, decision.PrincipalId, true, default));
        var scopes = new ControlledExecutionScope((_, _) => throw new AssertFailedException("A cancelled approval must not be revalidated."));
        await DeferredExecutor(fixture, suspension.Materials, scopes).DrainAsync(default);
        Assert.AreEqual(0, fixture.Operations.ToolInvocations);
        Assert.AreEqual(RuntimeRunState.Cancelled, (await fixture.Runs.GetAsync(Workspace, fixture.RunId, default))!.Value.Status.State);
        Assert.IsNull(await fixture.ClaimAsync(Guid.NewGuid(), Guid.NewGuid()));
    }

    [TestMethod]
    [DataRow(false, false, "deferred_tool_outcome_uncertain")]
    [DataRow(false, true, "deferred_tool_timed_out")]
    [DataRow(true, false, "deferred_tool_outcome_uncertain")]
    [DataRow(true, true, "deferred_tool_timed_out")]
    public async Task LateDeferredProviderResponseCannotUseThePublicationGracePeriod(bool postgres, bool replaySafe, string outcome)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        fixture.Operations.CanReplay = replaySafe;
        var suspension = await PrepareSuspensionAsync(fixture);
        await suspension.SendAsync(default);
        var scopes = new ControlledExecutionScope((_, _) => ValueTask.CompletedTask);
        var executor = DeferredExecutor(fixture, suspension.Materials, scopes);
        fixture.Operations.DeferredResponse = request =>
        {
            // Return despite cancellation, one second past the attempt budget but within the total and Run budgets.
            fixture.Clock.Advance(request.InvocationOwner!.ExpiresAt - fixture.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
            return JsonSerializer.SerializeToElement(new { answer = 42 });
        };

        await executor.DrainAsync(default);
        await executor.DrainAsync(default);

        Assert.AreEqual(1, fixture.Operations.ToolInvocations);
        Assert.IsTrue(fixture.Operations.ToolInvocationToken.IsCancellationRequested);
        var saved = (await fixture.Assignments.GetExactAsync(suspension.Proof.ExecutionScopeRef, fixture.AssignmentId, default))!.Value;
        Assert.AreEqual(RuntimeAssignmentState.Pending, saved.State);
        var result = saved.DeferredBatch!.Calls.Single();
        Assert.AreEqual(outcome, result.OutcomeCode);
        using var body = JsonDocument.Parse(result.ProtectedResult!);
        Assert.AreEqual(outcome, body.RootElement.GetProperty("code").GetString());
        Assert.IsFalse(body.RootElement.TryGetProperty("answer", out _));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CompetingDeferredExecutorsClaimOneEffectAndReadmitOnce(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var suspension = await PrepareSuspensionAsync(fixture);
        await suspension.SendAsync(ct);
        var scope = suspension.Proof.ExecutionScopeRef;
        var store = fixture.Assignments;
        var scopes = new ControlledExecutionScope((_, _) => ValueTask.CompletedTask);
        fixture.Operations.DeferredResponse = _ => JsonSerializer.SerializeToElement(new { answer = 42 });

        // Both authorities must observe the same eligible revision before either tries to acquire it.
        var readers = 0;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy = DeferredStoreProxy(store, scope, fixture.AssignmentId);
        proxy.Setup(port => port.ListDueDeferredToolsAsync(It.IsAny<DateTimeOffset>(), 50, It.IsAny<CancellationToken>()))
            .Returns(async (DateTimeOffset now, int take, CancellationToken token) =>
            {
                var candidates = await store.ListDueDeferredToolsAsync(now, take, token);
                Assert.HasCount(1, candidates);
                if (Interlocked.Increment(ref readers) == 2) release.TrySetResult();
                await release.Task.WaitAsync(token);
                return candidates;
            });
        var first = DeferredExecutor(fixture, suspension.Materials, scopes, proxy.Object);
        var second = DeferredExecutor(fixture, suspension.Materials, scopes, proxy.Object);

        await Task.WhenAll(first.DrainAsync(ct), second.DrainAsync(ct));

        Assert.AreEqual(1, fixture.Operations.ToolInvocations);
        var saved = (await store.GetExactAsync(scope, fixture.AssignmentId, ct))!.Value;
        Assert.AreEqual(RuntimeAssignmentState.Pending, saved.State);
        var completed = saved.DeferredBatch!.Calls.Single();
        Assert.AreEqual(1, completed.AttemptNumber);
        Assert.IsNull(completed.OutcomeCode);
        Assert.IsNotNull(completed.ProtectedResult);
        var events = await fixture.Runs.ListEventsAsync(Workspace, fixture.RunId, 0, ct);
        Assert.AreEqual(completed.Id, events.Single(entry => entry.DeferredTool?.CallNumber is not null).EventId);
        Assert.AreEqual(fixture.AssignmentId, (await fixture.ClaimRequiredAsync()).Assignment.Id);
        Assert.IsNull(await fixture.ClaimAsync(Guid.NewGuid(), Guid.NewGuid()));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RevocationOnResumeWithholdsTheDeferredSessionAndRetainsCompletedEffects(bool revokeDuringRead)
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var authorized = true;
        var suspension = await PrepareSuspensionAsync(fixture, beforeResolve: () =>
        {
            if (!authorized) throw new RuntimeRunValidationException("runtime_run_authorization_denied", "Revoked");
        });
        fixture.Operations.DeferredResponse = _ => JsonSerializer.SerializeToElement("completed");
        await suspension.SendAsync(default);
        var dispatcher = DeferredExecutor(fixture, suspension.Materials, new ControlledExecutionScope((_, _) => ValueTask.CompletedTask));
        await dispatcher.DrainAsync(default);
        var resumed = await fixture.ClaimRequiredAsync();
        await suspension.Execution.OpenTurnAsync(resumed.Ownership, Guid.NewGuid(), fixture.RunId, null, "agent", default);

        var decrypted = false;
        var reader = new RuntimeWorkerExecutionService(fixture.Service, suspension.Materials, fixture.Operations, new(),
            fixture.LeaseGuards, new FixturePayloads(() =>
            {
                decrypted = true;
                authorized = false;
            }), fixture.Clock);
        authorized = revokeDuringRead;
        var denied = await Assert.ThrowsExactlyAsync<RuntimeRunValidationException>(() =>
            reader.GetCheckpointAsync(resumed.Ownership, suspension.CheckpointId, default));

        Assert.AreEqual(revokeDuringRead, decrypted);
        Assert.AreEqual("runtime_run_authorization_denied", denied.Code);
        await dispatcher.DrainAsync(default);
        var stored = (await fixture.Assignments.GetAsync(Workspace, fixture.AssignmentId, default))!.Value;
        Assert.AreEqual(JsonSerializer.Serialize("completed"), stored.DeferredBatch!.Calls.Single().ProtectedResult);
        Assert.AreEqual(1, fixture.Operations.ToolInvocations);
    }

    [TestMethod]
    public async Task RevocationDuringArtifactStorageWithholdsTheResultWithoutReplayingTheWrite()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var authorized = true;
        var suspension = await PrepareSuspensionAsync(fixture, beforeResolve: () =>
        {
            if (!authorized) throw new RuntimeRunValidationException("runtime_run_authorization_denied", "Revoked");
        });
        var storing = suspension.Execution.StoreArtifactAsync(suspension.Proof, "test.txt", "text/plain", "fixture"u8.ToArray(), default);
        await fixture.Operations.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        authorized = false;
        fixture.Operations.Release.TrySetResult();

        var denied = await Assert.ThrowsExactlyAsync<RuntimeRunValidationException>(() => storing);
        Assert.AreEqual("runtime_run_authorization_denied", denied.Code);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task StoreAndDeferredToolsRetainAdmittedBudgetsAndCallOrder(bool storeFirst, bool changePolicy)
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var suspension = await PrepareSuspensionAsync(fixture);
        var original = suspension.Materials.Material;
        var store = AdmittedStoreTool(suspension.Proof, fixture.RunId);
        Assert.IsNotNull(store.BoundExposure);
        Assert.IsNotNull(store.Execution);
        Assert.AreEqual(new RuntimeToolExecutionPolicy(false, TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(23)), store.Execution);
        var material = original with { Agent = original.Agent with { Tools = [.. original.Agent.Tools, store] } };
        var storeCall = suspension.Call with { ToolId = store.Id, CallId = "read" };
        RuntimeDeferredToolCall[] calls = storeFirst ? [storeCall, suspension.Call] : [suspension.Call, storeCall];
        var execution = SuspensionExecution(fixture, new(material, null));

        await execution.SuspendForToolAsync(suspension.Proof, suspension.CheckpointId, RuntimeDeferredToolProtocol.CheckpointSchema,
            material.Digest, suspension.Payload, calls, default);

        var stored = (await fixture.Assignments.GetAsync(Workspace, fixture.AssignmentId, default))!.Value;
        var work = stored.DeferredBatch!.Calls.Single(call => call.ToolId == store.Id);
        Assert.AreEqual(store.Execution.AttemptTimeout, work.AttemptTimeout);
        Assert.AreEqual(store.Execution.TotalTimeout, work.TotalTimeout);
        if (changePolicy)
        {
            var changed = store with { Execution = store.Execution with { AttemptTimeout = TimeSpan.FromSeconds(8) } };
            material = material with { Agent = original.Agent with { Tools = [.. original.Agent.Tools, changed] } };
        }
        var dispatched = new List<string>();
        fixture.Operations.DeferredResponse = request =>
        {
            dispatched.Add(request.Tool.Id);
            return JsonSerializer.SerializeToElement("result");
        };
        var dispatcher = DeferredExecutor(fixture, new(material, null), new ControlledExecutionScope((_, _) => ValueTask.CompletedTask));
        await dispatcher.DrainAsync(default);
        await dispatcher.DrainAsync(default);

        var completed = (await fixture.ClaimRequiredAsync()).Assignment.DeferredBatch!.Calls;
        CollectionAssert.AreEqual(calls.Select(call => call.CallId).ToArray(), completed.Select(call => call.CallId).ToArray());
        CollectionAssert.AreEqual(calls.Where(call => !changePolicy || call != storeCall).Select(call => call.ToolId).ToArray(), dispatched);
        Assert.AreEqual(changePolicy ? "deferred_tool_execution_denied_or_unavailable" : null,
            completed.Single(call => call.ToolId == store.Id).OutcomeCode);
    }

    [TestMethod]
    public async Task MixedBatchCannotPromoteAnUnpinnedStoreToolToDeferred()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        var suspension = await PrepareSuspensionAsync(fixture);
        var original = suspension.Materials.Material;
        var store = AdmittedStoreTool(suspension.Proof, fixture.RunId);
        var unpinned = store with { Execution = store.Execution! with { Deferred = true } };
        var material = original with { Agent = original.Agent with { Tools = [.. original.Agent.Tools, unpinned] } };
        var execution = SuspensionExecution(fixture, new(material, null));

        var denied = await Assert.ThrowsExactlyAsync<RuntimeExecutionMaterialException>(() =>
            execution.SuspendForToolAsync(suspension.Proof, suspension.CheckpointId, RuntimeDeferredToolProtocol.CheckpointSchema,
                material.Digest, suspension.Payload, [suspension.Call, suspension.Call with { ToolId = store.Id, CallId = "read" }], default));

        Assert.AreEqual("deferred_tool_not_authorized", denied.Code);
        Assert.IsNull((await fixture.Assignments.GetAsync(Workspace, fixture.AssignmentId, default))!.Value.DeferredBatch);
    }

    private static RuntimeExecutionToolMaterial AdmittedStoreTool(RuntimeAssignmentOwnershipProof proof, string runId)
    {
        var scope = proof.ExecutionScopeRef;
        var tool = new ToolResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.Tool,
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Generation = 2,
            Metadata = new() { Name = "read" },
            Definition = new()
            {
                DisplayName = "Read",
                Execution = new() { AttemptTimeout = TimeSpan.FromSeconds(7), TotalTimeout = TimeSpan.FromSeconds(23) }
            }
        };
        var provider = new ToolProviderResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolProvider,
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Metadata = new() { Name = "provider" }
        };
        var target = new RuntimeBoundResourceReference(new(scope, tool.Namespace, StoreResourceKinds.Store, "notes"), Guid.NewGuid());
        var contract = KnowledgeUnitOperationTools.Contract(tool, provider, "mapping", JsonSerializer.SerializeToElement(new { type = "object" }),
            null, new(new(scope, tool.Namespace, StoreProfileKinds.Version, "profile"), Guid.NewGuid(), "digest"));
        var admitted = RuntimeKnowledgeAdmission.Admit("notes_read", new("read"), contract, target, scope, runId,
            "invocation", "agent", Guid.NewGuid());
        var restored = JsonSerializer.SerializeToElement(admitted, JsonSerializerOptions.Web)
            .Deserialize<RuntimeKnowledgeAdmission.AdmittedTool>(JsonSerializerOptions.Web);
        Assert.IsNotNull(restored);
        return RuntimeKnowledgeAdmission.Material(restored, proof.AssignmentId.Value);
    }

    [TestMethod]
    [DataRow(false, false, false)]
    [DataRow(false, true, false)]
    [DataRow(true, false, false)]
    [DataRow(true, true, false)]
    [DataRow(false, false, true)]
    [DataRow(false, true, true)]
    [DataRow(true, false, true)]
    [DataRow(true, true, true)]
    public async Task ResultCommitFailureReclaimsAnExpiredAttemptOnlyWithAuthorizedRetry(bool postgres, bool replaySafe, bool retryEnabled)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var fixture = await database.OpenAsync();
        var effects = new List<RuntimeGovernedToolRequest>();
        fixture.Operations.CanReplay = replaySafe;
        fixture.Operations.DeferredResponse = request =>
        {
            effects.Add(request);
            return JsonSerializer.SerializeToElement(new { answer = 42 });
        };
        var retry = retryEnabled ? new RetryPolicy { MaximumRetries = 1, InitialDelay = TimeSpan.Zero } : null;
        var suspension = await PrepareSuspensionAsync(fixture, technicalRetry: retry);
        var continuation = JsonSerializer.SerializeToElement(new { cursor = "p_AAAAAAAAAAAAAAAAAAAAAA" });
        suspension = suspension with { Call = suspension.Call with { Arguments = continuation } };
        await suspension.SendAsync(default);

        var stored = fixture.Assignments;
        var faultedStore = DeferredStoreProxy(stored, suspension.Proof.ExecutionScopeRef, fixture.AssignmentId);
        var commitFailure = new IOException("Injected result write failure.");
        faultedStore.Setup(store => store.TryUpdateDeferredToolAsync(It.IsAny<StoredRuntimeWorkerAssignment>(),
            It.Is<RuntimeDeferredToolWork>(call => call.ProtectedResult != null), RuntimeAssignmentState.Pending,
            It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(commitFailure);
        var scopes = new ControlledExecutionScope((_, _) => ValueTask.CompletedTask);

        var failure = await Assert.ThrowsExactlyAsync<IOException>(() =>
            DeferredExecutor(fixture, suspension.Materials, scopes, faultedStore.Object).DrainAsync(default));

        Assert.AreSame(commitFailure, failure);
        var firstEffect = effects.Single();
        var abandoned = (await stored.GetExactAsync(suspension.Proof.ExecutionScopeRef, fixture.AssignmentId, default))!.Value;
        Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, abandoned.State);
        var lease = abandoned.DeferredBatch!.Calls.Single();
        Assert.AreEqual(firstEffect.DeferredInvocationId, lease.ExecutionId);
        Assert.IsNull(lease.ProtectedResult);
        Assert.IsNotNull(lease.LeaseExpiresAt);

        var reconciler = DeferredExecutor(fixture, suspension.Materials, scopes);
        await reconciler.DrainAsync(default);
        Assert.HasCount(1, effects);
        fixture.Clock.Advance(lease.LeaseExpiresAt.Value - fixture.Clock.GetUtcNow());
        await reconciler.DrainAsync(default);
        await reconciler.DrainAsync(default);

        var recovered = (await stored.GetExactAsync(suspension.Proof.ExecutionScopeRef, fixture.AssignmentId, default))!.Value;
        Assert.AreEqual(RuntimeAssignmentState.Pending, recovered.State);
        var result = recovered.DeferredBatch!.Calls.Single();
        Assert.AreEqual(lease.Id, result.Id);
        Assert.IsNotNull(result.ProtectedResult);
        using var body = JsonDocument.Parse(result.ProtectedResult);
        if (replaySafe && retryEnabled)
        {
            Assert.HasCount(2, effects);
            Assert.AreNotEqual(firstEffect.DeferredInvocationId, result.ExecutionId);
            Assert.AreEqual(effects[1].DeferredInvocationId, result.ExecutionId);
            Assert.IsTrue(effects[1].RequireReplaySafety);
            Assert.IsTrue(JsonElement.DeepEquals(effects[0].Arguments!.Value, effects[1].Arguments!.Value));
            Assert.AreEqual(42, body.RootElement.GetProperty("answer").GetInt32());
            Assert.IsNull(result.OutcomeCode);
            Assert.IsFalse(await stored.TryUpdateDeferredToolAsync(
                new StoredRuntimeWorkerAssignment(abandoned, "stale"), lease with { ProtectedResult = "late", LeaseExpiresAt = null },
                RuntimeAssignmentState.Pending, fixture.Clock.GetUtcNow(), default));
        }
        else
        {
            Assert.HasCount(1, effects);
            Assert.AreEqual(firstEffect.DeferredInvocationId, result.ExecutionId);
            Assert.AreEqual("deferred_tool_outcome_uncertain", result.OutcomeCode);
            Assert.AreEqual(result.OutcomeCode, body.RootElement.GetProperty("code").GetString());
        }

        var events = await fixture.Runs.ListEventsAsync(Workspace, fixture.RunId, 0, default);
        Assert.HasCount(1, events.Where(entry => entry.DeferredTool?.CallNumber is not null).ToArray());
    }

    private static Mock<IRuntimeWorkerAssignmentStore> DeferredStoreProxy(IRuntimeWorkerAssignmentStore stored,
        ResourceScopeRef scope, RuntimeAssignmentId assignmentId)
    {
        var proxy = new Mock<IRuntimeWorkerAssignmentStore>(MockBehavior.Strict);
        proxy.Setup(store => store.ListDueDeferredToolsAsync(It.IsAny<DateTimeOffset>(), 50, It.IsAny<CancellationToken>()))
            .Returns((DateTimeOffset now, int take, CancellationToken ct) => stored.ListDueDeferredToolsAsync(now, take, ct));
        proxy.Setup(store => store.GetExactAsync(scope, assignmentId, It.IsAny<CancellationToken>()))
            .Returns((ResourceScopeRef scope, RuntimeAssignmentId id, CancellationToken ct) => stored.GetExactAsync(scope, id, ct));
        proxy.Setup(store => store.TryUpdateDeferredToolAsync(It.IsAny<StoredRuntimeWorkerAssignment>(),
            It.IsAny<RuntimeDeferredToolWork>(), It.IsAny<RuntimeAssignmentState>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Returns((StoredRuntimeWorkerAssignment expected, RuntimeDeferredToolWork call, RuntimeAssignmentState state,
                DateTimeOffset now, CancellationToken ct) => stored.TryUpdateDeferredToolAsync(expected, call, state, now, ct));
        return proxy;
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ApprovalPauseSurvivesRestartAndLeavesTheRemainingRunBudget(bool postgres, bool expires)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        await using var first = await database.OpenAsync();
        var suspension = await PrepareSuspensionAsync(first, requiresApproval: true);
        var originalDeadline = suspension.Materials.Material.RunDeadline!.Value;
        first.Clock.Advance(TimeSpan.FromSeconds(10));
        var suspendedAt = first.Clock.GetUtcNow();
        await suspension.SendAsync(default);

        await using var restarted = await database.OpenAsync();
        var scope = suspension.Proof.ExecutionScopeRef;
        var input = (await restarted.Service.ListToolInputsAsync(scope, first.RunId, default)).Single();
        Assert.AreEqual(suspendedAt.AddDays(7), input.ExpiresAt);
        var paused = expires ? input.ExpiresAt - suspendedAt : TimeSpan.FromDays(1);
        restarted.Clock.Advance(suspendedAt + paused - restarted.Clock.GetUtcNow());
        Assert.IsEmpty(await restarted.Service.ExpireLeasesAsync(20, default));
        Assert.IsNull(await restarted.ClaimAsync(Guid.NewGuid(), Guid.NewGuid()));

        async Task<RuntimeWorkerAssignment> ReadAsync() =>
            (await restarted.Assignments.GetExactAsync(scope, first.AssignmentId, default))!.Value;
        var waiting = await ReadAsync();
        Assert.AreEqual(suspendedAt, waiting.ApprovalWaitStartedAt);
        Assert.AreEqual(paused, waiting.GetApprovalWaitDuration(restarted.Clock.GetUtcNow()));
        Assert.AreEqual(originalDeadline + paused, waiting.GetRunDeadline(restarted.Clock.GetUtcNow()));

        if (!expires)
            await restarted.Service.RespondToToolInputAsync(scope, first.RunId, input.Id, Guid.NewGuid(), true, default);
        restarted.Clock.Advance(TimeSpan.FromSeconds(5));
        var dispatchedAt = restarted.Clock.GetUtcNow();
        restarted.Operations.DeferredResponse = _ => JsonSerializer.SerializeToElement(new { answer = 42 });
        await DeferredExecutor(restarted, suspension.Materials, new ControlledExecutionScope((_, _) => ValueTask.CompletedTask))
            .DrainAsync(default);

        var settled = await ReadAsync();
        Assert.AreEqual(RuntimeAssignmentState.Pending, settled.State);
        Assert.IsNull(settled.ApprovalWaitStartedAt);
        Assert.AreEqual(paused, settled.ApprovalWaitDuration);
        Assert.AreEqual(expires ? 0 : 1, restarted.Operations.ToolInvocations);
        var result = settled.DeferredBatch!.Calls.Single();
        Assert.AreEqual(expires ? "deferred_tool_approval_expired" : null, result.OutcomeCode);
        Assert.AreEqual(expires ? null : dispatchedAt.AddSeconds(60), result.DeadlineAt);

        var resumed = await restarted.ClaimRequiredAsync();
        Assert.AreEqual(first.AssignmentId, resumed.Assignment.Id);
        Assert.AreEqual(first.RunId, resumed.Assignment.TargetRunId);
        Assert.AreEqual(TimeSpan.FromSeconds(105), resumed.Assignment.GetRunDeadline(dispatchedAt) - dispatchedAt);
        restarted.Clock.Advance(TimeSpan.FromSeconds(105));
        var terminal = (await restarted.Service.ExpireLeasesAsync(20, default)).Single();
        Assert.AreEqual(RuntimeRunState.TimedOut, terminal.RunState);
        Assert.AreEqual(paused, terminal.Assignment.ApprovalWaitDuration);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ConfiguredTechnicalRetrySchedulesOnlyAnAuthorizedReplay(bool replaySafe)
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        fixture.Operations.CanReplay = replaySafe;
        var retry = new RetryPolicy { MaximumRetries = 1, InitialDelay = TimeSpan.FromSeconds(4) };
        var suspension = await PrepareSuspensionAsync(fixture, technicalRetry: retry);
        await suspension.SendAsync(default);
        var calls = 0;
        fixture.Operations.DeferredResponse = _ => ++calls == 1
            ? throw new RuntimeGovernedOperationException("provider_unavailable", "Fixture unavailable.")
            : JsonSerializer.SerializeToElement("success");
        var dispatcher = DeferredExecutor(fixture, suspension.Materials, new ControlledExecutionScope((_, _) => ValueTask.CompletedTask));

        await dispatcher.DrainAsync(default);
        var first = (await fixture.Assignments.GetAsync(Workspace, fixture.AssignmentId, default))!.Value;
        Assert.AreEqual(replaySafe ? RuntimeAssignmentState.WaitingForTool : RuntimeAssignmentState.Pending, first.State);
        await dispatcher.DrainAsync(default);
        Assert.AreEqual(1, calls);
        fixture.Clock.Advance(TimeSpan.FromSeconds(4));
        await dispatcher.DrainAsync(default);

        var final = (await fixture.Assignments.GetAsync(Workspace, fixture.AssignmentId, default))!.Value;
        Assert.AreEqual(RuntimeAssignmentState.Pending, final.State);
        var completed = final.DeferredBatch!.Calls.Single();
        Assert.AreEqual(first.DeferredBatch!.Calls.Single().Id, completed.Id);
        Assert.AreEqual(replaySafe ? 2 : 1, completed.AttemptNumber);
        Assert.AreEqual(replaySafe ? null : "deferred_tool_failed", completed.OutcomeCode);
    }

    private static async Task<DeferredSuspension> PrepareSuspensionAsync(AssignmentFixture fixture, bool requiresApproval = false,
        Action? beforeResolve = null, RetryPolicy? technicalRetry = null)
    {
        fixture.Operations.AllowDeferredValidation = true;
        var deadline = fixture.Clock.GetUtcNow().AddMinutes(2);
        await fixture.CreateAssignmentAsync(runDeadline: deadline, materialVersion: RuntimeDeferredToolProtocol.MaterialVersion);
        var claim = await fixture.ClaimRequiredAsync();
        var assignment = claim.Assignment;
        var arguments = JsonSerializer.SerializeToElement(new { });
        var tool = new RuntimeExecutionToolMaterial("fixture-tool", default, "Fixture Tool", null, arguments, null, requiresApproval, null, null, null)
        {
            Uid = Guid.NewGuid(),
            Generation = 1,
            Execution = new(true, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(60)) { TechnicalRetry = technicalRetry }
        };
        var agent = new RuntimeExecutionAgentMaterial("agent", "agent", Guid.NewGuid(), "agent", 1, "revision", "digest",
            "prompt-agent", "Agent", "", "", "deterministic", default, [tool]);
        var material = new RuntimeDirectAgentExecutionMaterial(assignment.ExecutionMaterialId, assignment.ExecutionMaterialVersion,
            assignment.ExecutionMaterialDigest, assignment.WorkspaceId, assignment.TenantId, Guid.NewGuid(), assignment.TargetRunId,
            new() { Messages = [new(RuntimeMessageRole.User, "test")] }, new(), agent)
        {
            RunDeadline = deadline,
            DeferredToolIds = [tool.Id]
        };
        var materials = new ControlledSuspensionMaterials(material, beforeResolve);
        var turn = await fixture.Service.OpenTurnAsync(claim.Ownership, fixture.RunId, null, "agent", default);
        return new(SuspensionExecution(fixture, materials), materials, claim.Ownership, Guid.NewGuid().ToString("N"),
            JsonSerializer.SerializeToElement(new { session = "fixture" }),
            new(tool.Id, "original-provider-call", turn.Id, turn.AttemptId, arguments));
    }

    private static RuntimeWorkerExecutionService SuspensionExecution(AssignmentFixture fixture, ControlledSuspensionMaterials materials) =>
        new(fixture.Service, materials, fixture.Operations, new(), fixture.LeaseGuards, new FixturePayloads(), fixture.Clock);

    private static RuntimeDeferredToolExecutor DeferredExecutor(AssignmentFixture fixture, ControlledSuspensionMaterials materials,
        IRuntimeRunExecutionScope scopes, IRuntimeWorkerAssignmentStore? store = null) =>
        new(store ?? fixture.Assignments, materials, fixture.Operations, new FixturePayloads(), fixture.Availability, fixture.LeaseGuards,
            scopes, fixture.Clock, NullLogger<RuntimeDeferredToolExecutor>.Instance);

    private sealed record DeferredSuspension(RuntimeWorkerExecutionService Execution, ControlledSuspensionMaterials Materials,
        RuntimeAssignmentOwnershipProof Proof, string CheckpointId, JsonElement Payload, RuntimeDeferredToolCall Call)
    {
        public Task<RuntimeAssignmentCheckpoint> SendAsync(CancellationToken ct) =>
            Execution.SuspendForToolAsync(Proof, CheckpointId, RuntimeDeferredToolProtocol.CheckpointSchema, Materials.Material.Digest, Payload, [Call], ct);
    }

    private sealed class ControlledSuspensionMaterials(RuntimeDirectAgentExecutionMaterial material, Action? beforeResolve)
        : IRuntimeExecutionMaterialResolver
    {
        public RuntimeDirectAgentExecutionMaterial Material => material;
        public int Resolutions { get; private set; }

        public Task<RuntimeExecutionMaterial> ResolveAsync(RuntimeWorkerAssignment assignment, CancellationToken cancellationToken)
        {
            Resolutions++;
            beforeResolve?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<RuntimeExecutionMaterial>(material);
        }

        public Task<RuntimeFlowStepMaterial> ResolveStepAsync(RuntimeWorkerAssignment assignment, string flowRunId,
            string flowVersion, string flowDefinitionHash, string stepDefinitionId, CancellationToken cancellationToken) =>
            throw new AssertFailedException("Unexpected Flow step.");
    }

    private sealed class ControlledExecutionScope(Func<RuntimeRunScope, CancellationToken, ValueTask> validate)
        : IRuntimeRunExecutionScope
    {
        public ValueTask ValidateAsync(RuntimeRunScope scope, CancellationToken cancellationToken) => validate(scope, cancellationToken);
        public IDisposable Enter(RuntimeRunScope scope) => throw new AssertFailedException("Unexpected execution scope.");
    }

    // These cases qualify the authority and store transitions. AWP tests cover the real payload protector.
    private sealed class FixturePayloads(Action? onUnprotect = null) : IRuntimeDeferredPayloadProtector
    {
        public string Protect(ResourceScopeRef scope, RuntimeAssignmentId assignment, string purpose, JsonElement value) => value.GetRawText();
        public JsonElement Unprotect(ResourceScopeRef scope, RuntimeAssignmentId assignment, string purpose, string value)
        {
            onUnprotect?.Invoke();
            return JsonSerializer.Deserialize<JsonElement>(value);
        }
    }
}
