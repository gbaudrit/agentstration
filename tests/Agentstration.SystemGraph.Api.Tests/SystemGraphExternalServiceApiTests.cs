using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class SystemGraphExternalServiceApiTests : ModelManagementApiTestBase
{
    [TestMethod]
    [DataRow("full")]
    [DataRow("implicit-namespace")]
    [DataRow("secured")]
    [DataRow("opaque")]
    [DataRow("userinfo")]
    [DataRow("dynamic")]
    [DataRow("type-hidden")]
    [DataRow("type-discover-only")]
    [DataRow("service-discover-only")]
    public async Task OnlyTypedPublicLiteralOriginsWithBothBindingPermissionsEnterTheGraph(string scenario)
    {
        await using var factory = Factory();
        var current = await GetBootstrapContextAsync(factory);
        var actor = ResourceScopeRef.Workspace(current.WorkspaceId);
        var ns = new ResourceNamespace("external-services");
        var store = factory.Services.GetRequiredService<IResourceStore>();
        var policies = factory.Services.GetRequiredService<IResourceAccessPolicyService>();
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        var expectsOrigin = scenario is "full" or "implicit-namespace";
        var uri = scenario == "userinfo" ? "https://user:credential@public.example.invalid/private?token=literal-secret#fragment"
            : "https://public.example.invalid/private?token=literal-secret#fragment";
        ConnectedServiceResource service;
        using (scopes.PushSystem())
        {
            var type = (await store.PutExactAsync(ResourceScopeRef.Instance, new ConnectedServiceTypeResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ConnectedServiceResourceKinds.ConnectedServiceType,
                ScopeRef = ResourceScopeRef.Instance,
                Metadata = new() { Name = "uri-type", Namespace = scenario == "implicit-namespace" ? ns : new("external-types") },
                Definition = new()
                {
                    DisplayName = "HTTP type",
                    PreferredVersion = "1.0.0",
                    Versions =
                [new("1.0.0", "fixture-schema", JsonSerializer.SerializeToElement(new { type = "object" }),
                    [new("endpoint", true, ConnectedServiceValueType.Text, scenario == "secured" ? ConnectedServiceValueProtection.Secured : ConnectedServiceValueProtection.Standard, "uri")], [])]
                }
            }, null, true, default)).Value;
            service = (await store.PutExactAsync(ResourceScopeRef.Instance, new ConnectedServiceResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ConnectedServiceResourceKinds.ConnectedService,
                ScopeRef = ResourceScopeRef.Instance,
                Metadata = new() { Name = "remote-api", Namespace = ns },
                Definition = new()
                {
                    DisplayName = "Remote API",
                    Options = JsonSerializer.SerializeToElement(new { endpoint = uri }),
                    Type = new() { Type = new(type.Name, type.ScopeRef, scenario == "implicit-namespace" ? null : type.Namespace), TypeUid = type.Uid, Version = "1.0.0", SchemaDigest = "fixture-schema" },
                    Bindings = scenario == "opaque" ? [] : [new() { InputId = "endpoint", Kind = scenario == "dynamic" ? ConnectedServiceBindingKind.Parameter : ConnectedServiceBindingKind.Literal, Literal = JsonSerializer.SerializeToElement(uri) }]
                }
            }, null, true, default)).Value;
            if (scenario != "type-hidden")
                await policies.PutAsync(new(new(type.Uid, type.ScopeRef!.Value, type.Namespace, type.Kind),
                    [new(actor, scenario == "type-discover-only" ? [ResourceAccessAction.Discover] : [ResourceAccessAction.Discover, ResourceAccessAction.Use])]), null, default);
            await policies.PutAsync(new(new(service.Uid, service.ScopeRef!.Value, service.Namespace, service.Kind),
                [new(actor, scenario == "service-discover-only" ? [ResourceAccessAction.Discover] : [ResourceAccessAction.Discover, ResourceAccessAction.Use])]), null, default);
        }
        using var client = factory.CreateClient(); SelectConsoleContext(client, actor);
        var path = "namespace=" + ns.Value + "&root=" + Uri.EscapeDataString(SystemGraphIds.Definition(service.Uid));
        var strict = await client.GetFromJsonAsync<SystemGraphPage>("/api/system-graph?" + path);
        using var response = await client.GetAsync("/api/system-graph/stream?direction=dependencies&" + path);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var frames = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<SystemGraphStreamFrame>(line, JsonSerializerOptions.Web)!).ToArray();
        Assert.AreEqual("complete", frames[^1].Kind);
        foreach (var nodes in new[] { strict!.Nodes, frames.SelectMany(frame => frame.Nodes).ToArray() })
        {
            var endpoints = nodes.Where(node => node.ExternalService is not null).ToArray();
            Assert.AreEqual(expectsOrigin ? 1 : 0, endpoints.Length);
            if (expectsOrigin)
            {
                Assert.AreEqual(service.Uid, endpoints[0].Identity.ResourceUid);
                Assert.AreNotEqual(SystemGraphIds.Definition(service.Uid), endpoints[0].Id);
                Assert.AreEqual("https://public.example.invalid", endpoints[0].ExternalService!.Origin);
                Assert.AreEqual("endpoint", endpoints[0].ExternalService!.InputId);
                Assert.IsNull(endpoints[0].Evidence, "An external origin must not claim its declaring service generation.");
            }
        }
        var json = JsonSerializer.Serialize(new { strict, frames });
        foreach (var secret in new[] { "/private", "literal-secret", "credential", "#fragment" }) Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
        if (!expectsOrigin) Assert.DoesNotContain("public.example.invalid", json, StringComparison.Ordinal);
    }
}
