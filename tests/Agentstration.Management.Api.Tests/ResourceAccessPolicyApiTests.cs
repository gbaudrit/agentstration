using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Tools;
using Microsoft.Extensions.DependencyInjection;
using Agentstration.Parameters;
using Agentstration.Parameters.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed partial class ResourceAccessPolicyApiTests : ModelManagementApiTestBase
{
    [TestMethod]
    public async Task OperationalActivationIsReadableForInheritedResourcesAndRejectsForeignWritesAndStaleEtags()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var context = await GetBootstrapContextAsync(factory);
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        const string flowPath = "/api/flows/knowledge-retrieval-builtin?scopeRef=%2Finstance";
        using var before = await client.GetAsync(flowPath);
        var definition = await before.Content.ReadAsStringAsync();
        using var flow = JsonDocument.Parse(definition);
        var uid = flow.RootElement.GetProperty("uid").GetGuid();
        var path = $"/api/resource-access-policies/{uid}/activation";
        var initial = (await client.GetFromJsonAsync<ResourceActivationResponse>(path))!;
        using var disabledResponse = await client.PutAsJsonAsync(path, new ResourceActivationRequest(initial.Resource, false));
        Assert.AreEqual(HttpStatusCode.OK, disabledResponse.StatusCode, await disabledResponse.Content.ReadAsStringAsync());
        var disabled = (await disabledResponse.Content.ReadFromJsonAsync<ResourceActivationResponse>())!;
        Assert.IsFalse(disabled.Enabled);
        using var stale = await client.PutAsJsonAsync(path, new ResourceActivationRequest(initial.Resource, true));
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
        using var forged = await client.PutAsJsonAsync(path, new ResourceActivationRequest(initial.Resource with { Namespace = ResourceNamespace.Parse("foreign") }, true));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, forged.StatusCode);
        using var after = await client.GetAsync(flowPath);
        Assert.AreEqual(definition, await after.Content.ReadAsStringAsync());
        Assert.AreEqual(before.Headers.ETag, after.Headers.ETag);
        using var grant = await client.PutAsJsonAsync($"/api/resource-access-policies/{uid}",
            new ResourceAccessPolicy(initial.Resource, []) { AllDescendantActions = [ResourceAccessAction.Discover, ResourceAccessAction.Use] });
        Assert.AreEqual(HttpStatusCode.OK, grant.StatusCode);
        SelectConsoleContext(client, ResourceScopeRef.Workspace(context.WorkspaceId));
        Assert.IsFalse((await client.GetFromJsonAsync<ResourceActivationResponse>(path))!.Enabled);
        using var unauthorizedRequest = new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(new ResourceActivationRequest(initial.Resource, true)) };
        unauthorizedRequest.Headers.IfMatch.ParseAdd(disabled.ETag!);
        using var unauthorized = await client.SendAsync(unauthorizedRequest);
        Assert.AreEqual(HttpStatusCode.Forbidden, unauthorized.StatusCode);
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        using var denied = await client.GetAsync(path.Replace(uid.ToString(), Guid.NewGuid().ToString(), StringComparison.Ordinal));
        Assert.AreEqual(HttpStatusCode.NotFound, denied.StatusCode);
        using var enableRequest = new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(new ResourceActivationRequest(initial.Resource, true)) };
        enableRequest.Headers.IfMatch.ParseAdd(disabled.ETag!);
        using var enabled = await client.SendAsync(enableRequest);
        Assert.AreEqual(HttpStatusCode.OK, enabled.StatusCode);
        Assert.IsTrue((await client.GetFromJsonAsync<ResourceActivationResponse>(path))!.Enabled);
    }

    [TestMethod]
    public async Task NativePublishedFlowAndToolSetAllowDescendantsWithoutChangingTheirDefinitions()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var context = await GetBootstrapContextAsync(factory);
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        const string flowPath = "/api/flows/knowledge-retrieval-builtin?scopeRef=%2Finstance";
        using var beforeFlow = await client.GetAsync(flowPath);
        var flowJson = await beforeFlow.Content.ReadAsStringAsync();
        using var flow = JsonDocument.Parse(flowJson);
        var root = flow.RootElement;
        var flowIdentity = new ResourceAccessIdentity(root.GetProperty("uid").GetGuid(), ResourceScopeRef.Instance,
            ResourceNamespace.Default, "Flow", 0, root.GetProperty("activeVersion").GetString());
        var actions = new[] { ResourceAccessAction.Discover, ResourceAccessAction.Use };
        using var rejected = await client.PutAsJsonAsync($"/api/resource-access-policies/{flowIdentity.Uid}",
            new ResourceAccessPolicy(flowIdentity with { Version = "PublishedVersion" }, []) { AllDescendantActions = actions });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        using var granted = await client.PutAsJsonAsync($"/api/resource-access-policies/{flowIdentity.Uid}",
            new ResourceAccessPolicy(flowIdentity, []) { AllDescendantActions = actions });
        Assert.AreEqual(HttpStatusCode.OK, granted.StatusCode, await granted.Content.ReadAsStringAsync());
        using var afterFlow = await client.GetAsync(flowPath);
        Assert.AreEqual(beforeFlow.Headers.ETag, afterFlow.Headers.ETag);
        Assert.AreEqual(flowJson, await afterFlow.Content.ReadAsStringAsync());

        const string setPath = "/api/toolsets/staged-artifacts-builtin?scopeRef=%2Finstance";
        using var beforeSet = await client.GetAsync(setPath);
        var set = (await beforeSet.Content.ReadFromJsonAsync<ToolSetResource>())!;
        var snapshot = (await client.GetFromJsonAsync<ResourceRelatedAccessSnapshot>($"/api/resource-access-policies/{set.Uid}/related"))!;
        Assert.IsNotEmpty(snapshot.Resources, "Core components compose native Tools through their exact immutable publication.");
        var workspace = ResourceScopeRef.Workspace(context.WorkspaceId);
        var request = new ResourceRelatedAccessPreviewRequest(snapshot.MembershipToken,
            snapshot.Resources.ToDictionary(item => item.Resource.Uid, item => item.Policy?.ETag), [], [workspace])
        {
            ParentPolicy = new(snapshot.Parent, []) { AllDescendantActions = actions },
            GrantParentAccessToMembers = true
        };
        using var preview = await client.PostAsJsonAsync($"/api/resource-access-policies/{set.Uid}/related/preview", request);
        Assert.AreEqual(HttpStatusCode.OK, preview.StatusCode, await preview.Content.ReadAsStringAsync());
        Assert.IsTrue((await preview.Content.ReadFromJsonAsync<ResourceRelatedAccessPreview>())!.Scopes.Single().Resources.All(item => item.Authorized));
        using var saved = await client.PostAsJsonAsync($"/api/resource-access-policies/{set.Uid}/related/draft", request);
        Assert.AreEqual(HttpStatusCode.OK, saved.StatusCode, await saved.Content.ReadAsStringAsync());
        var evaluation = (await client.GetFromJsonAsync<ResourceRelatedAccessEvaluation>(
            $"/api/resource-access-policies/{set.Uid}/related/evaluate?consumerScopeRef={Uri.EscapeDataString(workspace.Value)}"))!;
        Assert.AreEqual(snapshot.Resources.Count, evaluation.Usable);
        using var afterSet = await client.GetAsync(setPath);
        Assert.AreEqual(beforeSet.Headers.ETag, afterSet.Headers.ETag);
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(set),
            JsonSerializer.SerializeToElement((await afterSet.Content.ReadFromJsonAsync<ToolSetResource>())!)));
    }

    [TestMethod]
    public async Task CrudAndEvaluationUseExactResourceIdentityAndIndependentConcurrency()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var targets = (await client.GetFromJsonAsync<ResourceScopeTargetResponse[]>(
            $"/api/resource-scopes/targets?kind={ParameterResourceKinds.Parameter}"))!;
        var tenant = targets.Single(value => value.Kind == ResourceScopeKind.Tenant).ScopeRef;
        var workspace = targets.Single(value => value.Kind == ResourceScopeKind.Workspace).ScopeRef;
        SelectConsoleContext(client, tenant);

        using var createdResponse = await client.PostAsJsonAsync("/api/parameters", new CreateParameterRequest(
            "shared-policy-api", new ParameterProperties
            {
                DisplayName = "Shared policy API",
                ValueType = ParameterValueType.Text,
                Value = JsonSerializer.SerializeToElement("value")
            }, tenant));
        Assert.AreEqual(HttpStatusCode.Created, createdResponse.StatusCode);
        var resourceEtag = createdResponse.Headers.ETag!.ToString();
        var resource = (await createdResponse.Content.ReadFromJsonAsync<ParameterResource>())!;
        var identity = new ResourceAccessIdentity(resource.Uid, tenant, resource.Namespace,
            resource.Kind, resource.Generation);
        var policy = new ResourceAccessPolicy(identity,
        [
            new(workspace, [ResourceAccessAction.Use])
        ]);

        using var put = await client.PutAsJsonAsync($"/api/resource-access-policies/{resource.Uid:D}", policy);
        Assert.AreEqual(HttpStatusCode.OK, put.StatusCode);
        var policyEtag = put.Headers.ETag!.ToString();
        Assert.AreNotEqual(resourceEtag, policyEtag);

        using var read = await client.GetAsync($"/api/resource-access-policies/{resource.Uid:D}");
        Assert.AreEqual(HttpStatusCode.OK, read.StatusCode);
        Assert.AreEqual(policyEtag, read.Headers.ETag!.ToString());
        var saved = (await read.Content.ReadFromJsonAsync<ResourceAccessPolicy>())!;
        Assert.AreEqual(resource.Uid, saved.Resource.Uid);
        Assert.AreEqual(workspace, saved.Grants.Single().TargetScopeRef);

        var listed = await client.GetFromJsonAsync<ValueResponse<ResourceAccessPolicyResponse>>(
            $"/api/resource-access-policies?ownerScopeRef={Uri.EscapeDataString(tenant.Value)}");
        Assert.AreEqual(resource.Uid, listed!.Value.Single().Policy.Resource.Uid);

        using var allowed = await client.PostAsJsonAsync(
            $"/api/resource-access-policies/{resource.Uid:D}/evaluate",
            new EvaluateResourceAccessRequest(identity, workspace, ResourceAccessAction.Use));
        Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
        Assert.AreEqual(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.ExactGrant),
            await allowed.Content.ReadFromJsonAsync<ResourceAccessDecision>());

        using var denied = await client.PostAsJsonAsync(
            $"/api/resource-access-policies/{resource.Uid:D}/evaluate",
            new EvaluateResourceAccessRequest(identity, workspace, ResourceAccessAction.Discover));
        Assert.AreEqual(HttpStatusCode.OK, denied.StatusCode);
        var deniedDecision = await denied.Content.ReadFromJsonAsync<ResourceAccessDecision>();
        Assert.IsFalse(deniedDecision!.Allowed);
        Assert.AreEqual(ResourceAccessDecisionReasons.GrantMissing, deniedDecision.ReasonCode);

        using var staleDelete = new HttpRequestMessage(HttpMethod.Delete,
            $"/api/resource-access-policies/{resource.Uid:D}");
        staleDelete.Headers.IfMatch.ParseAdd("\"stale\"");
        using var staleDeleteResponse = await client.SendAsync(staleDelete);
        Assert.AreEqual(HttpStatusCode.Conflict, staleDeleteResponse.StatusCode);

        using var resourceRead = await client.GetAsync(
            $"/api/parameters/shared-policy-api?scopeRef={Uri.EscapeDataString(tenant.Value)}");
        Assert.AreEqual(resourceEtag, resourceRead.Headers.ETag!.ToString());

        using var delete = new HttpRequestMessage(HttpMethod.Delete,
            $"/api/resource-access-policies/{resource.Uid:D}");
        delete.Headers.IfMatch.ParseAdd(policyEtag);
        using var deleted = await client.SendAsync(delete);
        Assert.AreEqual(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await client.GetAsync($"/api/resource-access-policies/{resource.Uid:D}")).StatusCode);
    }
    [TestMethod]
    public async Task RelatedPreviewAndActivationKeepPolicyAndOperationalCommandsIndependentAndRejectDescendantAdministration()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        var context = await GetBootstrapContextAsync(factory);
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        Guid parentUid;
        ToolResource tool;
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            var store = factory.Services.GetRequiredService<IResourceStore>();
            var registration = await store.PutExactAsync(ResourceScopeRef.Instance, new ExtensionRegistrationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1, Kind = ExtensionKinds.ExtensionRegistration, ScopeRef = ResourceScopeRef.Instance,
                Metadata = new() { Name = "feature-preview-api" }, Generation = 1,
                Definition = new() { DisplayName = "Feature preview", Endpoint = new("http://localhost:1"), ExpectedExtensionId = "tests.preview" }
            }, null, true, default);
            parentUid = registration.Value.Uid;
            using var governance = factory.Services.GetRequiredService<IResourceGovernanceContext>().Push(ResourceGovernance.Extension(
                "/instance/ExtensionRegistration/default/feature-preview-api", "tests.preview", "1.0.0", parentUid));
            tool = (await store.PutExactAsync(ResourceScopeRef.Instance, new ToolResource
            {
                ApiVersion = ResourceApiVersions.CoreV1, Kind = ToolResourceKinds.Tool, ScopeRef = ResourceScopeRef.Instance,
                Metadata = new() { Name = "feature-preview-api" }, Generation = 1,
                Definition = new() { DisplayName = "Feature preview", ExternalId = "preview", Enabled = false,
                    Schema = new() { Input = JsonSerializer.SerializeToElement(new { type = "object" }) } }
            }, null, true, default)).Value;
        }
        var policy = new ResourceAccessPolicy(new(parentUid, ResourceScopeRef.Instance, ResourceNamespace.Default, ExtensionKinds.ExtensionRegistration), [])
            { AllDescendantActions = [ResourceAccessAction.Discover, ResourceAccessAction.Use] };
        using var grant = await client.PutAsJsonAsync($"/api/resource-access-policies/{parentUid}", policy);
        Assert.AreEqual(HttpStatusCode.OK, grant.StatusCode);
        var snapshot = (await client.GetFromJsonAsync<ResourceRelatedAccessSnapshot>($"/api/resource-access-policies/{parentUid}/related"))!;
        var workspace = ResourceScopeRef.Workspace(context.WorkspaceId);
        var preview = new ResourceRelatedAccessPreviewRequest(snapshot.MembershipToken, snapshot.Resources.ToDictionary(item => item.Resource.Uid, item => item.Policy?.ETag),
            [new(workspace, ResourceRelatedAccessMode.Allow)], [workspace]);
        using var response = await client.PostAsJsonAsync($"/api/resource-access-policies/{parentUid}/related/preview", preview);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<ResourceRelatedAccessPreview>())!;
        Assert.IsTrue(result.Scopes.Single().Resources.Single().Authorized);
        Assert.IsTrue(result.Scopes.Single().Resources.Single().Disabled);
        using var missingPolicy = await client.GetAsync($"/api/resource-access-policies/{tool.Uid}");
        Assert.AreEqual(HttpStatusCode.NotFound, missingPolicy.StatusCode);
        var activation = new ResourceRelatedActivationRequest(snapshot.MembershipToken, true,
            snapshot.Resources.ToDictionary(item => item.Resource.Uid, item => item.OperationalETag), [tool.Uid]);
        using var activated = await client.PostAsJsonAsync($"/api/resource-access-policies/{parentUid}/related/activation", activation);
        Assert.AreEqual(HttpStatusCode.OK, activated.StatusCode);
        Assert.IsTrue((await activated.Content.ReadFromJsonAsync<ResourceRelatedAccessResult[]>())!.Single().Applied);
        using var stale = await client.PostAsJsonAsync($"/api/resource-access-policies/{parentUid}/related/preview", preview with { MembershipToken = "stale" });
        Assert.AreEqual(HttpStatusCode.Conflict, stale.StatusCode);
        using var forged = await client.PostAsJsonAsync($"/api/resource-access-policies/{parentUid}/related/preview", preview with { Changes = [new(workspace, ResourceRelatedAccessMode.Allow, [Guid.NewGuid()], true)] });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, forged.StatusCode);
        using var missingChanges = await client.PostAsJsonAsync($"/api/resource-access-policies/{parentUid}/related/preview", preview with { Changes = null! });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, missingChanges.StatusCode);
        using var missingMembers = await client.PostAsJsonAsync($"/api/resource-access-policies/{parentUid}/related/activation", activation with { ResourceUids = null! });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, missingMembers.StatusCode);
        SelectConsoleContext(client, workspace);
        using var denied = await client.PostAsJsonAsync($"/api/resource-access-policies/{parentUid}/related/preview", preview);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        using var deniedActivation = await client.PostAsJsonAsync($"/api/resource-access-policies/{parentUid}/related/activation", activation);
        Assert.AreEqual(HttpStatusCode.Forbidden, deniedActivation.StatusCode);
    }

}
