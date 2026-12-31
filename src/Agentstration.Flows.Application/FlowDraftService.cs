using System.Text.Json;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Agentstration.Flows.Application;

public sealed record CreateFlowDraftCommand(string Name, string DisplayName, string? Description, IReadOnlyDictionary<string, string>? Configuration, string Template, string UpdatedBy = "local-user")
{
    public FlowTransformationTemplate? Transformation { get; init; }
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public FlowMetadataPatch? DescriptiveMetadata { get; init; }
}
public sealed record UpdateFlowDraftCommand(string DisplayName, string? Description, IReadOnlyDictionary<string, string>? Configuration, FlowGraphDefinition Definition, string UpdatedBy)
{
    public string? ExpectedMetadataETag { get; init; }
}

public sealed class FlowDraftService(IFlowRepository repository, FlowService flows, IFlowDefinitionValidator validator, TimeProvider timeProvider)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions IndentedJsonOptions = new(JsonOptions) { WriteIndented = true };
    private static readonly ISerializer YamlSerializer = new SerializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance).DisableAliases().Build();
    private static readonly IDeserializer YamlDeserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .WithAttemptingUnquotedStringTypeDeserialization()
        .Build();

    public async Task<StoredFlowDraft> CreateAsync(WorkspaceId workspaceId, CreateFlowDraftCommand command, CancellationToken cancellationToken)
        => await CreateExactAsync(workspaceId, ResourceScopeRef.Workspace(workspaceId.Value), command, cancellationToken);

    public async Task<StoredFlowDraft> CreateExactAsync(WorkspaceId workspaceId, ResourceScopeRef ownerScopeRef, CreateFlowDraftCommand command, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command.DisplayName);
        var id = new FlowId(command.Name, command.Namespace);
        if (await repository.GetDraftExactAsync(workspaceId, ownerScopeRef, id, cancellationToken) is not null || await repository.GetExactAsync(ownerScopeRef, id, cancellationToken) is not null)
            throw new FlowConcurrencyException($"Flow '{id}' already exists.");
        var now = timeProvider.GetUtcNow();
        var graph = command.Transformation is { } transformation
            ? FlowDraftTemplates.CreateTransformation(transformation) : FlowDraftTemplates.Create(command.Template);
        var draft = new FlowDraft
        {
            WorkspaceId = workspaceId,
            ScopeRef = ownerScopeRef,
            Id = $"{command.Name}-draft",
            FlowId = id,
            DisplayName = command.DisplayName,
            Description = command.Description,
            Configuration = Copy(command.Configuration),
            Definition = graph,
            CreatedAt = now,
            UpdatedAt = now,
            UpdatedBy = command.UpdatedBy
        };
        FlowValidator.Validate(new FlowResource(ownerScopeRef, id, command.Name, command.Description, "0.1.0", true, null,
            FlowDraftSnapshotAdapter.ToRoutingDefinition(graph), Copy(command.Configuration), now, now, command.DisplayName, graph));
        await flows.CreateExactAsync(ownerScopeRef, new CreateFlowCommand(command.Name, command.Description, "0.1.0", true, FlowDraftSnapshotAdapter.ToRoutingDefinition(graph), command.Configuration, DisplayName: command.DisplayName)
        {
            DescriptiveMetadata = command.DescriptiveMetadata
        }, id.Namespace, cancellationToken);
        return await repository.CreateDraftAsync(draft, cancellationToken);
    }

    public async Task<StoredFlow> GetOwnerExactAsync(ResourceScopeRef ownerScopeRef, FlowId flowId, CancellationToken cancellationToken) =>
        await repository.GetExactAsync(ownerScopeRef, flowId, cancellationToken) ?? throw new FlowNotFoundException(flowId);

    public Task<StoredFlowDraft?> GetAsync(WorkspaceId workspaceId, FlowId flowId, CancellationToken cancellationToken) => repository.GetDraftAsync(workspaceId, flowId, cancellationToken);
    public Task<StoredFlowDraft?> GetExactAsync(WorkspaceId workspaceId, ResourceScopeRef ownerScopeRef, FlowId flowId, CancellationToken cancellationToken) => repository.GetDraftExactAsync(workspaceId, ownerScopeRef, flowId, cancellationToken);

    public async Task<StoredFlowDraft> SaveAsync(WorkspaceId workspaceId, FlowId flowId, UpdateFlowDraftCommand command, string expectedETag, CancellationToken cancellationToken)
        => await SaveExactAsync(workspaceId, ResourceScopeRef.Workspace(workspaceId.Value), flowId, command, expectedETag, cancellationToken);

    public async Task<StoredFlowDraft> SaveExactAsync(WorkspaceId workspaceId, ResourceScopeRef ownerScopeRef, FlowId flowId, UpdateFlowDraftCommand command, string expectedETag, CancellationToken cancellationToken)
    {
        var stored = await RequiredExactAsync(workspaceId, ownerScopeRef, flowId, cancellationToken);
        var owner = await GetOwnerExactAsync(ownerScopeRef, flowId, cancellationToken);
        await flows.EnsureEditorAsync(owner.Value.Governance, cancellationToken);
        if (command.ExpectedMetadataETag is { } expected)
            FlowService.RequireMetadataRevision(owner.Value, expected);
        var updated = stored.Value with
        {
            DisplayName = command.DisplayName,
            Description = command.Description,
            Configuration = Copy(command.Configuration ?? stored.Value.Configuration),
            Definition = command.Definition,
            Revision = stored.Value.Revision + 1,
            UpdatedAt = timeProvider.GetUtcNow(),
            UpdatedBy = command.UpdatedBy
        };
        return await repository.UpdateDraftAsync(updated, expectedETag, cancellationToken);
    }

    public async ValueTask<FlowValidationResult> ValidateAsync(WorkspaceId workspaceId, FlowId flowId, CancellationToken cancellationToken)
        => await ValidateExactAsync(workspaceId, ResourceScopeRef.Workspace(workspaceId.Value), flowId, cancellationToken);

    public async ValueTask<FlowValidationResult> ValidateExactAsync(WorkspaceId workspaceId, ResourceScopeRef ownerScopeRef, FlowId flowId, CancellationToken cancellationToken)
    {
        var draft = await RequiredExactAsync(workspaceId, ownerScopeRef, flowId, cancellationToken);
        return await validator.ValidateAsync(draft.Value.Definition, new FlowValidationContext(true, workspaceId, flowId) { OwnerScopeRef = ownerScopeRef }, cancellationToken);
    }

    public async Task<StoredFlowVersion> PublishAsync(WorkspaceId workspaceId, FlowId flowId, string version, string? releaseNotes, bool activate, CancellationToken cancellationToken)
        => await PublishExactAsync(workspaceId, ResourceScopeRef.Workspace(workspaceId.Value), flowId, version, releaseNotes, activate, cancellationToken);

    public async Task<StoredFlowVersion> PublishExactAsync(WorkspaceId workspaceId, ResourceScopeRef ownerScopeRef, FlowId flowId, string version, string? releaseNotes, bool activate, CancellationToken cancellationToken)
    {
        var draft = await RequiredExactAsync(workspaceId, ownerScopeRef, flowId, cancellationToken);
        if (await repository.GetVersionExactAsync(ownerScopeRef, flowId, version, cancellationToken) is not null)
            throw new FlowValidationException("flow_version_already_published", $"Flow version '{version}' has already been published. Choose a new version.");
        var validation = await validator.ValidateAsync(draft.Value.Definition, new FlowValidationContext(true, workspaceId, flowId) { OwnerScopeRef = ownerScopeRef }, cancellationToken);
        if (!validation.IsValid) throw new FlowValidationException("flow_validation_failed", "The Flow Draft contains validation errors and cannot be published.");
        var definition = await repository.GetExactAsync(ownerScopeRef, flowId, cancellationToken) ?? throw new FlowNotFoundException(flowId);
        await flows.UpdateExactAsync(ownerScopeRef, flowId, new UpdateFlowCommand(draft.Value.Description, version, true, FlowDraftSnapshotAdapter.ToPublishedDefinition(draft.Value.Definition), draft.Value.Configuration,
            draft.Value.Definition, draft.Value.DisplayName), definition.ETag, cancellationToken);
        return await flows.PublishVersionExactAsync(ownerScopeRef, flowId, version, activate, cancellationToken, releaseNotes);
    }

    public async Task<StoredFlowDraft> CreateFromVersionAsync(WorkspaceId workspaceId, FlowId flowId, string version, string updatedBy, CancellationToken cancellationToken)
        => await CreateFromVersionExactAsync(workspaceId, ResourceScopeRef.Workspace(workspaceId.Value), flowId, version, updatedBy, cancellationToken);

    public async Task<StoredFlowDraft> CreateFromVersionExactAsync(WorkspaceId workspaceId, ResourceScopeRef ownerScopeRef, FlowId flowId, string version, string updatedBy, CancellationToken cancellationToken)
    {
        var published = await repository.GetVersionExactAsync(ownerScopeRef, flowId, version, cancellationToken) ?? throw new FlowValidationException("flow_version_not_found", $"Flow version '{version}' was not found.");
        if (published.Value.Graph is null) throw new FlowValidationException("flow_version_graph_missing", "This legacy Flow version has no editable graph definition.");
        var flow = await GetOwnerExactAsync(ownerScopeRef, flowId, cancellationToken);
        await flows.EnsureEditorAsync(flow.Value.Governance, cancellationToken);
        if (published.Value.ResourceUid is { } uid && uid != flow.Value.Uid)
            throw new FlowConcurrencyException("The selected version belongs to a different Flow.");
        var current = await repository.GetDraftExactAsync(workspaceId, ownerScopeRef, flowId, cancellationToken);
        if (current is null)
        {
            var now = timeProvider.GetUtcNow();
            return await repository.CreateDraftAsync(new FlowDraft
            {
                WorkspaceId = workspaceId,
                ScopeRef = ownerScopeRef,
                Id = $"{flowId.Value}-draft",
                FlowId = flowId,
                DisplayName = flow.Value.DisplayName ?? flow.Value.Name,
                Description = published.Value.Description,
                Configuration = Copy(published.Value.Metadata),
                Definition = published.Value.Graph,
                CreatedAt = now,
                UpdatedAt = now,
                UpdatedBy = updatedBy
            }, cancellationToken);
        }
        var updated = current.Value with
        {
            Definition = published.Value.Graph,
            Configuration = Copy(published.Value.Metadata),
            Revision = current.Value.Revision + 1,
            UpdatedAt = timeProvider.GetUtcNow(),
            UpdatedBy = updatedBy
        };
        return await repository.UpdateDraftAsync(updated, current.ETag, cancellationToken);
    }

    public async Task<string> GetSourceAsync(WorkspaceId workspaceId, FlowId flowId, string format, CancellationToken cancellationToken)
        => await GetSourceExactAsync(workspaceId, ResourceScopeRef.Workspace(workspaceId.Value), flowId, format, cancellationToken);

    public async Task<string> GetSourceExactAsync(WorkspaceId workspaceId, ResourceScopeRef ownerScopeRef, FlowId flowId, string format, CancellationToken cancellationToken)
    {
        var draft = await RequiredExactAsync(workspaceId, ownerScopeRef, flowId, cancellationToken);
        return format.Equals("json", StringComparison.OrdinalIgnoreCase)
            ? JsonSerializer.Serialize(draft.Value.Definition, IndentedJsonOptions)
            : ToYaml(draft.Value.Definition);
    }

    public FlowGraphDefinition ParseSource(string source, string format)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        if (source.Length > 1_000_000) throw new FlowValidationException("flow_source_too_large", "Flow source cannot exceed 1 MB.");
        try
        {
            if (format.Equals("json", StringComparison.OrdinalIgnoreCase))
                return JsonSerializer.Deserialize<FlowGraphDefinition>(source, JsonOptions) ?? throw new JsonException("The source is empty.");
            var yamlObject = YamlDeserializer.Deserialize<object>(source);
            var normalized = NormalizeYaml(yamlObject);
            var json = JsonSerializer.Serialize(normalized, JsonOptions);
            return JsonSerializer.Deserialize<FlowGraphDefinition>(json, JsonOptions) ?? throw new JsonException("The source is empty.");
        }
        catch (Exception exception) when (exception is not FlowValidationException)
        {
            throw new FlowValidationException("flow_source_invalid", $"The {format.ToUpperInvariant()} definition is invalid: {exception.Message}");
        }
    }

    public static string ToYaml(FlowGraphDefinition definition)
    {
        var json = JsonSerializer.Serialize(definition, JsonOptions);
        var normalized = NormalizeJson(JsonDocument.Parse(json).RootElement);
        return YamlSerializer.Serialize(normalized);
    }

    private async Task<StoredFlowDraft> RequiredAsync(WorkspaceId workspaceId, FlowId flowId, CancellationToken token) => await repository.GetDraftAsync(workspaceId, flowId, token) ?? throw new FlowNotFoundException(flowId);
    private async Task<StoredFlowDraft> RequiredExactAsync(WorkspaceId workspaceId, ResourceScopeRef ownerScopeRef, FlowId flowId, CancellationToken token) => await repository.GetDraftExactAsync(workspaceId, ownerScopeRef, flowId, token) ?? throw new FlowNotFoundException(flowId);
    private static IReadOnlyDictionary<string, string> Copy(IReadOnlyDictionary<string, string>? source) => source is null ? new Dictionary<string, string>() : new Dictionary<string, string>(source, StringComparer.Ordinal);

    private static object? NormalizeYaml(object? value) => value switch
    {
        IDictionary<object, object> dictionary => dictionary.ToDictionary(item => item.Key.ToString()!, item => NormalizeYaml(item.Value), StringComparer.Ordinal),
        IEnumerable<object> sequence when value is not string => sequence.Select(NormalizeYaml).ToArray(),
        _ => value
    };
    private static object? NormalizeJson(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().ToDictionary(property => property.Name, property => NormalizeJson(property.Value), StringComparer.Ordinal),
        JsonValueKind.Array => value.EnumerateArray().Select(NormalizeJson).ToArray(),
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number when value.TryGetInt64(out var integer) => integer,
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };
}

public static class FlowDraftTemplates
{
    private const string SqlAgent = "sql-expert";
    private const string DotNetAgent = "dotnet-expert";

    public static FlowGraphDefinition Create(string template) => template.ToLowerInvariant() switch
    {
        "empty" or "emptyflow" => Empty(),
        "sequential" or "sequentialprocessing" => Sequential(),
        "conditional" or "conditionalflow" => Conditional(),
        _ => AgentRouting()
    };

    public static FlowGraphDefinition CreateTransformation(FlowTransformationTemplate template)
    {
        foreach (var schema in new[] { template.InputSchema, template.OutputSchema })
        {
            if (schema.ValueKind != JsonValueKind.Object || schema.GetRawText().Length > Agentstration.Schemas.DataContracts.MaximumSchemaCharacters)
                throw new FlowValidationException("flow_transformation_contract_invalid", "The transformation requires bounded input and output value schemas.");
            try { _ = Agentstration.Schemas.DataContracts.Declared(schema, "transformation-draft"); }
            catch (Agentstration.Schemas.DataContractException error)
            {
                throw new FlowValidationException("flow_transformation_contract_invalid", "The transformation requires bounded input and output value schemas.")
                { ContractFailure = error.Failure };
            }
        }
        var input = template.InputSchema.Clone();
        return new()
        {
            ContentTransformation = true,
            EntryStep = "input",
            InputSchema = input,
            OutputSchema = template.OutputSchema.Clone(),
            Steps =
            [
                new InputFlowStepDefinition { Name = "input", Schema = input },
                new TransformFlowStepDefinition { Name = "transform", Mapping = JsonSerializer.SerializeToElement("${input}"), Schema = template.OutputSchema.Clone() },
                new OutputFlowStepDefinition { Name = "completed", Outcome = FlowOutputOutcome.Success, Schema = template.OutputSchema.Clone(), OutputMapping = JsonSerializer.SerializeToElement("${transition.output}") },
                new OutputFlowStepDefinition { Name = "error", Outcome = FlowOutputOutcome.Error }
            ],
            Transitions = [new("input-transform", "input", "completed", "transform"), new("transform-output", "transform", "completed", "completed")],
            Designer = new() { NodePositions = Positions("input", "transform", "completed", "error") }
        };
    }

    private static FlowGraphDefinition AgentRouting()
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { prompt = new { type = "string" } }, required = new[] { "prompt" } });
        return new FlowGraphDefinition
        {
            EntryStep = "input",
            InputSchema = schema,
            Steps =
            [
                new InputFlowStepDefinition { Name = "input", DisplayName = "Input", Schema = schema },
                new RouterFlowStepDefinition { Name = "route-request", DisplayName = "Route request", Candidates = [new("sql", new(SqlAgent), "SQL questions", ["query", "database"]), new("dotnet", new(DotNetAgent), ".NET questions", ["C#", "ASP.NET"])], Fallback = new(DotNetAgent) },
                new AgentFlowStepDefinition { Name = "execute-agent", DisplayName = "Selected Agent", Agent = new("${steps.route-request.output.selectedAgent}"), InputMapping = JsonSerializer.SerializeToElement(new { prompt = "${input.prompt}" }) },
                new OutputFlowStepDefinition { Name = "completed", DisplayName = "Completed", Outcome = FlowOutputOutcome.Success, OutputMapping = JsonSerializer.SerializeToElement(new { result = "${steps.execute-agent.output}" }) },
                new OutputFlowStepDefinition { Name = "error", DisplayName = "Error", Outcome = FlowOutputOutcome.Error }
            ],
            Transitions =
            [
                new("input-completed", "input", "completed", "route-request"),
                new("router-selected", "route-request", "selected", "execute-agent"),
                new("router-failed", "route-request", "failed", "error"),
                new("agent-success", "execute-agent", "success", "completed"),
                new("agent-error", "execute-agent", "error", "error")
            ],
            Designer = new FlowDesignerMetadata { NodePositions = Positions("input", "route-request", "execute-agent", "completed", "error") }
        };
    }

    private static FlowGraphDefinition Empty() => new() { EntryStep = "input", Steps = [new InputFlowStepDefinition { Name = "input", DisplayName = "Input" }, new OutputFlowStepDefinition { Name = "completed", DisplayName = "Completed", Outcome = FlowOutputOutcome.Success, OutputMapping = JsonSerializer.SerializeToElement("${transition.output}") }, new OutputFlowStepDefinition { Name = "error", DisplayName = "Error", Outcome = FlowOutputOutcome.Error }], Transitions = [new("input-completed", "input", "completed", "completed")], Designer = new() { NodePositions = Positions("input", "completed", "error") } };
    private static FlowGraphDefinition Sequential() => Empty();
    private static FlowGraphDefinition Conditional() => AgentRouting();
    private static IReadOnlyDictionary<string, FlowNodePosition> Positions(params string[] names) => names.Select((name, index) => new KeyValuePair<string, FlowNodePosition>(name, new(index < names.Length - 1 ? index * 210 : 630, index == names.Length - 1 ? 190 : 40))).ToDictionary();
}
