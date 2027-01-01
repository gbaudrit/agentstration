using System.Text;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Secrets.Abstractions;
using Agentstration.Storage.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    public async Task ProtectedFragmentsRequireTheNativeExcerptAndCurrentRecipientEvenAfterAnEarlierDisclosure()
    {
        await using var fixture = await AssignmentFixture.CreateAsync();
        await fixture.CreateAssignmentAsync();
        var scope = ResourceScopeRef.Workspace(Workspace.Value);
        var context = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Workspace.Value);
        var run = new RuntimeReferenceRun(scope, fixture.RunId, fixture.AssignmentId, context.PrincipalId, false);
        var projection = Guid.NewGuid();
        var source = new ProjectionResource
        {
            ApiVersion = "v1",
            Kind = "Projection",
            Metadata = new() { Name = "source" },
            Uid = Guid.NewGuid(),
            ScopeRef = scope,
            Generation = 1,
            Definition = new() { DisplayName = "Source", ProtectedFragments = new(new("private"), "private.names", ["message"]) }
        };
        var dictionary = new PrivateDictionary(source.Uid, context.PrincipalId);
        var authority = new NativeAuthority();
        await using var services = new ServiceCollection().AddSingleton<IKnowledgeFragmentAuthority>(authority).BuildServiceProvider();
        var protection = new KnowledgeProtectedFragments(fixture.ExecutionStates, new EphemeralDataProtectionProvider(),
            dictionary, fixture.Clock, services.GetRequiredService<IServiceScopeFactory>());
        var original = JsonSerializer.SerializeToElement(new[]
        {
            new { message = "🙂 Alice's email is alice@example.test. Alice said [[d:/NAME_1]]." }
        });
        var publication = await protection.ProtectAsync(source, Workspace.Value, projection, "doc", original, default);
        Assert.Contains("Alice", original.GetRawText());
        Assert.AreEqual(JsonValueKind.String, publication.Records[0].GetProperty("message").ValueKind);
        var bytes = StorageRecordSets.Encode(publication.Records.EnumerateArray().ToArray());
        var stored = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("Alice", stored);
        Assert.DoesNotContain("alice@example.test", stored);
        Assert.Contains("[[d:/NAME_1]]", stored);
        Assert.Contains("[[d:/MAIL_1]]", stored);
        var retry = await protection.ProtectAsync(source, Workspace.Value, projection, "doc", original, default);
        Assert.AreEqual(publication.Receipt, retry.Receipt);
        var changed = JsonSerializer.SerializeToElement(new[] { new { message = "Alice changed" } });
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
            protection.ProtectAsync(source, Workspace.Value, projection, "doc", changed, default));
        var state = await fixture.ExecutionStates.ListExactAsync(scope, $"snapshot-map-{projection:N}", "knowledge-protected-fragments", null, default);
        Assert.HasCount(1, state);
        Assert.DoesNotContain("Alice", state[0].Payload.GetRawText());

        var document = new KnowledgeSnapshotArtifact
        {
            ArtifactId = "doc",
            MediaType = "application/json",
            Length = bytes.Length,
            Sha256 = StorageRecordSets.Digest(bytes),
            ProtectedFragments = publication.Receipt,
            ProducerFlowRunId = "flow",
            ProducerFlowStepId = "step",
            StorageFlowRunId = "storage"
        };
        var snapshot = new KnowledgeSnapshotResource
        {
            Uid = Guid.NewGuid(),
            ApiVersion = "v1",
            Kind = "KnowledgeSnapshot",
            Metadata = new() { Name = "snapshot-old" },
            ScopeRef = scope,
            KnowledgeSourceUid = source.Uid,
            KnowledgeSourceName = source.Name,
            KnowledgeSourceNamespace = source.Namespace,
            KnowledgeSourceGeneration = source.Generation,
            RequestHash = "publication",
            PublishedAt = fixture.Clock.GetUtcNow(),
            PublishedBy = context.PrincipalId,
            ProjectionId = "projection",
            ProjectionUid = projection,
            ProjectionFlowRunId = "flow",
            ProjectionFlow = new("flow", ResourceNamespace.Default, "1.0", false, null, null),
            Artifacts = [document]
        };
        authority.Pinned = new(source, snapshot);
        var range = new KnowledgeCharacterRange(0, stored.EnumerateRunes().Count());
        var native = new KnowledgeAccessResult
        {
            State = "ready",
            SourceUid = source.Uid,
            SnapshotId = snapshot.Name,
            ProtectedSnapshot = snapshot,
            Chunks = [new(document.ArtifactId, document.MediaType, range, stored, true)]
        };
        var reads = await protection.DescribeAsync(source, native, context, default);
        Assert.HasCount(1, reads);
        Assert.HasCount(3, reads[0].Occurrences);
        var occurrence = reads[0].Occurrences[0];
        var excerpt = stored.Substring(occurrence.Offset, "[[d:/NAME_1]]".Length);
        var exact = new KnowledgeCharacterRange(stored[..occurrence.Offset].EnumerateRunes().Count(),
            stored[..(occurrence.Offset + excerpt.Length)].EnumerateRunes().Count());
        var regex = await protection.DescribeAsync(source, native with
        {
            Chunks = [],
            Matches = [new(document.ArtifactId, exact, exact, excerpt)]
        }, context, default);
        Assert.AreEqual(0, regex.Single().Occurrences.Single().Offset);
        Assert.AreEqual(exact.Start, regex.Single().Start);

        var tool = new RuntimeExecutionToolMaterial("native", ResourceNamespace.Default, "native", null,
            JsonSerializer.SerializeToElement(new { }), null, false, null, null, null)
        { Uid = Guid.NewGuid() };
        var agent = new RuntimeExecutionAgentMaterial("id", "participant", Guid.NewGuid(), "agent", 1, "revision", "digest",
            "handler", "display", "description", "instructions", "profile", ResourceNamespace.Default, [tool]);
        var registry = new RuntimeReferenceRegistry(fixture.ExecutionStates, new ReferenceTestProtector(), fixture.Clock, protection, authority);
        var result = JsonSerializer.SerializeToElement(native, JsonSerializerOptions.Web);
        Assert.DoesNotContain("protectedSnapshot", result.GetRawText());
        var input = new RuntimeModelInput([
            new(RuntimeMessageRole.Assistant, [new RuntimeGovernedModelToolCall("call", tool.Name, tool.InputSchema)]),
            new(RuntimeMessageRole.Tool, [new RuntimeGovernedModelToolResult("call", result)])], []);
        var processor = new RuntimeReferenceInputProcessor(registry);
        var layer = new ReferencePolicyLayer { Rules = [new("private.names", "Protected names", "private")] };
        var policy = new ReferencePolicyEvaluator().Resolve(ResourceScopeRef.Instance, "revision", layer, []);
        var call = new RuntimeModelInputContext(scope, run.PrincipalId, run.RootRunId, run.RootRunId, Guid.NewGuid(), Guid.NewGuid(),
            null, agent, false)
        { ReferenceRun = run, Policy = policy };
        async Task<string> PresentAsync(RuntimeModelInputContext request)
        {
            var presented = await processor.ProcessAsync(input, request, default);
            var part = (RuntimeGovernedModelToolResult)presented.Messages[1].Contents[0];
            return part.Result.GetProperty("chunks")[0].GetProperty("content").GetString()!;
        }

        Assert.DoesNotContain("[[v:", await PresentAsync(call));
        using (var capture = RuntimeDocumentReadCapture.Begin())
        {
            RuntimeDocumentReadCapture.Observe(result, reads);
            await capture.CompleteAsync(registry, run, agent, tool, null, RuntimeToolCallIdentity.FromModelCallId("call"), result, default);
        }
        var disabled = ModelInputOverridePolicy.Apply(policy, new() { DisabledProcessors = ["references"] });
        var runOverrideResult = await PresentAsync(call with { Policy = disabled });
        Assert.Contains("[unavailable]", runOverrideResult);
        Assert.DoesNotContain("Alice", runOverrideResult);
        Assert.IsTrue(new RuntimeReferenceStream().Read(runOverrideResult, final: true).All(part => part.Kind is null));

        var qualified = await PresentAsync(call);
        Assert.AreEqual(qualified, await PresentAsync(call));
        Assert.DoesNotContain("Alice", qualified);
        var marker = new RuntimeReferenceStream().Read(qualified, final: true).Where(f => f.Kind == RuntimeReferenceKind.Document).ToArray();
        Assert.HasCount(3, marker);
        Assert.AreEqual(marker[0], marker[2]);
        Assert.AreEqual(marker[0].Text[..32], marker[1].Text[..32]);
        Assert.AreEqual(stored, result.GetProperty("chunks")[0].GetProperty("content").GetString());
        var unqualified = await PresentAsync(call with { Policy = policy with { IssuanceEnabled = false } });
        Assert.Contains(RuntimeReferenceDelivery.UnavailableValue, unqualified);
        Assert.DoesNotContain(marker[0].Text, unqualified);
        var excluded = layer with { Policies = [new("private.names", null, new Dictionary<ReferenceOrigin, bool> { [ReferenceOrigin.Knowledge] = false })] };
        Assert.AreEqual(unqualified, await PresentAsync(call with
        { Policy = new ReferencePolicyEvaluator().Resolve(ResourceScopeRef.Instance, "next", excluded, []) }));
        Assert.IsNull(await registry.ResolveAsync(run, marker[0].Text[..32], default));
        Assert.IsNull(await registry.ResolveDocumentAsync(run, marker[0].Text[..32] + "/GUESS", run.PrincipalId, null, default));
        Assert.IsNull(await registry.ResolveDocumentAsync(run with { RootRunId = "foreign" }, marker[0].Text, run.PrincipalId, null, default));
        Assert.IsNull(await registry.ResolveDocumentAsync(run, marker[0].Text, Guid.NewGuid(), null, default));
        Assert.IsNull(await registry.ResolveDocumentAsync(run, marker[0].Text, run.PrincipalId, Guid.NewGuid(), default));
        Assert.AreEqual("Alice", await registry.ResolveDocumentAsync(run, marker[0].Text, run.PrincipalId, dictionary.Consumer, default));
        var delivery = new RuntimeReferenceDelivery(registry, fixture.Assignments);
        RuntimeReferenceOutputReader Open() => delivery.Open(scope, RuntimeAssignmentTargetKind.RuntimeRun, fixture.RunId,
            run.PrincipalId, run.PrincipalId, _ => ValueTask.CompletedTask);
        var exactOutput = await Open().ReadAsync(qualified, true, default);
        Assert.Contains("Alice", exactOutput);
        Assert.Contains("alice@example.test", exactOutput);
        var assignment = (await fixture.ClaimRequiredAsync()).Assignment;
        async Task<RuntimeAssignmentTerminalCommand> FinalizeAsync(int maximum)
        {
            var schema = JsonSerializer.Deserialize<JsonElement>($$$"""
                {"type":"object","properties":{"name":{"type":"string","maxLength":{{{maximum}}},
                "x-agentstration.presentation":"reference"}},"required":["name"]}
                """);
            var material = new RuntimeDirectAgentExecutionMaterial(assignment.ExecutionMaterialId, assignment.ExecutionMaterialVersion,
                assignment.ExecutionMaterialDigest, assignment.WorkspaceId, context.TenantId, run.PrincipalId, fixture.RunId,
                new() { Messages = [new(RuntimeMessageRole.User, "customer")] }, new(), agent with { OutputSchema = schema });
            var finalizer = new RuntimeReferenceFinalizer(fixture.Runs, new ControlledSuspensionMaterials(material, null),
                registry, fixture.Clock);
            var command = new RuntimeAssignmentTerminalCommand(RuntimeAssignmentTerminalOutcome.Succeeded, Guid.NewGuid())
            { Candidate = JsonSerializer.SerializeToElement(new { name = $"[[d:{marker[0].Text}]]" }) };
            return await finalizer.ValidateAsync(assignment, command, default);
        }
        var accepted = await FinalizeAsync(100);
        Assert.AreEqual(RuntimeAssignmentTerminalOutcome.Succeeded, accepted.Outcome);
        Assert.DoesNotContain("Alice", accepted.Candidate!.Value.GetRawText());
        Assert.AreEqual(RuntimeAssignmentTerminalOutcome.Succeeded, (await FinalizeAsync(5)).Outcome);
        Assert.AreEqual(RuntimeAssignmentTerminalOutcome.Failed, (await FinalizeAsync(4)).Outcome);
        Assert.AreEqual(3, authority.Revalidations);
        var stream = Open();
        Assert.AreEqual("Alice then ", await stream.ReadAsync($"[[d:{marker[0].Text}]] then [[d:{marker[1].Text[..8]}", false, default));
        dictionary.Enabled = false;
        Assert.AreEqual(RuntimeReferenceDelivery.UnavailableValue, await stream.ReadAsync(marker[1].Text[8..] + "]]", true, default));
        var masked = await Open().ReadAsync(qualified, true, default);
        Assert.DoesNotContain("Alice", masked);
        Assert.DoesNotContain("alice@example.test", masked);
        dictionary.Enabled = true;
        authority.Pinned = new(source, snapshot with { Uid = Guid.NewGuid() });
        Assert.IsNull(await registry.ResolveDocumentAsync(run, marker[0].Text, run.PrincipalId, null, default));
        authority.Pinned = new(source, snapshot);
        await protection.RetireAsync(snapshot, default);
        Assert.IsNull(await registry.ResolveDocumentAsync(run, marker[0].Text, run.PrincipalId, null, default));
    }

    private sealed class NativeAuthority : IKnowledgeFragmentAuthority, IRuntimeRunExecutionScope
    {
        public int Revalidations { get; private set; }

        public ValueTask ValidateAsync(RuntimeRunScope scope, CancellationToken cancellationToken)
        {
            Assert.AreEqual(ResourceScopeRef.Workspace(Workspace.Value), scope.ScopeRef);
            Revalidations++;
            return ValueTask.CompletedTask;
        }

        public IDisposable Enter(RuntimeRunScope scope)
        {
            Assert.IsGreaterThan(0, Revalidations);
            return new CancellationTokenSource();
        }

        public AuthorizedFragmentDocument? Pinned { get; set; }
        public Task<AuthorizedFragmentDocument?> AuthorizeAsync(RuntimeDocumentRead read, Guid recipient, CancellationToken ct) =>
            Task.FromResult(Pinned);
    }

    private sealed class PrivateDictionary(Guid sourceUid, Guid principal) : ISecretResolver
    {
        public bool Enabled { get; set; } = true;
        public Guid Consumer { get; } = Guid.NewGuid();

        public Task<ResolvedSecret?> ResolveAsync(SecretReference secret, SecretResolutionContext context, CancellationToken cancellationToken = default)
        {
            var value = JsonSerializer.SerializeToUtf8Bytes(new
            {
                sourceUid,
                recipients = Enabled ? new[] { principal } : [],
                toolUids = new[] { Consumer },
                fragments = new { NAME_1 = "Alice", MAIL_1 = "alice@example.test" }
            });
            return Task.FromResult<ResolvedSecret?>(new(secret.Address, secret.Address, new SecretValue(value)));
        }
    }
}
