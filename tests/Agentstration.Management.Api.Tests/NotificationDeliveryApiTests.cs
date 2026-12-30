using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agentstration.Application.Work;
using Agentstration.Extensions;
using Agentstration.Extensions.Aep;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Declarative;
using Agentstration.Infrastructure.Notifications;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Core;
using Agentstration.Sources;
using Agentstration.Tools;
using Agentstration.Tools.Contracts;
using Agentstration.Work;
using Agentstration.Work.Contracts;
using Agentstration.Work.Storage.Abstractions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Client;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class NotificationDeliveryApiTests : ModelManagementApiTestBase
{
    [TestMethod]
    public async Task InstanceNotificationToolDeliversOnlyToTheInstanceInbox()
    {
        await using var factory = Factory();
        var business = await GetBootstrapContextAsync(factory);
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(business);
        using var instanceClient = factory.CreateClient();
        SelectConsoleContext(instanceClient, ResourceScopeRef.Instance);
        using var workspaceClient = factory.CreateClient();
        SelectConsoleContext(workspaceClient, ResourceScopeRef.Workspace(business.WorkspaceId));
        const string inboxPath = "/api/work/notifications";
        const string toolPath = "/api/tools/agentstration.work.notification.create/run?scopeRef=%2Finstance";
        var arguments = JsonSerializer.SerializeToElement(new
        {
            title = "Instance notice",
            message = "A notification from the Console.",
            category = "STORAGE",
            severity = "WaRnInG",
            actionUrl = "/flows/backup?scopeRef=%2Finstance#overview",
            details = new
            {
                description = "The next backup could run out of space.",
                infos = new[] { new { key = "Volume", value = "/data" }, new { key = "Free space", value = "12 GB" } }
            }
        });

        using var simulation = await instanceClient.PostAsJsonAsync(toolPath, new RunToolRequest(arguments, ToolRunMode.Simulate));
        Assert.AreEqual(HttpStatusCode.OK, simulation.StatusCode, await simulation.Content.ReadAsStringAsync());
        var preview = await simulation.Content.ReadFromJsonAsync<RunToolResponse>();
        Assert.IsTrue(preview?.Output?.GetProperty("dryRun").GetBoolean() == true);
        Assert.AreEqual("warning", preview.Output.Value.GetProperty("severity").GetString());
        Assert.IsTrue(JsonElement.DeepEquals(arguments.GetProperty("details"), preview.Output.Value.GetProperty("details")));
        Assert.IsEmpty((await instanceClient.GetFromJsonAsync<WorkNotificationInboxResponse>(inboxPath))!.Items);

        using var unauthorizedScope = await workspaceClient.PostAsJsonAsync(toolPath, new RunToolRequest(arguments, ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.Forbidden, unauthorizedScope.StatusCode);

        var missingTitle = JsonSerializer.SerializeToElement(new { message = "A title is required." });
        using var invalid = await instanceClient.PostAsJsonAsync(toolPath, new RunToolRequest(missingTitle, ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);

        using var executed = await instanceClient.PostAsJsonAsync(toolPath, new RunToolRequest(arguments, ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.OK, executed.StatusCode, await executed.Content.ReadAsStringAsync());
        var result = await executed.Content.ReadFromJsonAsync<RunToolResponse>();
        Assert.IsNotNull(result?.Output);
        var inbox = await instanceClient.GetFromJsonAsync<WorkNotificationInboxResponse>(inboxPath);
        Assert.IsNotNull(inbox);
        var item = inbox.Items.Single();
        Assert.AreEqual(result.Output.Value.GetProperty("notificationId").GetGuid(), item.Id);
        Assert.AreEqual("Instance notice", item.Title);
        Assert.AreEqual("A notification from the Console.", item.Message);
        Assert.IsFalse(item.IsRead);
        Assert.AreEqual("storage", item.Category);
        Assert.AreEqual("warning", item.Severity);
        Assert.AreEqual("/flows/backup?scopeRef=%2Finstance#overview", item.ActionUrl);
        Assert.AreEqual("The next backup could run out of space.", item.Details?.Description);
        CollectionAssert.AreEqual(new[] { new WorkNotificationInfo("Volume", "/data"), new WorkNotificationInfo("Free space", "12 GB") },
            item.Details?.Infos?.ToArray());
        Assert.AreEqual("principal", item.Sender?.Kind);
        Assert.AreEqual(item.Sender, item.InitiatedBy);
        Assert.IsNull(item.FlowRunId);
        CollectionAssert.AreEqual(new[] { "storage" }, inbox.Categories.ToArray());
        Assert.HasCount(1, (await instanceClient.GetFromJsonAsync<WorkNotificationInboxResponse>(inboxPath + "?category=StOrAgE"))!.Items);
        var otherCategory = (await instanceClient.GetFromJsonAsync<WorkNotificationInboxResponse>(inboxPath + "?category=other"))!;
        Assert.IsEmpty(otherCategory.Items);
        Assert.AreEqual(1, otherCategory.UnreadCount);
        Assert.AreEqual(1, inbox.UnreadCount);
        Assert.IsEmpty((await workspaceClient.GetFromJsonAsync<WorkNotificationInboxResponse>(inboxPath))!.Items);

        var readPath = $"{inboxPath}/{item.Id:D}/read";
        using var wrongContext = await workspaceClient.PostAsync(readPath, null);
        Assert.AreEqual(HttpStatusCode.NotFound, wrongContext.StatusCode);
        Assert.AreEqual(1, (await instanceClient.GetFromJsonAsync<WorkNotificationInboxResponse>(inboxPath))!.UnreadCount);

        var secondArguments = JsonSerializer.SerializeToElement(new { title = "Other notice", message = "Still unread." });
        using var second = await instanceClient.PostAsJsonAsync(toolPath, new RunToolRequest(secondArguments, ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode, await second.Content.ReadAsStringAsync());

        using var read = await instanceClient.PostAsync(readPath, null);
        Assert.AreEqual(HttpStatusCode.NoContent, read.StatusCode, await read.Content.ReadAsStringAsync());
        using var repeated = await instanceClient.PostAsync(readPath, null);
        Assert.AreEqual(HttpStatusCode.NoContent, repeated.StatusCode);
        var partiallyRead = (await instanceClient.GetFromJsonAsync<WorkNotificationInboxResponse>(inboxPath))!;
        Assert.AreEqual(1, partiallyRead.UnreadCount);
        Assert.IsTrue(partiallyRead.Items.Single(value => value.Id == item.Id).IsRead);
        Assert.IsFalse(partiallyRead.Items.Single(value => value.Id != item.Id).IsRead);

        using var marked = await instanceClient.PostAsync(inboxPath + "/read-all", null);
        Assert.AreEqual(HttpStatusCode.NoContent, marked.StatusCode, await marked.Content.ReadAsStringAsync());
        var readInbox = await instanceClient.GetFromJsonAsync<WorkNotificationInboxResponse>(inboxPath);
        Assert.IsNotNull(readInbox);
        Assert.IsTrue(readInbox.Items.All(value => value.IsRead));
        Assert.AreEqual(0, readInbox.UnreadCount);
        Assert.AreEqual(item.Details?.Description, readInbox.Items.Single(value => value.Id == item.Id).Details?.Description);
    }

    [TestMethod]
    public async Task InternalNotificationContractExposesEffectiveArgumentConstraints()
    {
        var definition = new WorkNotificationMcpToolDefinitionProvider().Definition;
        StringAssert.Contains(definition.Description!, "notify the user");
        StringAssert.Contains(definition.Description!, "unique notification identity");
        StringAssert.Contains(definition.Description!, "local Agentstration paths");
        var schema = definition.InputSchema;
        Assert.IsFalse(schema.GetProperty("additionalProperties").GetBoolean());
        CollectionAssert.AreEquivalent(new[] { "title", "message" },
            schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()).ToArray());
        var properties = schema.GetProperty("properties");
        Assert.AreEqual("boolean", properties.GetProperty("dryRun").GetProperty("type").GetString());
        Assert.IsFalse(properties.TryGetProperty("deliveryKey", out _));
        foreach (var (name, maximum) in new[] { ("title", 200), ("message", 4000) })
        {
            var property = properties.GetProperty(name);
            Assert.AreEqual(maximum, property.GetProperty("maxLength").GetInt32());
            Assert.IsTrue(Regex.IsMatch("value", property.GetProperty("pattern").GetString()!));
            Assert.IsFalse(Regex.IsMatch(" \t ", property.GetProperty("pattern").GetString()!));
            Assert.IsFalse(string.IsNullOrWhiteSpace(property.GetProperty("description").GetString()));
        }
        var action = properties.GetProperty("actionUrl");
        Assert.AreEqual(2048, action.GetProperty("maxLength").GetInt32());
        StringAssert.Contains(action.GetProperty("description").GetString()!, "local absolute");
        var pattern = action.GetProperty("pattern").GetString()!;
        Assert.IsTrue(Regex.IsMatch("/workplace/notifications", pattern));
        foreach (var invalid in new[] { "", "relative/path", "https://example.com", "//example.com", "/path\\segment" })
            Assert.IsFalse(Regex.IsMatch(invalid, pattern), invalid);
        var output = definition.OutputSchema!.Value;
        Assert.IsFalse(output.GetProperty("properties").TryGetProperty("deliveryKey", out _));
        Assert.IsFalse(output.GetProperty("properties").TryGetProperty("recovered", out _));
        Assert.AreEqual(2, output.GetProperty("oneOf").GetArrayLength());

        await using var factory = await ManagementServiceFixture.CreateAsync();
        var context = factory.Context;
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        var handler = factory.Services.GetServices<IInternalMcpToolHandler>()
            .Single(value => value.Definition.Name == AgentstrationInternalTools.NotificationCreate);
        foreach (var invalid in new[] { "", "relative/path", "https://example.com", "//example.com", "/path\\segment" })
        {
            var failure = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(async () => await handler.ExecuteAsync(new(
                context.TenantId, new WorkspaceId(context.WorkspaceId), context.PrincipalId, "contract-call", null,
                JsonSerializer.SerializeToElement(new { title = "Title", message = "Message", actionUrl = invalid }),
                ToolDefinitionCallerKind.Agent), default));
            Assert.AreEqual("notification_action_url_invalid", failure.Code);
        }
        var preview = await handler.ExecuteAsync(new(
            context.TenantId, new WorkspaceId(context.WorkspaceId), context.PrincipalId, "dry-run-call", null,
            JsonSerializer.SerializeToElement(new { title = "Preview", message = "Not persisted", dryRun = true }),
            ToolDefinitionCallerKind.Console), default);
        Assert.AreEqual(true, preview?.GetProperty("dryRun").GetBoolean());
        foreach (var details in new[] { """{"description":"Description only"}""", """{"infos":[{"key":"Volume","value":"/data"}]}""" })
        {
            var content = JsonSerializer.SerializeToElement(new
            {
                title = "Title",
                message = "Message",
                details = JsonSerializer.Deserialize<JsonElement>(details)
            });
            var simulated = await handler.ExecuteAsync(new(
                context.TenantId, new WorkspaceId(context.WorkspaceId), context.PrincipalId, "partial-detail", null,
                content, ToolDefinitionCallerKind.Console)
            {
                Simulation = true
            }, default);
            Assert.IsTrue(JsonElement.DeepEquals(content.GetProperty("details"), simulated!.Value.GetProperty("details")));
        }
        foreach (var details in new[] { """{}""", """{"infos":[]}""", """{"infos":[{"key":" ","value":"value"}]}""", """{"description":"Details","unknown":"extra"}""" })
        {
            var content = JsonSerializer.SerializeToElement(new
            {
                title = "Title",
                message = "Message",
                details = JsonSerializer.Deserialize<JsonElement>(details)
            });
            await Assert.ThrowsAsync<ToolDefinitionInvocationException>(async () => await handler.ExecuteAsync(new(
                context.TenantId, new WorkspaceId(context.WorkspaceId), context.PrincipalId, "invalid-detail", null,
                content, ToolDefinitionCallerKind.Console), default));
        }
        Assert.IsEmpty(await factory.Services.GetRequiredService<IWorkplaceRepository>()
            .ListNotificationsAsync(new WorkspaceId(context.WorkspaceId), null, default));
    }

    [TestMethod]
    public void NotificationDeliverySamplesUseOnlyGenericFlowAndToolSteps()
    {
        var sampleRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "samples", "notification-delivery"));
        var delivery = ResourceManifestSerializer.FromYaml<DeclarativeResourceEnvelope<DeclarativeFlowDefinition>>(
            File.ReadAllText(Path.Combine(sampleRoot, "flows", "notification-delivery.yaml")));
        var parent = ResourceManifestSerializer.FromYaml<DeclarativeResourceEnvelope<DeclarativeFlowDefinition>>(
            File.ReadAllText(Path.Combine(sampleRoot, "flows", "news-alert-parent.yaml")));
        var definition = ResourceManifestSerializer.FromYaml<ToolDefinitionResource>(
            File.ReadAllText(Path.Combine(sampleRoot, "tooldefinitions", "notification-send.yaml")));

        Assert.IsInstanceOfType<ToolFlowStepDefinition>(delivery.Definition.Graph!.Steps.Single(value => value.Name == "create-notification"));
        Assert.IsInstanceOfType<FlowCallStepDefinition>(parent.Definition.Graph!.Steps.Single(value => value.Name == "deliver"));
        Assert.AreEqual("notification-delivery", ((FlowToolDefinitionProperties)definition.Definition).Flow.Name);
        Assert.IsTrue(((FlowToolDefinitionProperties)definition.Definition).Flow.UseActiveVersion);
        Assert.IsTrue(ToolDefinitionService.SameSchema(definition.Definition.InputSchema, delivery.Definition.Graph.InputSchema));
        StringAssert.Contains(definition.Definition.Description!, "distinct notification identity");
        Assert.IsTrue(definition.Definition.InputSchema.GetProperty("properties").GetProperty("actionUrl").TryGetProperty("pattern", out _));
    }

    [TestMethod]
    public async Task InternalNotificationToolGeneratesDistinctNotificationIdentitiesForRepeatedPayloads()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        var http = factory.CreateClient();
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "mcp"), Name = "notification-test" },
            http,
            NullLoggerFactory.Instance,
            ownsHttpClient: false);
        await using var mcp = await McpClient.CreateAsync(transport, loggerFactory: NullLoggerFactory.Instance);
        var tool = (await mcp.ListToolsAsync()).Single(value => value.Name == AgentstrationInternalTools.NotificationCreate);
        StringAssert.Contains(tool.Description!, "notify the user");
        Assert.IsTrue(tool.JsonSchema.GetProperty("properties").GetProperty("actionUrl").TryGetProperty("pattern", out _));
        var arguments = new AIFunctionArguments(new Dictionary<string, object?>
        {
            ["title"] = "Daily news",
            ["message"] = "A new article is ready."
        });

        await tool.InvokeAsync(arguments);
        await tool.InvokeAsync(arguments);

        var notifications = await factory.Services.GetRequiredService<IWorkplaceRepository>()
            .ListNotificationsAsync(new WorkspaceId(context.WorkspaceId), null, default);
        Assert.HasCount(2, notifications);
        Assert.AreNotEqual(notifications[0].Id, notifications[1].Id);
        Assert.IsTrue(notifications.All(value => value.WorkspaceId.Value == context.WorkspaceId));
        var handler = factory.Services.GetServices<IInternalMcpToolHandler>()
            .Single(value => value.Definition.Name == AgentstrationInternalTools.NotificationCreate);
        var spoof = await Assert.ThrowsAsync<ToolDefinitionInvocationException>(async () => await handler.ExecuteAsync(new(
            context.TenantId,
            new WorkspaceId(context.WorkspaceId),
            context.PrincipalId,
            "spoof-call",
            null,
            JsonSerializer.SerializeToElement(new { title = "Spoof", message = "Spoof", workspaceId = Guid.NewGuid() }),
            ToolDefinitionCallerKind.Mcp), default));
        Assert.AreEqual("notification_argument_unknown", spoof.Code);
        var projected = await factory.Services.GetRequiredService<IResourceStore>().GetExactAsync<ToolResource>(
            ScopedResourceAddress.Create(ResourceScopeRef.Workspace(context.WorkspaceId), ResourceNamespace.Default,
                ToolResourceKinds.Tool,
                AgentstrationToolProvider.ToolResourceName(AgentstrationInternalTools.NotificationCreate)), default);
        Assert.IsNotNull(projected);
        Assert.AreEqual(AgentstrationInternalTools.NotificationCreate, projected.Value.Definition.ExternalId);
        Assert.AreEqual(tool.Description, projected.Value.Definition.Description);
        Assert.AreEqual(tool.JsonSchema.GetProperty("properties").GetProperty("actionUrl").GetProperty("pattern").GetString(),
            projected.Value.Definition.Schema!.Input.GetProperty("properties").GetProperty("actionUrl").GetProperty("pattern").GetString());
        var reserved = await Assert.ThrowsAsync<ToolDefinitionValidationException>(async () => await factory.Services
            .GetRequiredService<ToolDefinitionService>()
            .PutAsync(NotificationToolDefinition(
                AgentstrationInternalTools.NotificationCreate,
                "unused",
                ResourceScopeRef.Workspace(context.WorkspaceId),
                NotificationSchemas()), null, true, default));
        Assert.AreEqual("tool_definition_name_reserved", reserved.Code);
    }

    [TestMethod]
    public async Task InternalNotificationProjectionRefreshesContractWithoutEnablingDisabledTool()
    {
        await using var factory = await ManagementServiceFixture.CreateAsync();
        var context = factory.Context;
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        var scope = ResourceScopeRef.Workspace(context.WorkspaceId);
        var projection = factory.Services.GetRequiredService<InternalMcpToolProjectionService>();
        var store = factory.Services.GetRequiredService<IResourceStore>();
        var key = new ResourceKey(ToolResourceKinds.Tool, AgentstrationToolProvider.ToolResourceName(AgentstrationInternalTools.NotificationCreate));
        var address = key.AtScope(scope);
        await projection.EnsureAsync(scope, ResourceNamespace.Default, default);
        var original = (await store.GetExactAsync<ToolResource>(address, default))!;
        using var governanceScope = factory.Services.GetRequiredService<IResourceGovernanceContext>()
            .Push(ResourceGovernance.Core("tools.internal-mcp"));
        var stale = await store.PutExactAsync(scope, original.Value with
        {
            Generation = original.Value.Generation + 1,
            Definition = original.Value.Definition with
            {
                Enabled = false,
                Description = "Old description",
                Schema = new ToolSchema { Input = JsonSerializer.SerializeToElement(new { type = "object" }) }
            }
        }, original.ETag, false, default);

        await projection.EnsureAsync(scope, ResourceNamespace.Default, default);

        var refreshed = (await store.GetExactAsync<ToolResource>(address, default))!;
        Assert.IsFalse(refreshed.Value.Definition.Enabled);
        Assert.AreEqual(stale.Value.Generation + 1, refreshed.Value.Generation);
        Assert.AreEqual(new WorkNotificationMcpToolDefinitionProvider().Definition.Description, refreshed.Value.Definition.Description);
        Assert.IsTrue(refreshed.Value.Definition.Schema!.Input.GetProperty("properties").GetProperty("actionUrl").TryGetProperty("pattern", out _));
    }

    [TestMethod]
    public async Task ParentAndToolDefinitionReuseDeliveryFlowWithoutNotificationRecursion()
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var context = await GetBootstrapContextAsync(factory);
        using var requestScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context);
        var workspaceId = new WorkspaceId(context.WorkspaceId);
        var scope = ResourceScopeRef.Workspace(context.WorkspaceId);
        await factory.Services.GetRequiredService<InternalMcpToolProjectionService>()
            .EnsureAsync(scope, ResourceNamespace.Default, default);
        var schemas = NotificationSchemas();
        var flows = factory.Services.GetRequiredService<FlowService>();

        await CreateAndPublishAsync(flows, workspaceId, "notification-delivery", "1.0.0", DeliveryGraph(schemas.Input, schemas.Output), true);
        await CreateAndPublishAsync(flows, workspaceId, "news-parent", "1.0.0", ParentGraph(schemas.Input, schemas.Output), true, "Daily backup");
        var identities = factory.Services.GetRequiredService<IIdentityStore>();
        var principal = await identities.GetPrincipalAsync(context.PrincipalId, default);
        Assert.IsNotNull(principal);
        await identities.UpdatePrincipalAsync(principal with { DisplayName = "Alice" }, default);
        var definitions = factory.Services.GetRequiredService<ToolDefinitionService>();
        await definitions.PutAsync(NotificationToolDefinition("notification.send", "notification-delivery", scope, schemas), null, true, default);
        await definitions.PutAsync(NotificationToolDefinition("news.alert", "news-parent", scope, schemas), null, true, default);
        var arguments = JsonSerializer.SerializeToElement(new
        {
            title = "News detected",
            message = "Article 42 requires review.",
            actionUrl = "/tasks/article-42"
        });
        var executor = factory.Services.GetRequiredService<IToolDefinitionExecutor>();
        var invocation = new ToolDefinitionInvocation(
            context.TenantId,
            workspaceId,
            context.PrincipalId,
            ResourceNamespace.Default,
            "news.alert.v1.0.0",
            "news-alert-call-1",
            "news-correlation-1",
            arguments,
            ToolDefinitionCallerKind.Mcp);

        var first = await executor.ExecuteAsync(invocation, default);
        var replay = await executor.ExecuteAsync(invocation, default);

        Assert.IsFalse(first.Receipt.Recovered);
        Assert.IsTrue(replay.Receipt.Recovered);
        Assert.AreEqual(first.Receipt.FlowRunId, replay.Receipt.FlowRunId);
        var root = await factory.Services.GetRequiredService<FlowRunService>().GetAsync(
            first.Receipt.FlowRunId ?? throw new AssertFailedException("Expected a Flow-backed receipt."),
            new FlowRunScope(context.TenantId, workspaceId, context.PrincipalId),
            default);
        Assert.IsNotNull(root);
        var childId = root.Value.Steps.Single(value => value.StepName == "deliver").ChildFlowRunId;
        Assert.IsNotNull(childId);
        var delivery = await factory.Services.GetRequiredService<FlowRunService>().GetAsync(
            childId,
            new FlowRunScope(context.TenantId, workspaceId, context.PrincipalId),
            default);
        Assert.IsNotNull(delivery);
        Assert.AreEqual("notification-delivery", delivery.Value.FlowId.Value);
        Assert.AreEqual("1.0.0", delivery.Value.FlowVersion);
        Assert.AreEqual(arguments.GetRawText(), delivery.Value.Input.GetRawText());
        var notification = (await factory.Services.GetRequiredService<IWorkplaceRepository>()
            .ListNotificationsAsync(workspaceId, null, default)).Single();
        Assert.AreEqual(delivery.Value.Id, notification.SourceRunId);
        Assert.AreEqual("create-notification", notification.SourceStepId);
        StringAssert.Contains(notification.SourceToolCallId, "step:create-notification");
        Assert.AreEqual("flow", notification.Sender?.Kind);
        Assert.AreEqual("Daily backup", notification.Sender?.DisplayName);
        StringAssert.EndsWith(notification.Sender!.Reference, "/news-parent");
        Assert.AreEqual(new WorkNotificationActor("principal", context.PrincipalId.ToString("D"), "Alice"), notification.InitiatedBy);

        var unrelatedId = Guid.NewGuid().ToString("N");
        await factory.Services.GetRequiredService<IFlowRepository>().CreateRunAsync(delivery.Value with
        {
            Id = unrelatedId,
            Scope = delivery.Value.Scope with { PrincipalId = Guid.NewGuid() }
        }, default);
        await factory.Services.GetRequiredService<WorkplaceService>().DeliverNotificationAsync(
            new(workspaceId, "Another run", "Another owner in the same workspace", SourceRunId: unrelatedId), default);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, scope);
        var inbox = await client.GetFromJsonAsync<WorkNotificationInboxResponse>("/api/work/notifications");
        Assert.IsNotNull(inbox);
        var visible = inbox.Items.Single(value => value.Id == notification.Id.Value);
        Assert.AreEqual(delivery.Value.Id, visible.FlowRunId);
        Assert.AreEqual("create-notification", visible.FlowStepName);
        Assert.IsNull(inbox.Items.Single(value => value.Title == "Another run").FlowRunId);
        using var allowed = await client.GetAsync($"/api/flowRuns/{visible.FlowRunId}");
        Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
        using var denied = await client.GetAsync($"/api/flowRuns/{unrelatedId}");
        Assert.AreEqual(HttpStatusCode.NotFound, denied.StatusCode);


        var scheduledWorkId = WorkItemId.New();
        var triggerUid = Guid.NewGuid().ToString("N");
        await factory.Services.GetRequiredService<IWorkItemRepository>().CreateAsync(WorkItem.Create(
            scheduledWorkId, workspaceId, context.PrincipalId, "trigger", "Run backup", DateTimeOffset.UnixEpoch,
            title: "Nightly schedule", metadata: new Dictionary<string, string> { ["triggerUid"] = triggerUid }), default);
        var scheduledId = Guid.NewGuid().ToString("N");
        await factory.Services.GetRequiredService<IFlowRepository>().CreateRunAsync(root.Value with
        {
            Id = scheduledId,
            InvocationOrigin = FlowInvocationOrigin.Trigger,
            Trigger = FlowRunTrigger.Schedule,
            WorkItemResourceId = scheduledWorkId.ToString()
        }, default);
        var handler = factory.Services.GetServices<IInternalMcpToolHandler>()
            .Single(value => value.Definition.Name == AgentstrationInternalTools.NotificationCreate);
        var sent = await handler.ExecuteAsync(new(context.TenantId, workspaceId, context.PrincipalId,
            "scheduled-alert", null, arguments, ToolDefinitionCallerKind.Flow, RunId: scheduledId), default);
        var scheduledNotice = await factory.Services.GetRequiredService<IWorkplaceRepository>().GetNotificationAsync(
            workspaceId, new WorkNotificationId(sent!.Value.GetProperty("notificationId").GetGuid()), default);
        Assert.IsNotNull(scheduledNotice);
        Assert.AreEqual("Daily backup", scheduledNotice.Sender?.DisplayName);
        Assert.AreEqual(new WorkNotificationActor("trigger", triggerUid, "Nightly schedule"), scheduledNotice.InitiatedBy);

        var current = await flows.GetAsync(workspaceId, new FlowId("notification-delivery"), default);
        Assert.IsNotNull(current);
        await AddExternalDeliveryToolAsync(factory.Services.GetRequiredService<IResourceStore>(), scope, schemas);
        var updated = await flows.UpdateAsync(workspaceId, current.Value.Id, new UpdateFlowCommand(
            current.Value.Description,
            "2.0.0",
            true,
            current.Value.Definition,
            current.Value.Metadata,
            DeliveryGraph(schemas.Input, schemas.Output, "third-party.messages.send")), current.ETag, default);
        await flows.PublishVersionAsync(workspaceId, updated.Value.Id, "2.0.0", true, default);
        var parent = await flows.GetAsync(workspaceId, new FlowId("news-parent"), default);
        Assert.AreEqual(FlowCallVersionStrategy.Active, Assert.IsInstanceOfType<FlowCallStepDefinition>(parent!.Value.Graph!.Steps.Single(value => value.Name == "deliver")).Flow.VersionStrategy);
    }

    private static async Task CreateAndPublishAsync(FlowService flows, WorkspaceId workspaceId, string name, string version, FlowGraphDefinition graph, bool activate, string? displayName = null)
    {
        await flows.CreateAsync(workspaceId, new CreateFlowCommand(
            name,
            null,
            version,
            true,
            GraphOnlyDefinition(),
            Graph: graph, DisplayName: displayName), ResourceNamespace.Default, default);
        await flows.PublishVersionAsync(workspaceId, new FlowId(name), version, activate, default);
    }

    private static WorkflowFlowDefinition GraphOnlyDefinition() => new(
        "input",
        [new FlowNode("input", FlowNodeKind.Input)],
        []);

    private static ToolDefinitionResource NotificationToolDefinition(
        string name,
        string flow,
        ResourceScopeRef scope,
        (JsonElement Input, JsonElement Output) schemas) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolDefinition,
            Metadata = new ResourceMetadata { Name = name },
            ScopeRef = scope,
            Definition = new FlowToolDefinitionProperties
            {
                DisplayName = name,
                Publish = true,
                InputSchema = schemas.Input.Clone(),
                OutputSchema = schemas.Output.Clone(),
                Flow = new ToolDefinitionFlowTarget { Name = flow, UseActiveVersion = true }
            }
        };

    private static FlowGraphDefinition DeliveryGraph(JsonElement input, JsonElement output, string? toolResourceId = null) => new()
    {
        EntryStep = "input",
        InputSchema = input.Clone(),
        OutputSchema = output.Clone(),
        Steps =
        [
            new InputFlowStepDefinition { Name = "input", Schema = input.Clone() },
            new ToolFlowStepDefinition
            {
                Name = "create-notification",
                Tool = new(toolResourceId ?? AgentstrationToolProvider.ToolResourceName(AgentstrationInternalTools.NotificationCreate)),
                ArgumentsMapping = JsonSerializer.SerializeToElement(new
                {
                    title = "${input.title}",
                    message = "${input.message}",
                    actionUrl = "${input.actionUrl}"
                })
            },
            new OutputFlowStepDefinition { Name = "output", OutputMapping = JsonSerializer.SerializeToElement("${steps.create-notification.output}") }
        ],
        Transitions =
        [
            new("input-tool", "input", "completed", "create-notification"),
            new("tool-output", "create-notification", "success", "output")
        ]
    };

    private static FlowGraphDefinition ParentGraph(JsonElement input, JsonElement output) => new()
    {
        EntryStep = "input",
        InputSchema = input.Clone(),
        OutputSchema = output.Clone(),
        Steps =
        [
            new InputFlowStepDefinition { Name = "input", Schema = input.Clone() },
            new FlowCallStepDefinition { Name = "deliver", Flow = new("notification-delivery"), InputMapping = JsonSerializer.SerializeToElement("${input}") },
            new OutputFlowStepDefinition { Name = "output", OutputMapping = JsonSerializer.SerializeToElement("${steps.deliver.output}") }
        ],
        Transitions = [new("input-delivery", "input", "completed", "deliver"), new("delivery-output", "deliver", "completed", "output")]
    };

    private static (JsonElement Input, JsonElement Output) NotificationSchemas()
    {
        var input = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                title = new { type = "string" },
                message = new { type = "string" },
                actionUrl = new { type = "string" }
            },
            required = new[] { "title", "message" }
        });
        var output = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                notificationId = new { type = "string" },
                createdAt = new { type = "string" }
            },
            required = new[] { "notificationId", "createdAt" }
        });
        return (input, output);
    }

    private static async Task AddExternalDeliveryToolAsync(
        IResourceStore store,
        ResourceScopeRef scope,
        (JsonElement Input, JsonElement Output) schemas)
    {
        var now = DateTimeOffset.UnixEpoch;
        await store.PutAsync(new ToolProviderResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolProvider,
            Metadata = new ResourceMetadata { Name = "third-party" },
            ScopeRef = scope,
            Definition = new ToolProviderProperties
            {
                DisplayName = "Third-party MCP",
                ProviderType = ToolProviderType.Mcp,
                Mcp = new McpToolProviderConfiguration { Transport = McpToolProviderTransport.StreamableHttp, Endpoint = new Uri("http://127.0.0.1:9/mcp") }
            }
        }, null, true, default);
        await store.PutAsync(new ToolResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.Tool,
            Metadata = new ResourceMetadata { Name = "third-party.messages.send" },
            ScopeRef = scope,
            Definition = new ToolResourceProperties
            {
                DisplayName = "Send external message",
                Provider = new ResourceReference("third-party", scope),
                ExternalId = "messages.send",
                Enabled = true,
                Discovery = new ToolDiscoveryState { Available = true, FirstSeenAt = now, LastSeenAt = now },
                Schema = new ToolSchema { Input = schemas.Input.Clone(), Output = schemas.Output.Clone() }
            }
        }, null, true, default);
    }
}
