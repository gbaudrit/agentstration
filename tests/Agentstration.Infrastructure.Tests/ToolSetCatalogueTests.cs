using System.Text;
using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Tools;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class ToolSetCatalogueTests
{
    [TestMethod]
    public async Task NativeToolSetBindsAToolAndPublishesItsExactProviderRevision()
    {
        const string template = """
            {
              "apiVersion": "agentstration.io/v1",
              "kind": "ToolSet",
              "metadata": { "name": "readers" },
              "bindings": [{ "name": "reader", "kind": "resource", "targetKind": "Tool" }],
              "definition": {
                "displayName": "Readers",
                "version": "1.0.0",
                "publish": true,
                "members": [{ "capability": "read", "route": "default", "tool": { "binding": "reader" } }]
              }
            }
            """;
        var token = TestContext.CancellationToken;
        var scope = ResourceScopeRef.Instance;
        var target = new ScopedResourceAddress(scope, ResourceNamespace.Default, ToolResourceKinds.ToolSet, "readers");
        var raw = Encoding.UTF8.GetBytes(template);
        using var json = JsonDocument.Parse(raw);
        var entry = new ResourceManifestCatalogEntry
        {
            Identity = new(target.Kind, target.Namespace, target.Name, "1.0.0"),
            Path = "readers.json",
            ContentDigest = ResourceManifestCatalogReader.Digest(raw),
            CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(json.RootElement)
        };
        var reader = new ResourceManifestCatalogReader([new ToolSetManifestDefinitionValidator()]);
        var manifest = reader.ReadManifest(new(new("aep.example", "tools"), entry.ContentDigest), entry, raw);
        var root = Directory.CreateTempSubdirectory("bootstrap-tool-set-catalogue-");
        try
        {
            var clock = TimeProvider.System;
            await using var host = BootstrapDeclarativeRecoveryTests.CreateHost(
                $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False", postgres: false, clock);
            using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(token);
            var provider = (await store.PutExactAsync(scope, new ToolProviderResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ToolResourceKinds.ToolProvider,
                ScopeRef = scope,
                Generation = 1,
                Metadata = new() { Name = "reader-provider" },
                Definition = new() { DisplayName = "Reader provider", ProviderType = ToolProviderType.Mcp, Mcp = new() { Internal = true } }
            }, null, true, token)).Value;
            var tool = await store.PutExactAsync(scope, new ToolResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ToolResourceKinds.Tool,
                ScopeRef = scope,
                Generation = 1,
                Metadata = new() { Name = "read" },
                Definition = new()
                {
                    DisplayName = "Read",
                    ExternalId = "read",
                    Provider = new(provider.Name, scope, provider.Namespace),
                    Schema = new() { Input = JsonSerializer.SerializeToElement(new { type = "object" }) },
                    Discovery = new() { Available = true, FirstSeenAt = clock.GetUtcNow(), LastSeenAt = clock.GetUtcNow() }
                }
            }, null, true, token);
            var choice = new ResourceManifestBindingReference(scope, tool.Value.Namespace, tool.Value.Kind, tool.Value.Name);
            var bindings = new Mock<IResourceManifestBindingReferenceResolver>(MockBehavior.Strict);
            bindings.Setup(port => port.ResolveAsync(target, choice, token)).ReturnsAsync(
                new ResourceIdentitySnapshot(tool.Value.Uid, scope, tool.Value.Namespace, tool.Value.Kind, tool.Value.Name,
                    tool.Value.Generation, null, tool.ETag));
            var prepared = await new ResourceManifestBindingPreparer(reader, bindings.Object).PrepareAsync(
                manifest, scope, null, [new("reader", new(Reference: choice))], token);
            Assert.AreEqual(tool.Value.Uid, prepared.Bindings.Single().Native?.Uid);
            var dependency = BootstrapCompositionDependencyPlanner.Describe(prepared.Document)!.Requirements.Single();
            Assert.AreEqual(ToolResourceKinds.Tool, dependency.TargetKind);
            Assert.AreEqual(new ResourceReference(tool.Value.Name, scope, tool.Value.Namespace), dependency.References.Single().Resource);

            var writes = new Mock<IResourceScopeOperations>(MockBehavior.Strict);
            AllowWrite<ToolSetResource>();
            AllowWrite<ToolSetVersionResource>();
            var sets = new ToolSetService(store,
                new ResourceReferenceResolver(store, host.GetRequiredService<IResourceScopeResolver>()),
                writes.Object, Mock.Of<ISecurityAuditWriter>(), clock);
            var handler = new ToolSetBootstrapResourceHandler(sets);
            var operation = new BootstrapResourceOperationContext("tools", "readers.json", BootstrapProfileScope.Instance);
            Assert.AreEqual(BootstrapResourceDisposition.Create,
                (await handler.PlanAsync(prepared.Document, operation, new BootstrapPlanningContext(), token)).Disposition);
            Assert.AreEqual(BootstrapResourceApplyResult.Created, await handler.ApplyAsync(prepared.Document, operation, token));
            var published = (await sets.GetVersionExactAsync(scope, target.Namespace, target.Name, "1.0.0", token))!;
            var member = published.Value.Members.Single();
            Assert.AreEqual(tool.Value.Uid, member.ToolUid);
            Assert.AreEqual(provider.Uid, member.ProviderUid);
            Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await handler.ApplyAsync(prepared.Document, operation, token));
            Assert.AreEqual(published.ETag, (await sets.GetVersionExactAsync(scope, target.Namespace, target.Name, "1.0.0", token))?.ETag);

            void AllowWrite<T>() where T : Resource =>
                writes.Setup(port => port.WriteAsync(It.IsAny<Resource>(), scope, AuthorizationPermissions.ResourcesWrite,
                        It.IsAny<Func<CancellationToken, Task<StoredResource<T>>>>(), token))
                    .Returns((Resource _, ResourceScopeRef _, string _, Func<CancellationToken, Task<StoredResource<T>>> write,
                        CancellationToken ct) => write(ct));
        }
        finally { root.Delete(recursive: true); }
    }

    public TestContext TestContext { get; set; }
}
