using System.IO.Pipelines;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Agentstration.Asc.Server;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class AscStoreLifecycleTests
{
    private static readonly AscStoreLifecycleTarget Target =
        new(new("10000000-0000-0000-0000-000000000001"), "/workspace/first",
            new("20000000-0000-0000-0000-000000000001"));
    private static readonly JsonElement Configuration = JsonSerializer.SerializeToElement(new { format = "notes" });
    private static readonly string Digest = AscStoreLifecycle.ConfigurationDigest(Configuration);
    private static readonly FixedTime Clock = new();

    [TestMethod]
    public async Task EnsureUsesOnlyTheBoundTargetAndKeepsTheLocatorInStructuredReply()
    {
        AscStoreLifecycleBinding? observed = null;
        var server = Server(Grant(AscStoreLifecycle.Ensure), (binding, _) =>
        {
            observed = binding;
            return ValueTask.FromResult(new AscStoreLifecycleResult(AscStoreLifecycleStatus.Ready, "private-locator"));
        });
        await WithPeerAsync(server, async peer =>
        {
            var client = new AscStoreLifecycleClient(peer, Target, Digest);
            var result = await client.InvokeAsync(AscStoreLifecycle.Ensure, "ensure", new("request-one"));
            Assert.AreEqual(AscStoreLifecycleStatus.Ready, result.Status);
            Assert.AreEqual("private-locator", result.Locator);
            Assert.AreEqual("[REDACTED]", result.ToString());
            Assert.IsNotNull(observed);
            Assert.AreEqual(Target, observed.Target);
            var actualDigest = observed.ExpectedConfigurationDigest;
            Assert.AreEqual(Digest, actualDigest);
            Assert.AreEqual("[REDACTED]", observed.ToString());
        });
    }

    [TestMethod]
    public Task CallerCannotSetTheStoreAndAUsageOrInspectGrantCannotReachEnsure() =>
        ForbidEnsureAsync(Grant(AscStoreLifecycle.Inspect), "forbidden");

    [TestMethod]
    public Task ExpiredGrantCannotReachEnsure() =>
        ForbidEnsureAsync(Grant(AscStoreLifecycle.Ensure) with { ExpiresAt = Clock.GetUtcNow() }, "request_expired");

    [TestMethod]
    public Task AlteredConfigurationCannotReachEnsure() =>
        ForbidEnsureAsync(Grant(AscStoreLifecycle.Ensure) with { Configuration = JsonSerializer.SerializeToElement(new { format = "other" }) },
            "invalid_configuration");

    [TestMethod]
    public Task ClientRejectsReceiptForAnotherScopedStore()
    {
        var wrongTarget = Target with { OwningScope = "/workspace/elsewhere" };
        var server = Server(Grant(AscStoreLifecycle.Ensure) with { Target = wrongTarget },
            (_, _) => ValueTask.FromResult(new AscStoreLifecycleResult(AscStoreLifecycleStatus.Ready, "wrong-locator")));
        return WithPeerAsync(server, async peer =>
        {
            var client = new AscStoreLifecycleClient(peer, Target, Digest);
            var error = await Assert.ThrowsExactlyAsync<AscException>(() =>
                client.InvokeAsync(AscStoreLifecycle.Ensure, "ensure", new("one")));
            Assert.AreEqual("invalid_result", error.Code);
            Assert.DoesNotContain("wrong-locator", error.Message);
        });
    }

    [TestMethod]
    public void RejectsUnsupportedAndAmbiguousLifecycleDescriptors()
    {
        var ensure = new AscStoreLifecycleRoute(AscStoreLifecycle.Ensure, "ensure", ShouldNotExecute);
        Assert.ThrowsExactly<AscException>(() => new AscStoreLifecycleServer([], Resolve));
        Assert.ThrowsExactly<AscException>(() => new AscStoreLifecycleServer([ensure, ensure with { ToolName = "another" }], Resolve));
        Assert.ThrowsExactly<AscException>(() => new AscStoreLifecycleServer([ensure, ensure with { Operation = AscStoreLifecycle.Delete }], Resolve));
    }

    [TestMethod]
    public void OnlyConfirmedDeletionCanClaimARemovalGuarantee()
    {
        foreach (var invalid in new AscStoreLifecycleResult[]
        {
            new(AscStoreLifecycleStatus.Ready),
            new(AscStoreLifecycleStatus.Deleted),
            new(AscStoreLifecycleStatus.Uncertain, Removal: AscStoreRemoval.ActiveData),
            new(AscStoreLifecycleStatus.Deleted, "locator", AscStoreRemoval.ActiveData)
        })
            Assert.ThrowsExactly<AscException>(() => AscStoreLifecycle.ValidateResult(AscStoreLifecycle.Delete, invalid));
        AscStoreLifecycle.ValidateResult(AscStoreLifecycle.Delete,
            new(AscStoreLifecycleStatus.Deleted, Removal: AscStoreRemoval.ActiveData));
        AscStoreLifecycle.ValidateResult(AscStoreLifecycle.Delete, new(AscStoreLifecycleStatus.Uncertain));
    }

    [TestMethod]
    public void LifecycleSchemasPinTheOperationAndExposeNoTechnicalInput()
    {
        var input = AscSchemas.StoreLifecycleInput(AscStoreLifecycle.Ensure);
        var output = AscSchemas.StoreLifecycleOutput(AscStoreLifecycle.Ensure);
        Assert.HasCount(1, input.GetProperty("properties").EnumerateObject().ToArray());
        Assert.IsTrue(input.GetProperty("properties").TryGetProperty("requestId", out _));
        Assert.IsTrue(AscSchemas.MatchesOperation(AscStoreLifecycle.Profile, AscStoreLifecycle.Ensure, input, output));
        Assert.IsFalse(AscSchemas.MatchesOperation(AscStoreLifecycle.Profile, AscStoreLifecycle.Inspect, input, output));
        Assert.IsFalse(AscSchemas.MatchesOperation(AscContract.Profile, "describe", input, output));
    }

    private static Task ForbidEnsureAsync(AscStoreLifecycleBinding grant, string code)
    {
        var server = Server(grant, ShouldNotExecute);
        return WithPeerAsync(server, async peer =>
        {
            var substitution = await peer.CallToolAsync("ensure", new Dictionary<string, object?>
            {
                ["requestId"] = "one",
                ["storeUid"] = Target.StoreUid
            });
            Assert.AreEqual(true, substitution.IsError);
            Assert.AreEqual("invalid_request", substitution.StructuredContent!.Value.GetProperty("error").GetProperty("code").GetString());
            var client = new AscStoreLifecycleClient(peer, Target, Digest);
            var error = await Assert.ThrowsExactlyAsync<AscException>(() =>
                client.InvokeAsync(AscStoreLifecycle.Ensure, "ensure", new("two")));
            Assert.AreEqual(code, error.Code);
        });
    }

    private static AscStoreLifecycleBinding Grant(string operation) =>
        new(Target, operation, Digest, Configuration, "scope-grant", Clock.GetUtcNow().AddMinutes(1));

    private static ValueTask<AscStoreLifecycleBinding> Resolve(RequestContext<CallToolRequestParams> request, CancellationToken ct) =>
        ValueTask.FromResult(Grant(AscStoreLifecycle.Ensure));

    private static ValueTask<AscStoreLifecycleResult> ShouldNotExecute(AscStoreLifecycleBinding binding, CancellationToken ct) =>
        throw new AssertFailedException("An invalid grant reached the provider.");

    private static AscStoreLifecycleServer Server(AscStoreLifecycleBinding grant, AscStoreLifecycleHandler handler) =>
        new([new(AscStoreLifecycle.Ensure, "ensure", handler)], (_, _) => ValueTask.FromResult(grant), Clock);

    private static async Task WithPeerAsync(AscStoreLifecycleServer server, Func<McpClient, Task> scenario)
    {
        var requests = new Pipe();
        var responses = new Pipe();
        await using var serverInput = requests.Reader.AsStream();
        await using var serverOutput = responses.Writer.AsStream();
        await using var clientInput = responses.Reader.AsStream();
        await using var clientOutput = requests.Writer.AsStream();
        await using var peer = McpServer.Create(new StreamServerTransport(serverInput, serverOutput), new()
        {
            ProtocolVersion = AscContract.McpProtocolVersion,
            Handlers = new()
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [.. server.DescribeTools()] }),
                CallToolHandler = server.CallToolAsync
            }
        });
        using var stop = new CancellationTokenSource();
        var serve = peer.RunAsync(stop.Token);
        try
        {
            await using var client = await McpClient.CreateAsync(new StreamClientTransport(clientOutput, clientInput),
                new() { ProtocolVersion = AscContract.McpProtocolVersion });
            await scenario(client);
        }
        finally
        {
            await stop.CancelAsync();
            await serve;
        }
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }
}
