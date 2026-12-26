using System.Security.Claims;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Aep;
using Agentstration.Asc.Server;
using Asc.Samples.StructuredDocuments;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class AscStructuredBindingTests
{
    [TestMethod]
    public async Task ConfigurationValidatesTheAdvertisedProfileAndDefinitionBeforeGrantingALease()
    {
        var clock = new Clock();
        var factory = new Factory(clock);
        var bindings = new AscDocumentAepBindings(factory, new HttpContextAccessor(), _ => true, clock);
        var model = StructuredSampleAccess.ModelBinding;
        var request = factory.Request();
        var unsupported = model with { IngestionProfile = model.IngestionProfile! with { Version = "2" } };
        var mismatch = model with { Mapping = model.Mapping! with { Digest = model.Model.Digest } };

        await RefuseAsync(unsupported, "unsupported_capability");
        await RefuseAsync(mismatch, "invalid_model_digest");
        _ = await bindings.ConfigureAsync(request, Caller("author"), default);

        async Task RefuseAsync(AscModelBinding candidate, string code)
        {
            var error = await Assert.ThrowsAsync<AscException>(() => bindings.ConfigureAsync(
                request with { ModelBinding = JsonSerializer.SerializeToElement(candidate, AscContract.JsonOptions) },
                Caller("author"), default));
            Assert.AreEqual(code, error.Code);
        }
    }

    [TestMethod]
    public async Task ProtectedSelectionAndCallerAreRecheckedAndTheResolvedGrantAlsoExpires()
    {
        var clock = new Clock();
        var factory = new Factory(clock);
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var bindings = new AscDocumentAepBindings(factory, http, _ => true, clock);
        var caller = Caller("author");
        var lease = await bindings.ConfigureAsync(factory.Request(), caller, default);
        http.HttpContext.Request.Headers[AepStorageProtocol.BindingHeader] = lease.Token;

        await using var mcp = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new());
        var call = Call(caller);
        var store = StructuredSampleAccess.Store;
        var target = Factory.Selection;
        var bound = await bindings.ResolveAsync(call, store, target, default);
        var authorized = await bound.Authorize(call, default);
        Assert.AreEqual(target, authorized.Selection);
        await DeniedAsync(() => bindings.ResolveAsync(Call(Caller("other")), store, target, default).AsTask());
        await DeniedAsync(() => bindings.ResolveAsync(call, store,
            target with { Target = target.Target! with { AdoptionId = "other" } }, default).AsTask());

        clock.Now = lease.ExpiresAt;
        await DeniedAsync(() => bindings.ResolveAsync(call, store, target, default).AsTask());
        await DeniedAsync(() => bound.Authorize(call, default).AsTask());

        RequestContext<CallToolRequestParams> Call(ClaimsPrincipal user) => new(mcp,
            new JsonRpcRequest { Method = "tools/call", Context = new() { User = user } }, new() { Name = "ascdoc_ingest" });

        static async Task DeniedAsync(Func<Task> action) =>
            Assert.AreEqual("forbidden", (await Assert.ThrowsAsync<AscException>(action)).Code);
    }

    private static ClaimsPrincipal Caller(string subject) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, subject)], "fixture"));

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Factory : IAscDocumentAepBindingFactory
    {
        private readonly MemoryDocumentProvider provider;
        private readonly TimeProvider clock;
        private readonly AscDocumentPolicy policy = new StructuredSampleAccess().Policy;
        public static AscDocumentSelection Selection { get; } = new("sample") { Target = StructuredSampleAccess.ModelBinding.Target };
        public IReadOnlyList<AepStorageTypeContribution> Contributions { get; }

        public Factory(TimeProvider clock)
        {
            this.clock = clock;
            provider = new(StructuredSampleAccess.Schema, clock);
            var schema = provider.ConfigurationSchema;
            var digest = AepSchemaDigest.Compute(schema);
            var offered = provider.StructuredCapabilities.Single();
            var query = new AepStorageQueryProfile(offered.Query.Id, offered.Query.Version, offered.Query.Encoding);
            var version = new AepStorageTypeVersion("1", digest, schema, digest, schema, false, [],
                new(false, false, false, false), new(50, 1024, 1024),
                new(AscDocuments.Profile, "sample", "ascdoc", provider.ProviderId, provider.ProviderVersion)
                {
                    Contract = AscContract.Identity,
                    Revision = AscContract.Version,
                    McpProtocolVersion = AscContract.McpProtocolVersion
                })
            {
                Documents = new(true, true, true, true, true, [query])
                {
                    DocumentSelection = true,
                    Structured = [new(offered.ModelFormat, offered.ModelDialect,
                        new(offered.Ingestion.Id, offered.Ingestion.Version, offered.Ingestion.Encoding),
                        query, offered.SupportedConstructs)]
                }
            };
            Contributions = [new("sample", "Sample", version.Version, [version])];
        }

        public AepStorageBindingRequest Request()
        {
            var version = Contributions.Single().Versions.Single();
            var empty = JsonSerializer.SerializeToElement(new { });
            return new("sample", version.Version, AepStorageProtocol.Digest(version),
                JsonSerializer.SerializeToElement(StructuredSampleAccess.Store, AscContract.JsonOptions), [], empty, empty,
                JsonSerializer.SerializeToElement(policy, AscContract.JsonOptions), new string('a', 64), clock.GetUtcNow().AddMinutes(1))
            {
                DocumentSelection = JsonSerializer.SerializeToElement(Selection, AscContract.JsonOptions),
                ModelBinding = JsonSerializer.SerializeToElement(StructuredSampleAccess.ModelBinding, AscContract.JsonOptions)
            };
        }

        public ValueTask<AscDocumentBinding> CreateAsync(AepStorageBindingRequest request, ClaimsPrincipal caller, CancellationToken ct)
        {
            var context = new AscDocumentContext(StructuredSampleAccess.Store, Selection,
                caller.FindFirst(ClaimTypes.NameIdentifier)!.Value, "initial", policy);
            return ValueTask.FromResult(new AscDocumentBinding(context.Store, policy, provider, (_, _) => ValueTask.FromResult(context)));
        }
    }
}
