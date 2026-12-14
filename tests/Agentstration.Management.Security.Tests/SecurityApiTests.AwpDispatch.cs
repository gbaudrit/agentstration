using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Awp.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Management.Tests;

public sealed partial class SecurityApiTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AuthenticatedAwpWorkerRegistersClaimsAndRenewsItsLease(bool requiredContext)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"agentstration-awp-dispatch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var keyPath = Path.Combine(directory, "worker.key");
        const string secret = "an-awp-dispatch-worker-secret-with-sufficient-length";
        await File.WriteAllTextAsync(keyPath, secret);
        try
        {
            var workerId = Guid.NewGuid();
            var sessionId = Guid.NewGuid();
            var credential = new AwpWorkerCredential(workerId, Guid.NewGuid(), "test-instance", secret);
            await using var factory = AwpFactory(workerId, credential.CredentialId, keyPath).WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services => services.Replace(
                    ServiceDescriptor.Singleton<IRuntimeExecutionMaterialResolver>(new DispatchMaterialResolver(requiredContext)))));
            using var client = UnredirectedClient(factory);
            using (var activate = await client.SendAsync(SignedRequest(
                       credential, sessionId, path: "/api/awp/v1/session", method: HttpMethod.Post)))
                Assert.AreEqual(HttpStatusCode.NoContent, activate.StatusCode);

            var unsupportedRegistration = Envelope(new AwpWorkerRegistrationRequest(
                ["2.0"],
                new(new(workerId), new(sessionId), "worker-1.2.3", 1,
                    [new(AwpRuntimeKinds.MicrosoftAgentFramework, "1.0", ["1.0"], "maf-1.2.3")])));
            using (var unsupported = await client.SendAsync(SignedJsonRequest(
                       credential, sessionId, AwpProtocol.RegistrationPath, unsupportedRegistration)))
                Assert.AreEqual(HttpStatusCode.BadRequest, unsupported.StatusCode);

            var workspaceId = new WorkspaceId(Guid.NewGuid());
            var tenantId = Guid.NewGuid();
            var runId = $"run-{Guid.NewGuid():N}";
            var runs = factory.Services.GetRequiredService<IRuntimeRunStore>();
            var assignments = factory.Services.GetRequiredService<RuntimeWorkerAssignmentService>();
            await runs.CreateAsync(new RuntimeRun
            {
                WorkspaceId = workspaceId,
                Scope = new RuntimeRunScope(tenantId, workspaceId, Guid.NewGuid()),
                Id = runId,
                Name = runId,
                Properties = new RuntimeRunProperties
                {
                    Agent = new RuntimeAgentReference("agent", 1),
                    Input = new RuntimeRunInput { Messages = [new(RuntimeMessageRole.User, "test")] },
                    Execution = new RuntimeExecutionOptions()
                },
                Status = new RuntimeRunStatus { State = RuntimeRunState.Pending, CreatedAt = DateTimeOffset.UtcNow }
            }, default);
            _ = await assignments.CreateAsync(workspaceId, runId, AwpRuntimeKinds.MicrosoftAgentFramework,
                "1.0", "1.0", $"material-{runId}", "sha256:test-material", default);

            var registration = Envelope(new AwpWorkerRegistrationRequest(
                [AwpProtocol.Version],
                new(new(workerId), new(sessionId), "worker-1.2.3", 1,
                    [new(AwpRuntimeKinds.MicrosoftAgentFramework, "1.0", ["1.0"], "maf-1.2.3")])));
            using (var register = await client.SendAsync(SignedJsonRequest(
                       credential, sessionId, AwpProtocol.RegistrationPath, registration)))
            {
                Assert.AreEqual(HttpStatusCode.OK, register.StatusCode);
                var response = await register.Content.ReadFromJsonAsync<AwpEnvelope<AwpWorkerRegistrationResponse>>(AwpProtocol.JsonOptions);
                Assert.AreEqual(AwpProtocol.Version, response?.Payload.SelectedProtocolVersion);
            }

            var claimRequest = Envelope(new AwpClaimRequest(new(workerId), new(sessionId), 1, 0));
            AwpRunAssignment claimed;
            using (var claim = await client.SendAsync(SignedJsonRequest(
                       credential, sessionId, AwpProtocol.ClaimPath, claimRequest)))
            {
                Assert.AreEqual(HttpStatusCode.OK, claim.StatusCode);
                var response = await claim.Content.ReadFromJsonAsync<AwpEnvelope<AwpClaimResponse>>(AwpProtocol.JsonOptions);
                claimed = response?.Payload.Assignment ?? throw new AssertFailedException("Expected an AWP assignment.");
            }
            Assert.AreEqual(runId, ((AwpDirectAgentRunTarget)claimed.Target).RuntimeRunId);
            Assert.AreEqual(workspaceId.Value.ToString("D"), claimed.Scope.WorkspaceId);
            Assert.AreEqual("sha256:test-material", claimed.ExecutionMaterial.Digest);

            var context = new AwpAssignmentCommandContext(
                new(workerId), new(sessionId), claimed.Scope, claimed.AssignmentId, claimed.AttemptId,
                claimed.Ownership.Token, claimed.Ownership.FencingGeneration);
            var heartbeatRequest = Envelope(new AwpHeartbeatRequest(context, 0));
            using var heartbeat = await client.SendAsync(SignedJsonRequest(
                credential, sessionId, AwpProtocol.HeartbeatPath, heartbeatRequest));
            Assert.AreEqual(HttpStatusCode.OK, heartbeat.StatusCode);
            var heartbeatResponse = await heartbeat.Content.ReadFromJsonAsync<AwpEnvelope<AwpHeartbeatResponse>>(AwpProtocol.JsonOptions);
            Assert.IsTrue(heartbeatResponse?.Payload.LeaseExpiresAt > claimed.Ownership.LeaseExpiresAt);
            Assert.IsFalse(heartbeatResponse?.Payload.Cancellation.Requested);

            AwpAgentTurnLocation turn;
            using (var openTurn = await client.SendAsync(SignedJsonRequest(
                       credential, sessionId, AwpProtocol.OpenTurnPath,
                       Envelope(new AwpOpenTurnRequest(context, runId, ParticipantId: "agent")))))
            {
                if (requiredContext)
                {
                    Assert.AreEqual(HttpStatusCode.Conflict, openTurn.StatusCode, await openTurn.Content.ReadAsStringAsync());
                    var problem = await openTurn.Content.ReadFromJsonAsync<JsonElement>();
                    Assert.AreEqual(AwpProtocol.ExecutionSuspendedCode, problem.GetProperty("code").GetString());
                    var persisted = await factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>()
                        .GetAsync(workspaceId, new(claimed.AssignmentId.Value), default);
                    Assert.AreEqual(RuntimeAssignmentState.WaitingForTool, persisted?.Value.State);
                    Assert.AreEqual(RuntimeDeferredToolProtocol.ContextCheckpointSchema, persisted?.Value.Checkpoints.Single().SchemaVersion);
                    Assert.IsNotNull(persisted?.Value.DeferredBatch?.Calls.Single().Approval);
                    return;
                }
                Assert.AreEqual(HttpStatusCode.OK, openTurn.StatusCode);
                var response = await openTurn.Content.ReadFromJsonAsync<AwpEnvelope<AwpOpenTurnResponse>>(AwpProtocol.JsonOptions);
                turn = response?.Payload.Turn ?? throw new AssertFailedException("Expected an authorized Turn.");
                Assert.AreEqual(1, turn.Attempt.TurnAttemptNumber);
            }

            var eventId = new AwpEventId(Guid.NewGuid());
            var eventBatch = Envelope(new AwpAppendEventsRequest(context,
            [
                new(eventId, 1, DateTimeOffset.UtcNow, AwpExecutionEventKind.TurnStarted,
                    new(runId, AgentTurn: turn))
            ]));
            using (var append = await client.SendAsync(SignedJsonRequest(
                       credential, sessionId, AwpProtocol.AppendEventsPath, eventBatch)))
            {
                Assert.AreEqual(HttpStatusCode.OK, append.StatusCode, await append.Content.ReadAsStringAsync());
                var response = await append.Content.ReadFromJsonAsync<AwpEnvelope<AwpAppendEventsResponse>>(AwpProtocol.JsonOptions);
                Assert.AreEqual(1, response?.Payload.AcceptedThroughSequence);
            }
            using (var replay = await client.SendAsync(SignedJsonRequest(
                       credential, sessionId, AwpProtocol.AppendEventsPath, eventBatch)))
            {
                Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
                var response = await replay.Content.ReadFromJsonAsync<AwpEnvelope<AwpAppendEventsResponse>>(AwpProtocol.JsonOptions);
                Assert.AreEqual(eventId, response?.Payload.DuplicateEventIds.Single());
            }

            var checkpointPayload = JsonSerializer.SerializeToElement(new { state = 1 });
            using (var storeCheckpoint = await client.SendAsync(SignedJsonRequest(
                       credential, sessionId, AwpProtocol.StoreCheckpointPath,
                       Envelope(new AwpStoreCheckpointRequest(context, "checkpoint-1", "maf-json-v1",
                           claimed.ExecutionMaterial.Digest, checkpointPayload)))))
                Assert.AreEqual(HttpStatusCode.OK, storeCheckpoint.StatusCode);
            using (var getCheckpoint = await client.SendAsync(SignedJsonRequest(
                       credential, sessionId, AwpProtocol.GetCheckpointPath,
                       Envelope(new AwpGetCheckpointRequest(context, "checkpoint-1")))))
            {
                Assert.AreEqual(HttpStatusCode.OK, getCheckpoint.StatusCode);
                var response = await getCheckpoint.Content.ReadFromJsonAsync<AwpEnvelope<AwpCheckpointResponse>>(AwpProtocol.JsonOptions);
                Assert.AreEqual(1, response?.Payload.Payload.GetProperty("state").GetInt32());
            }

            var forgedContext = context with
            {
                Scope = context.Scope with { WorkspaceId = Guid.NewGuid().ToString("D") }
            };
            using var forgedHeartbeat = await client.SendAsync(SignedJsonRequest(
                credential, sessionId, AwpProtocol.HeartbeatPath,
                Envelope(new AwpHeartbeatRequest(forgedContext, 0))));
            Assert.AreEqual(HttpStatusCode.Conflict, forgedHeartbeat.StatusCode);

            var replacementSessionId = Guid.NewGuid();
            using (var activateReplacement = await client.SendAsync(SignedRequest(
                       credential, replacementSessionId, path: "/api/awp/v1/session", method: HttpMethod.Post)))
                Assert.AreEqual(HttpStatusCode.NoContent, activateReplacement.StatusCode);
            var replacementRegistration = Envelope(registration.Payload with
            {
                Worker = registration.Payload.Worker with { SessionId = new(replacementSessionId) }
            });
            using (var replace = await client.SendAsync(SignedJsonRequest(
                       credential, replacementSessionId, AwpProtocol.RegistrationPath, replacementRegistration)))
                Assert.AreEqual(HttpStatusCode.OK, replace.StatusCode);
            using (var formerSessionHeartbeat = await client.SendAsync(SignedJsonRequest(
                       credential, sessionId, AwpProtocol.HeartbeatPath, heartbeatRequest)))
                Assert.AreEqual(HttpStatusCode.Unauthorized, formerSessionHeartbeat.StatusCode);
            var assignmentStore = factory.Services.GetRequiredService<IRuntimeWorkerAssignmentStore>();
            var interrupted = await assignmentStore.GetAsync(
                workspaceId, new RuntimeAssignmentId(claimed.AssignmentId.Value), default);
            Assert.AreEqual(RuntimeAssignmentState.Failed, interrupted?.Value.State);
            Assert.AreEqual("worker_lost", interrupted?.Value.CurrentAttempt?.ErrorCode);
        }
        finally { Directory.Delete(directory, true); }
    }

    private sealed class DispatchMaterialResolver(bool requiredContext) : IRuntimeExecutionMaterialResolver
    {
        private readonly Guid agentUid = Guid.NewGuid();
        private readonly Guid toolUid = Guid.NewGuid();

        public Task<RuntimeExecutionMaterial> ResolveAsync(RuntimeWorkerAssignment assignment, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var input = JsonSerializer.SerializeToElement(new { });
            var tool = new RuntimeExecutionToolMaterial("approval-tool", ResourceNamespace.Default, "read-context", null, input, null,
                true, "provider", ResourceNamespace.Default, "read-context")
            { Uid = toolUid, Generation = 1 };
            var agent = new RuntimeExecutionAgentMaterial(assignment.ExecutionMaterialId, "agent", agentUid, "agent", 1, "revision",
                "sha256:revision", "prompt-agent", "Agent", "", "", "model", ResourceNamespace.Default, [])
            {
                RevisionUid = agentUid,
                ContextPreparations = requiredContext ? [new("read-context", "sha256:context", tool, input, "/content", 512)] : []
            };
            return Task.FromResult<RuntimeExecutionMaterial>(new RuntimeDirectAgentExecutionMaterial(
                assignment.ExecutionMaterialId, assignment.ExecutionMaterialVersion, assignment.ExecutionMaterialDigest,
                assignment.WorkspaceId, assignment.TenantId, agentUid, assignment.TargetRunId, new() { Messages = [] }, new(), agent));
        }

        public Task<RuntimeFlowStepMaterial> ResolveStepAsync(RuntimeWorkerAssignment assignment, string flowRunId, string flowVersion,
            string flowDefinitionHash, string stepDefinitionId, CancellationToken ct) =>
            throw new NotSupportedException("The dispatch fixture creates direct Agent assignments.");
    }

    private static AwpEnvelope<T> Envelope<T>(T payload) =>
        new(AwpProtocol.Version, Guid.NewGuid(), DateTimeOffset.UtcNow, payload);

    private static HttpRequestMessage SignedJsonRequest<T>(
        AwpWorkerCredential credential,
        Guid sessionId,
        string path,
        T body)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, AwpProtocol.JsonOptions);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var nonce = AwpWorkerAuthentication.CreateNonce();
        var hash = AwpWorkerAuthentication.HashContent(bytes);
        var canonical = AwpWorkerAuthentication.Canonicalize(
            HttpMethod.Post.Method, path, credential.InstanceId, credential.WorkerId, sessionId, timestamp, nonce, hash);
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        request.Headers.Add(AwpWorkerAuthentication.WorkerHeader, credential.WorkerId.ToString("D"));
        request.Headers.Add(AwpWorkerAuthentication.SessionHeader, sessionId.ToString("D"));
        request.Headers.Add(AwpWorkerAuthentication.CredentialHeader, credential.CredentialId.ToString("D"));
        request.Headers.Add(AwpWorkerAuthentication.InstanceHeader, credential.InstanceId);
        request.Headers.Add(AwpWorkerAuthentication.TimestampHeader,
            timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add(AwpWorkerAuthentication.NonceHeader, nonce);
        request.Headers.Add(AwpWorkerAuthentication.ContentHashHeader, hash);
        request.Headers.Add(AwpWorkerAuthentication.SignatureHeader,
            AwpWorkerAuthentication.Sign(System.Text.Encoding.UTF8.GetBytes(credential.Secret), canonical));
        return request;
    }
}
