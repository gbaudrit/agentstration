using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Application.Work;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Tools;
using Agentstration.Work;
using Agentstration.Work.Storage.Abstractions;

namespace Agentstration.Infrastructure.Notifications;

public sealed class WorkNotificationMcpToolDefinitionProvider : IInternalMcpToolDefinitionProvider
{
    private static readonly object Category = new
    {
        type = "string",
        maxLength = WorkplaceService.MaximumNotificationCategoryLength,
        pattern = WorkplaceService.NotificationCategoryPattern,
        description = "Optional category identifier, such as storage."
    };

    private static readonly object SeverityInput = new
    {
        type = "string",
        pattern = @"^(?:[Ii][Nn][Ff][Oo]|[Ss][Uu][Cc][Cc][Ee][Ss][Ss]|[Ww][Aa][Rr][Nn][Ii][Nn][Gg]|[Ee][Rr][Rr][Oo][Rr])$(?![\s\S])",
        description = "Optional severity: info, success, warning, or error, regardless of case. Defaults to info."
    };

    private static readonly object Details = new
    {
        type = "object",
        description = "Optional plain-text description and ordered information rows.",
        properties = new
        {
            description = new { type = "string", maxLength = WorkplaceService.MaximumNotificationDescriptionLength, pattern = @"\S" },
            infos = new
            {
                type = "array",
                maxItems = WorkplaceService.MaximumNotificationInfoCount,
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        key = new { type = "string", maxLength = WorkplaceService.MaximumNotificationInfoKeyLength, pattern = @"\S", description = "Display label." },
                        value = new { type = "string", maxLength = WorkplaceService.MaximumNotificationInfoValueLength, pattern = @"\S", description = "Display-ready text." }
                    },
                    required = new[] { "key", "value" },
                    additionalProperties = false
                }
            }
        },
        additionalProperties = false
    };

    public InternalMcpToolDefinition Definition { get; } = new(
        AgentstrationInternalTools.NotificationCreate,
        "Create in-product notification",
        "Creates a durable in-product notification for the current context. Use it to notify the user about a relevant event or result. Agentstration generates a unique notification identity and derives provenance from execution context. Optional actions can target only local Agentstration paths, not external URLs.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                title = new { type = "string", maxLength = 200, pattern = @"\S", description = "Short user-visible notification heading." },
                message = new { type = "string", maxLength = 4000, pattern = @"\S", description = "Short user-visible notification preview." },
                category = Category,
                severity = SeverityInput,
                details = Details,
                actionUrl = new { type = "string", maxLength = 2048, pattern = @"^/(?!/)[^\\]*$", description = "Optional local absolute Agentstration path beginning with one slash. External URLs and backslashes are not supported." },
                dryRun = new { type = "boolean", description = "Returns a notification preview without creating it." }
            },
            required = new[] { "title", "message" },
            additionalProperties = false
        }),
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                notificationId = new { type = "string" },
                createdAt = new { type = "string" },
                dryRun = new { type = "boolean" },
                title = new { type = "string" },
                message = new { type = "string" },
                category = Category,
                severity = new { type = "string", @enum = new[] { "info", "success", "warning", "error" } },
                details = Details,
                actionUrl = new { type = "string" }
            },
            oneOf = new object[]
            {
                new { required = new[] { "notificationId", "createdAt", "dryRun" } },
                new { required = new[] { "dryRun", "title", "message" } }
            },
            additionalProperties = false
        }));
}

public sealed class WorkNotificationMcpTool(
    WorkplaceService workplace,
    WorkNotificationMcpToolDefinitionProvider definitionProvider,
    FlowRunService flowRuns,
    FlowService flows,
    IIdentityStore identities,
    IWorkItemRepository workItems) : IInternalMcpToolHandler
{
    private static readonly JsonSerializerOptions PreviewJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public InternalMcpToolDefinition Definition => definitionProvider.Definition;

    public async Task<JsonElement?> ExecuteAsync(InternalMcpToolInvocation invocation, CancellationToken cancellationToken)
    {
        var arguments = invocation.Arguments;
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new ToolDefinitionInvocationException("notification_arguments_invalid", "Notification arguments must be a JSON object.");
        var properties = Definition.InputSchema.GetProperty("properties");
        var unknown = arguments.EnumerateObject().Select(value => value.Name).FirstOrDefault(name => !properties.TryGetProperty(name, out _));
        if (unknown is not null)
            throw new ToolDefinitionInvocationException("notification_argument_unknown", $"Notification argument '{unknown}' is not declared by the Tool schema.");

        try
        {
            var command = WorkplaceService.ValidateNotification(new WorkplaceService.DeliverNotificationCommand(
                invocation.WorkspaceId,
                Required(arguments, "title"),
                Required(arguments, "message"),
                Optional(arguments, "actionUrl"),
                invocation.CorrelationId,
                invocation.RunId,
                invocation.FlowStepId,
                invocation.CallId)
            {
                Category = Optional(arguments, "category"),
                Severity = Optional(arguments, "severity"),
                Details = arguments.TryGetProperty("details", out var details)
                    ? details.Deserialize<WorkNotificationDetails>(JsonSerializerOptions.Web) : null
            });
            ToolInputSchemaValidator.Validate(Definition.InputSchema, arguments);
            if (invocation.Simulation || ToolDryRunContract.IsEnabled(arguments))
                return JsonSerializer.SerializeToElement(new
                {
                    dryRun = true,
                    command.Title,
                    command.Message,
                    command.ActionUrl,
                    command.Category,
                    severity = command.Severity ?? "info",
                    command.Details
                }, PreviewJson);

            var (sender, initiatedBy) = await ResolveActorsAsync(invocation, cancellationToken);
            var delivery = await workplace.DeliverNotificationAsync(
                command with { Sender = sender, InitiatedBy = initiatedBy }, cancellationToken);
            return JsonSerializer.SerializeToElement(new
            {
                dryRun = false,
                notificationId = delivery.Notification.Id.Value,
                createdAt = delivery.Notification.CreatedAt
            });
        }
        catch (WorkValidationException exception)
        {
            throw new ToolDefinitionInvocationException(exception.Code, exception.Message, exception);
        }
        catch (ToolInputValidationException exception)
        {
            throw new ToolDefinitionInvocationException(exception.Code, exception.Message, exception);
        }
        catch (JsonException exception)
        {
            throw new ToolDefinitionInvocationException("notification_details_invalid", "Notification details must contain plain text and ordered key/value rows.", exception);
        }
    }

    private async Task<(WorkNotificationActor Sender, WorkNotificationActor Initiator)> ResolveActorsAsync(
        InternalMcpToolInvocation invocation, CancellationToken token)
    {
        var scope = new FlowRunScope(invocation.TenantId, invocation.WorkspaceId, invocation.PrincipalId);
        if (invocation.RunId is { } runId && await flowRuns.GetAsync(runId, scope, token) is { } source)
        {
            var root = await FindBusinessRunAsync(source.Value, token);
            var address = ScopedResourceAddress.Create(root.DefinitionSnapshot.ScopeRef,
                root.FlowId.Namespace, FlowResourceKinds.Flow, root.FlowId.Value);
            var flow = await flows.GetExactAsync(address.ScopeRef, root.FlowId, token);
            var sender = new WorkNotificationActor("flow", address.ToString(), flow?.Value.DisplayName ?? flow?.Value.Name ?? root.FlowId.Value);
            var initiator = root.InvocationOrigin == FlowInvocationOrigin.Trigger
                ? await TriggerActorAsync(root, token)
                : await PrincipalActorAsync(root.Scope.PrincipalId, token);
            return (sender, initiator);
        }

        var principal = await PrincipalActorAsync(invocation.PrincipalId, token);
        var directSender = invocation.CallerKind == ToolDefinitionCallerKind.Agent
            && invocation.CallerId is { } agent && agent.StartsWith("agent:", StringComparison.Ordinal)
            ? new WorkNotificationActor("agent", agent, invocation.CallerDisplayName ?? agent[6..])
            : principal;
        return (directSender, principal);
    }

    private async Task<FlowRun> FindBusinessRunAsync(FlowRun source, CancellationToken token)
    {
        var run = source;
        var visited = new HashSet<string>(StringComparer.Ordinal) { source.Id };
        while (run.ParentFlowRunId is { } parentId && visited.Count <= 64 && visited.Add(parentId))
        {
            var parent = await flowRuns.GetAsync(parentId, source.Scope, token);
            if (parent is null || parent.Value.Scope != source.Scope)
                break;
            run = parent.Value;
        }

        return run;
    }

    private async Task<WorkNotificationActor> TriggerActorAsync(FlowRun run, CancellationToken token)
    {
        if (Guid.TryParse(run.WorkItemResourceId, out var workItemId))
        {
            var work = await workItems.GetExactAsync(run.ExecutionScopeRef, run.Scope.PrincipalId, new WorkItemId(workItemId), token);
            if (work?.Value.Metadata.TryGetValue("triggerUid", out var uid) == true)
                return new("trigger", uid, work.Value.Title ?? work.Value.Metadata.GetValueOrDefault("triggerName"));
        }

        return new("trigger", run.CausationId ?? run.Id, null);
    }

    private async Task<WorkNotificationActor> PrincipalActorAsync(Guid principalId, CancellationToken token)
    {
        var principal = await identities.GetPrincipalAsync(principalId, token);
        return new("principal", principalId.ToString("D"), principal?.DisplayName);
    }

    private static string Required(JsonElement arguments, string name) =>
        Optional(arguments, name) ?? throw new ToolDefinitionInvocationException("notification_argument_required", $"Notification argument '{name}' is required.");

    private static string? Optional(JsonElement arguments, string name) =>
        arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

public sealed class InternalMcpToolProjectionService(
    IResourceStore store,
    IEnumerable<IInternalMcpToolDefinitionProvider> definitions,
    TimeProvider timeProvider,
    IResourceGovernanceContext governance)
{
    public async Task EnsureAsync(ResourceScopeRef scope, ResourceNamespace @namespace, CancellationToken cancellationToken)
    {
        if (scope.Kind is not ResourceScopeKind.Instance and not ResourceScopeKind.Workspace)
            throw new ToolResourceValidationException("Internal MCP Tools require an Instance or Workspace scope.");
        var initialCategories = await EnsureManagedResourcesAsync(scope, @namespace, cancellationToken);
        foreach (var (category, toolName) in initialCategories)
            await EnsureInitialCategoryAsync(category, toolName, scope, @namespace, cancellationToken);
    }

    private async Task<IReadOnlyList<(InitialToolCategory Category, string ToolName)>> EnsureManagedResourcesAsync(
        ResourceScopeRef scope,
        ResourceNamespace @namespace,
        CancellationToken cancellationToken)
    {
        using var governanceScope = governance.Push(ResourceGovernance.Core("tools.internal-mcp"));
        var initialCategories = new List<(InitialToolCategory Category, string ToolName)>();
        var providerKey = new ResourceKey(ToolResourceKinds.ToolProvider, AgentstrationToolProvider.Name, @namespace);
        var provider = await store.GetExactAsync<ToolProviderResource>(providerKey.AtScope(scope), cancellationToken)
            ?? await CreateOrReadAsync(Provider(scope, @namespace), scope, cancellationToken);
        if (provider.Value.Definition.Mcp?.Internal != true || provider.Value.ScopeRef != scope)
            throw new ToolResourceValidationException("The reserved Agentstration ToolProvider identity is already in use.");

        var now = timeProvider.GetUtcNow();
        foreach (var definition in definitions.Select(value => value.Definition))
        {
            var name = AgentstrationToolProvider.ToolResourceName(definition.Name);
            var key = new ResourceKey(ToolResourceKinds.Tool, name, @namespace);
            var existing = await store.GetExactAsync<ToolResource>(key.AtScope(scope), cancellationToken);
            if (existing is null)
            {
                existing = await CreateOrReadAsync(new ToolResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = ToolResourceKinds.Tool,
                    Metadata = new ResourceMetadata { Name = name, Namespace = @namespace },
                    ScopeRef = scope,
                    Generation = 1,
                    Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded },
                    Definition = new ToolResourceProperties
                    {
                        DisplayName = definition.DisplayName,
                        Description = definition.Description,
                        Enabled = true,
                        RequiresApproval = definition.RequiresApproval,
                        Provider = new ResourceReference(AgentstrationToolProvider.Name, scope, @namespace),
                        ExternalId = definition.Name,
                        Discovery = new ToolDiscoveryState { Available = true, FirstSeenAt = now, LastSeenAt = now },
                        Schema = new ToolSchema { Input = definition.InputSchema.Clone(), Output = definition.OutputSchema?.Clone() },
                        Metadata = new Dictionary<string, JsonElement>
                        {
                            ["agentstration.implementation"] = JsonSerializer.SerializeToElement("internal")
                        }
                    }
                }, scope, cancellationToken);

                if (definition.InitialCategory is { } category)
                    initialCategories.Add((category, name));
            }

            if (existing.Value.Definition.ExternalId != definition.Name
                || existing.Value.Definition.Provider?.Name != AgentstrationToolProvider.Name
                || existing.Value.ScopeRef != scope)
                throw new ToolResourceValidationException($"The reserved internal Tool identity '{name}' is already in use.");
            if (existing.Value.Definition.Description != definition.Description
                || !ToolDefinitionService.SameSchema(existing.Value.Definition.Schema?.Input, definition.InputSchema)
                || !ToolDefinitionService.SameSchema(existing.Value.Definition.Schema?.Output, definition.OutputSchema))
            {
                await store.PutExactAsync(scope, existing.Value with
                {
                    Generation = checked(existing.Value.Generation + 1),
                    Definition = existing.Value.Definition with
                    {
                        Description = definition.Description,
                        Schema = new ToolSchema { Input = definition.InputSchema.Clone(), Output = definition.OutputSchema?.Clone() }
                    }
                }, existing.ETag, false, cancellationToken);
            }
        }

        return initialCategories;
    }

    private async Task EnsureInitialCategoryAsync(
        InitialToolCategory category,
        string toolName,
        ResourceScopeRef scope,
        ResourceNamespace @namespace,
        CancellationToken cancellationToken)
    {
        var key = new ResourceKey(ToolResourceKinds.ToolCategory, category.Name, @namespace);
        if (await store.GetExactAsync<ToolCategoryResource>(key.AtScope(scope), cancellationToken) is not null) return;
        _ = await CreateOrReadAsync(new ToolCategoryResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolCategory,
            Metadata = new ResourceMetadata { Name = category.Name, Namespace = @namespace },
            ScopeRef = scope,
            Generation = 1,
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded },
            Definition = new ToolCategoryProperties
            {
                DisplayName = category.DisplayName,
                Description = category.Description,
                Tools = [new ResourceReference(toolName, scope, @namespace)]
            }
        }, scope, cancellationToken);
    }

    private async Task<StoredResource<T>> CreateOrReadAsync<T>(T resource, ResourceScopeRef scope, CancellationToken cancellationToken)
        where T : Resource
    {
        try
        {
            return await store.PutExactAsync(scope, resource, null, true, cancellationToken);
        }
        catch (ResourceConcurrencyException)
        {
            var existing = await store.GetExactAsync<T>(ScopedResourceAddress.Create(
                scope,
                resource.Namespace,
                resource.Kind,
                resource.Name), cancellationToken);
            if (existing is null) throw;
            return existing;
        }
    }

    private static ToolProviderResource Provider(ResourceScopeRef scope, ResourceNamespace @namespace) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ToolResourceKinds.ToolProvider,
        Metadata = new ResourceMetadata { Name = AgentstrationToolProvider.Name, Namespace = @namespace },
        ScopeRef = scope,
        Generation = 1,
        Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded },
        Definition = new ToolProviderProperties
        {
            DisplayName = "Agentstration",
            ProviderType = ToolProviderType.Mcp,
            Mcp = new McpToolProviderConfiguration { Internal = true },
            Discovery = new ToolProviderDiscoveryState
            {
                Status = "connected",
                Capabilities = new Dictionary<string, bool> { ["tools"] = true }
            }
        }
    };
}
