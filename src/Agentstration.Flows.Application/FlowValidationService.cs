using System.Text.Json;
using System.Text.RegularExpressions;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Flows.Application;

using Agentstration.Resources;

public sealed record FlowValidationContext(
    bool ResolveResources = true,
    WorkspaceId? WorkspaceId = null,
    FlowId? OwnerFlowId = null)
{
    public ResourceScopeRef? OwnerScopeRef { get; init; }
}

public sealed record ResolvedFlowCall(
    FlowId FlowId,
    string Version,
    JsonElement? InputSchema,
    JsonElement? OutputSchema,
    IReadOnlyList<FlowOutputDefinition>? Outputs = null)
{
    public string? OutputMediaType { get; init; }
    public ResourceScopeRef? ScopeRef { get; init; }
}

public sealed record ResolvedFlowTool(
    string ResourceId,
    ResourceNamespace Namespace,
    JsonElement InputSchema,
    JsonElement? OutputSchema,
    bool Enabled,
    bool Available,
    bool RequiresApproval);
public sealed record ResolvedFlowToolRoute(
    FlowToolReference Tool,
    string ToolSetName,
    ResourceNamespace ToolSetNamespace,
    string ToolSetVersion,
    string Capability,
    string Route,
    ResourceScopeRef ToolScopeRef,
    Guid ToolUid,
    long ToolGeneration,
    string ProviderName,
    ResourceNamespace ProviderNamespace,
    ResourceScopeRef ProviderScopeRef,
    Guid ProviderUid,
    long ProviderGeneration,
    JsonElement InputSchema,
    JsonElement? OutputSchema,
    bool RequiresApproval);

public interface IFlowDefinitionValidator
{
    ValueTask<FlowValidationResult> ValidateAsync(FlowGraphDefinition definition, FlowValidationContext context, CancellationToken cancellationToken);
}

public interface IFlowResourceReferenceResolver
{
    Task<bool> ExistsAsync(string resourceId, ResourceNamespace? @namespace, CancellationToken cancellationToken);
    Task<bool> ExistsExactAsync(ResourceScopeRef scopeRef, string resourceId, ResourceNamespace? @namespace,
        CancellationToken cancellationToken) => ExistsAsync(resourceId, @namespace, cancellationToken);
    Task<ResolvedFlowCall?> ResolveFlowAsync(
        ResourceScopeRef ownerScopeRef,
        ResourceNamespace ownerNamespace,
        FlowCallReference reference,
        CancellationToken cancellationToken) => ownerScopeRef.Kind == ResourceScopeKind.Workspace
            ? ResolveFlowAsync(new WorkspaceId(ownerScopeRef.TargetId!.Value), ownerNamespace, reference, cancellationToken)
            : Task.FromResult<ResolvedFlowCall?>(null);

    Task<ResolvedFlowCall?> ResolveFlowAsync(
        WorkspaceId workspaceId,
        ResourceNamespace ownerNamespace,
        FlowCallReference reference,
        CancellationToken cancellationToken) => Task.FromResult<ResolvedFlowCall?>(null);

    Task<bool> CreatesFlowCycleAsync(
        WorkspaceId workspaceId,
        FlowId ownerFlowId,
        ResolvedFlowCall target,
        CancellationToken cancellationToken) => Task.FromResult(false);

    Task<ResolvedFlowTool?> ResolveToolAsync(
        ResourceScopeRef ownerScopeRef,
        ResourceNamespace ownerNamespace,
        FlowToolReference reference,
        CancellationToken cancellationToken) => ownerScopeRef.Kind == ResourceScopeKind.Workspace
            ? ResolveToolAsync(new WorkspaceId(ownerScopeRef.TargetId!.Value), ownerNamespace, reference, cancellationToken)
            : Task.FromResult<ResolvedFlowTool?>(null);

    Task<ResolvedFlowTool?> ResolveToolAsync(
        WorkspaceId workspaceId,
        ResourceNamespace ownerNamespace,
        FlowToolReference reference,
        CancellationToken cancellationToken) => Task.FromResult<ResolvedFlowTool?>(null);

    Task<ResolvedFlowToolRoute?> ResolveToolRouteAsync(
        ResourceScopeRef ownerScopeRef,
        ResourceNamespace ownerNamespace,
        ToolRouteFlowStepDefinition step,
        CancellationToken cancellationToken) => ownerScopeRef.Kind == ResourceScopeKind.Workspace
            ? ResolveToolRouteAsync(new WorkspaceId(ownerScopeRef.TargetId!.Value), ownerNamespace, step, cancellationToken)
            : Task.FromResult<ResolvedFlowToolRoute?>(null);

    Task<ResolvedFlowToolRoute?> ResolveToolRouteAsync(
        WorkspaceId workspaceId,
        ResourceNamespace ownerNamespace,
        ToolRouteFlowStepDefinition step,
        CancellationToken cancellationToken) => Task.FromResult<ResolvedFlowToolRoute?>(null);
}

public sealed partial class FlowGraphValidator(IFlowResourceReferenceResolver resources, FlowCollectionSourceCatalog? collections = null,
    IFlowAgentReferenceResolver? constraintAgents = null) : IFlowDefinitionValidator
{
    public const int MaximumRepeatIterations = 1000;
    public const long MaximumStepArtifactBytes = 64 * 1024 * 1024;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();

    public async ValueTask<FlowValidationResult> ValidateAsync(FlowGraphDefinition definition, FlowValidationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var issues = new List<FlowValidationIssue>();
        ValidateSchemaContract(definition.InputSchema, definition.InputSchemaBinding,
            "inputSchema", null, issues);
        ValidateSchemaContract(definition.OutputSchema, definition.OutputSchemaBinding,
            "outputSchema", null, issues);
        foreach (var duplicate in definition.Steps.OfType<FlowCompositionPointStepDefinition>().GroupBy(point => point.Point, StringComparer.Ordinal).Where(group => group.Count() > 1))
            issues.Add(Error("flow_composition_point_duplicate", "Composition point names must be unique within a Flow.", duplicate.First().Name));
        var steps = new Dictionary<string, FlowStepDefinition>(StringComparer.Ordinal);
        var toolInputs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var step in definition.Steps)
        {
            if (!NamePattern().IsMatch(step.Name)) issues.Add(Error("step_name_invalid", "Step names must contain letters, digits, '-' or '_'.", step.Name, property: "name"));
            if (!steps.TryAdd(step.Name, step)) issues.Add(Error("step_name_duplicate", $"Step '{step.Name}' is duplicated.", step.Name));
            await ValidateStepAsync(step, definition.Transitions, context, toolInputs, issues, cancellationToken);
            if (step is AgentFlowStepDefinition { Constraints.Count: > 0 } agent)
                await ValidateAgentConstraintsAsync(agent, context, issues, cancellationToken);
            if (context.ResolveResources && context.OwnerScopeRef is { } owner && context.OwnerFlowId is { } flow
                && collections is not null && step is ForeachFlowStepDefinition iteration
                && await collections.ValidateAsync(iteration, owner, flow.Namespace, cancellationToken) is { } issue)
                issues.Add(issue);
            if (step is AgentFlowStepDefinition or ToolFlowStepDefinition or ToolRouteFlowStepDefinition or ForeachArtifactsFlowStepDefinition
                && !definition.Transitions.Any(transition => transition.FromStep == step.Name && transition.Event == "error"))
                issues.Add(Error(
                    "error_transition_required",
                    $"Step '{step.Name}' requires a transition for its 'error' output.",
                    step.Name,
                    property: "transitions"));
        }

        await ValidateToolHandoffsAsync(definition, toolInputs, context, issues, cancellationToken);

        var expressionParser = new FlowExpressionParser();
        foreach (var output in definition.Steps.OfType<OutputFlowStepDefinition>())
            if (output.OutputMapping is { } mapping)
                foreach (var text in EnumerateStrings(mapping))
                    if (expressionParser.Parse(text).Expression is { } expression
                        && expressionParser.Validate(expression, new(steps.Keys.ToArray())) is { IsValid: false } validation)
                        issues.Add(Error("expression_step_unavailable", validation.Error!, output.Name, property: "outputMapping"));

        if (!steps.ContainsKey(definition.EntryStep)) issues.Add(Error("entry_step_unknown", "The entry step does not exist.", property: "entryStep"));
        if (definition.Steps.Count(step => step is InputFlowStepDefinition) != 1) issues.Add(Error("input_step_required", "A Flow requires exactly one Input step."));
        if (!definition.Steps.Any(step => step is OutputFlowStepDefinition)) issues.Add(Error("terminal_step_required", "A Flow requires at least one named output."));

        var transitionIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var transition in definition.Transitions)
        {
            if (!transitionIds.Add(transition.Id)) issues.Add(Error("transition_id_duplicate", $"Transition '{transition.Id}' is duplicated.", transitionId: transition.Id));
            if (!steps.ContainsKey(transition.FromStep)) issues.Add(Error("transition_source_unknown", $"Transition source '{transition.FromStep}' does not exist.", transitionId: transition.Id));
            if (!steps.TryGetValue(transition.ToStep, out var target))
                issues.Add(Error("transition_target_unknown", $"Transition target '{transition.ToStep}' does not exist.", transitionId: transition.Id));
            else if (transition.TargetInput is { } targetInput)
            {
                if (!FlowProcessGraph.SupportsTargetInput(target, targetInput))
                    issues.Add(Error("transition_target_input_unknown", $"Step '{target.Name}' does not expose input '{targetInput}'.", target.Name, transition.Id, "targetInput"));
                else if (FlowProcessGraph.IsInRegion(definition, target, transition.FromStep) != (targetInput == FlowProcessGraph.ProcessResultInput))
                    issues.Add(Error("transition_target_input_region_invalid", "Use the result input for returns from the owning process region and the input port for activation from outside that region.", target.Name, transition.Id, "targetInput"));
            }
            if (steps.GetValueOrDefault(transition.FromStep) is { } source
                && source is not FlowCallStepDefinition
                && source is not RepeatFlowStepDefinition
                && !source.OutputEvents().Contains(transition.Event, StringComparer.Ordinal))
                issues.Add(Error("transition_event_invalid", $"Step '{source.Name}' does not emit event '{transition.Event}'.", source.Name, transition.Id, "event"));
            if (!string.IsNullOrWhiteSpace(transition.Condition)) ValidateExpression(transition.Condition, issues, transition.FromStep, transition.Id, "condition");
        }

        if (steps.ContainsKey(definition.EntryStep))
        {
            var reachable = Reachable(definition.EntryStep, definition.Transitions);
            foreach (var step in steps.Keys.Where(name => !reachable.Contains(name)))
                issues.Add(new FlowValidationIssue("step_unreachable", FlowValidationSeverity.Warning, $"Step '{step}' is unreachable.", step));
            var executionTransitions = FlowProcessGraph.ExecutionTransitions(definition);
            foreach (var processing in definition.Steps.Where(step => step.Region() is not null))
            {
                try
                {
                    var region = FlowProcessGraph.Extract(definition, processing);
                    if (HasCycle(region.EntryStep, FlowProcessGraph.ExecutionTransitions(region)))
                        issues.Add(Error("artifact_processing_cycle", "Artifact processing must be acyclic.", processing.Name));
                }
                catch (InvalidOperationException exception)
                { issues.Add(Error("artifact_processing_connections_invalid", exception.Message, processing.Name)); }
            }
            if (HasCycle(definition.EntryStep, executionTransitions)) issues.Add(Error("flow_cycle_not_supported", "Cycles are not supported in this execution increment."));
        }

        foreach (var terminal in definition.Steps.OfType<OutputFlowStepDefinition>())
            if (definition.Transitions.Any(transition => transition.FromStep == terminal.Name)) issues.Add(Error("terminal_has_transition", $"Terminal step '{terminal.Name}' cannot have outgoing transitions.", terminal.Name));

        foreach (var output in definition.Steps.OfType<OutputFlowStepDefinition>())
        {
            _ = definition.ResolveOutputSchema(output, out var ambiguous);
            if (ambiguous)
                issues.Add(Error("flow_output_schema_ambiguous", $"Schema inference for named output '{output.Name}' is ambiguous. Declare its schema explicitly.", output.Name, property: "schema"));
        }

        return new FlowValidationResult(issues);
    }

    private async Task ValidateAgentConstraintsAsync(AgentFlowStepDefinition agent, FlowValidationContext context,
        List<FlowValidationIssue> issues, CancellationToken ct)
    {
        if (!agent.AreValid())
        {
            issues.Add(Error("agent_constraint_invalid", "Agent constraints require unique IDs, supported rules and a bounded correction budget.", agent.Name, property: "constraints"));
            return;
        }

        var toolRules = agent.Constraints!.OfType<FlowToolCallsConstraint>().ToArray();
        if (toolRules.Length == 0 || !context.ResolveResources || constraintAgents is null || context.OwnerScopeRef is not { } owner || context.OwnerFlowId is not { } flow)
            return;
        try
        {
            var eligible = await constraintAgents.GetConstraintToolsAsync(owner, flow.Namespace, agent.Agent, ct);
            if (toolRules.Any(rule => rule.ResolveExposure(eligible) is null))
                issues.Add(Error("agent_constraint_tool_unavailable", "Select an eligible Tool of the Agent revision.", agent.Name, property: "constraints"));
        }
        catch (FlowValidationException error)
        {
            issues.Add(Error("agent_constraint_tool_unavailable", error.Message, agent.Name, property: "constraints"));
        }
    }

    private async Task ValidateStepAsync(
        FlowStepDefinition step,
        IReadOnlyList<FlowTransitionDefinition> transitions,
        FlowValidationContext context,
        Dictionary<string, JsonElement> toolInputs,
        List<FlowValidationIssue> issues,
        CancellationToken token)
    {
        await ValidateArtifactOutputAsync(step, transitions, context, issues, token);
        if (step is ForeachFlowStepDefinition { Partition: { } process }
            && (process.MaximumUnits is < 1 or > 128 || process.MaximumConcurrency is < 1 or > 16
                || process.UnitSize is < 1 or > 65536 || !Enum.IsDefined(process.Partition)))
            issues.Add(Error("process_limits_invalid", "Process partition limits are outside their supported bounds.", step.Name, property: "processing"));
        switch (step)
        {
            case InputFlowStepDefinition input:
                ValidateSchemaContract(input.Schema, input.SchemaBinding, "schema", input.Name, issues);
                break;
            case AgentFlowStepDefinition agent:
                await ValidateResourceAsync(agent.Agent, step.Name, "agent.resourceId", context, issues, token);
                ValidateJsonExpressions(agent.InputMapping, issues, step.Name, "inputMapping");
                if (agent.RequiredToolCalls is { Count: > 0 }
                    && (agent.Agent.AuthorizedToolIds is not null || agent.Agent.ResourceId.StartsWith("${", StringComparison.Ordinal)))
                {
                    try { FlowService.ValidateToolCallRequirements(agent); }
                    catch (FlowValidationException exception)
                    { issues.Add(Error(exception.Code, exception.Message, step.Name, property: "requiredToolCalls")); }
                }
                break;
            case RouterFlowStepDefinition router:
                if (router.Candidates.Count == 0) issues.Add(Error("router_candidates_required", "A Router requires at least one candidate.", step.Name));
                if (router.Fallback is null) issues.Add(new FlowValidationIssue("router_fallback_recommended", FlowValidationSeverity.Warning, "Configure an explicit Router fallback.", step.Name));
                var routes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var candidate in router.Candidates)
                {
                    if (!NamePattern().IsMatch(candidate.Route)) issues.Add(Error("router_route_invalid", "Route keys must contain letters, digits, '-' or '_'.", step.Name, property: "candidates.route"));
                    if (!routes.Add(candidate.Route)) issues.Add(Error("router_route_duplicate", $"Route '{candidate.Route}' is duplicated.", step.Name));
                    await ValidateResourceAsync(candidate.Agent, step.Name, "candidates.agent.resourceId", context, issues, token);
                }
                if (router.Fallback is not null) await ValidateResourceAsync(router.Fallback, step.Name, "fallback.resourceId", context, issues, token);
                break;
            case ConditionFlowStepDefinition condition:
                if (condition.Mode.Equals("Advanced", StringComparison.OrdinalIgnoreCase)) ValidateExpression(condition.Expression, issues, step.Name, property: "expression");
                else if (string.IsNullOrWhiteSpace(condition.Left)) issues.Add(Error("condition_left_required", "A simple Condition requires a left value.", step.Name, property: "left"));
                else if (condition.Left.StartsWith("${", StringComparison.Ordinal)) ValidateExpression(condition.Left, issues, step.Name, property: "left");
                break;
            case TransformFlowStepDefinition transform:
                if (transform.Mode.Equals("Expression", StringComparison.OrdinalIgnoreCase)) ValidateExpression(transform.Expression, issues, step.Name, property: "expression");
                else ValidateJsonExpressions(transform.Mapping, issues, step.Name, "mapping");
                if (!ValidContractSchema(transform.Schema))
                    issues.Add(Error("flow_transform_schema_invalid", "The transformed output has an invalid or unsupported schema.", step.Name, property: "schema"));
                ValidateSchemaContract(transform.Schema, transform.SchemaBinding, "schema", transform.Name, issues);
                break;
            case ForeachArtifactsFlowStepDefinition processing:
                if (processing.MaximumOutputArtifacts is < 1 or > 100 || processing.MaximumConcurrency is < 1 or > 16 || processing.MaximumArtifacts is < 1 or > 128 || processing.MaximumContentBytes < 1
                    || processing.MaximumOutputBytes < 1 || !Enum.IsDefined(processing.Mode))
                    issues.Add(Error("artifact_processing_limits_invalid", "Artifact processing limits are outside their supported bounds.", step.Name));
                if (processing.OutputContract is { } outputContract)
                {
                    try { Agentstration.Schemas.DataContracts.ValidateDefinition(outputContract, "artifact-output"); }
                    catch (Agentstration.Schemas.DataContractException exception) { issues.Add(Error(exception.Code, exception.Message, step.Name, property: "outputContract")); }
                }
                ValidateJsonExpressions(processing.ArtifactsMapping, issues, step.Name, "artifactsMapping");
                ValidateJsonExpressions(processing.ProcessingInputMapping, issues, step.Name, "processingInputMapping");
                ValidateJsonExpressions(processing.ResultMapping, issues, step.Name, "resultMapping");
                if (processing.OutputFileName is { } outputName && (string.IsNullOrWhiteSpace(outputName)
                    || outputName.Length > 255 || outputName.Contains('/') || outputName.Contains('\\')))
                    issues.Add(Error("artifact_processing_file_name_invalid", "Output requires a simple file name.", step.Name));
                if (processing.OutputMediaType is { } media && (media.Length > 255 || !media.Contains('/')))
                    issues.Add(Error("artifact_processing_media_type_invalid", "Output requires a valid media type.", step.Name));
                break;
            case ForeachFlowStepDefinition iteration:
                if (iteration.MaximumItems is < 1 or > 128 || iteration.MaximumConcurrency is < 1 or > 16)
                    issues.Add(Error("foreach_limits_invalid", "Foreach requires bounded item count and concurrency.", step.Name));
                ValidateJsonExpressions(iteration.ItemsMapping, issues, step.Name, "itemsMapping");
                if (iteration.Source is { } source)
                {
                    if (!source.IsValid() || iteration.ItemsMapping is not null || iteration.Partition is not null)
                        issues.Add(Error("foreach_source_invalid", "Declare a bounded collection source with no item mapping or partition.", step.Name, property: "source"));
                    ValidateJsonExpressions(source.Arguments, issues, step.Name, "source.arguments");
                }
                if (!ValidContractSchema(iteration.ItemSchema) || !ValidContractSchema(iteration.ResultSchema))
                    issues.Add(Error("foreach_contract_invalid", "Foreach requires supported item and result contracts.", step.Name));
                break;
            case FlowCompositionPointStepDefinition point:
                if (string.IsNullOrWhiteSpace(point.Point) || point.Point.Length > 128
                    || !FlowCompositionSchema.IsSupported(point.InputSchema) || !FlowCompositionSchema.IsSupported(point.OutputSchema))
                    issues.Add(Error("flow_composition_point_invalid", "A composition point requires a bounded name and typed input/output contracts.", step.Name));
                ValidateJsonExpressions(point.InputMapping, issues, point.Name, "inputMapping");
                if (point.AllowEmpty && !FlowCompositionSchema.IsAssignable(point.InputSchema, point.OutputSchema))
                    issues.Add(Error("flow_composition_identity_invalid", "An empty composition must preserve its declared output contract.", point.Name));
                break;
            case FlowCallStepDefinition flowCall:
                await ValidateFlowCallAsync(flowCall, transitions, context, issues, token);
                break;
            case RepeatFlowStepDefinition repeat:
                if (repeat.MaximumIterations is < 1 or > MaximumRepeatIterations)
                    issues.Add(Error("flow_repeat_iterations_invalid", $"Repeat maximumIterations must be between 1 and {MaximumRepeatIterations}.", step.Name, property: "maximumIterations"));
                ValidateExpression(repeat.Until, issues, step.Name, property: "until");
                ValidateJsonExpressions(repeat.NextInputMapping, issues, step.Name, "nextInputMapping");
                await ValidateFlowCallAsync(new FlowCallStepDefinition
                {
                    Name = repeat.Name,
                    DisplayName = repeat.DisplayName,
                    Description = repeat.Description,
                    Flow = repeat.Flow,
                    InputMapping = repeat.InputMapping
                }, transitions, context, issues, token);
                await ValidateRepeatNextInputAsync(repeat, context, issues, token);
                break;
            case ToolFlowStepDefinition tool:
                if (await ValidateToolAsync(tool, context, issues, token) is { } schema)
                    toolInputs[tool.Name] = schema;
                break;
            case ToolRouteFlowStepDefinition route:
                await ValidateToolRouteAsync(route, context, issues, token);
                break;
            case OutputFlowStepDefinition output:
                ValidateJsonExpressions(output.OutputMapping, issues, step.Name, "outputMapping");
                ValidateJsonExpressions(output.DetailsExpression is null ? null : JsonSerializer.SerializeToElement(output.DetailsExpression), issues, step.Name, "detailsExpression");
                if (!ValidContractSchema(output.Schema))
                    issues.Add(Error("flow_output_schema_invalid", "The named output has an invalid or unsupported schema.", step.Name, property: "schema"));
                ValidateSchemaContract(output.Schema, output.SchemaBinding, "schema", output.Name, issues);
                if (output.Outcome == FlowOutputOutcome.Error && output.Code is not null && string.IsNullOrWhiteSpace(output.Code))
                    issues.Add(Error("flow_output_error_code_invalid", "An error output code cannot be empty.", step.Name, property: "code"));
                if (output.Outcome == FlowOutputOutcome.Error && output.Message is not null && string.IsNullOrWhiteSpace(output.Message))
                    issues.Add(Error("flow_output_error_message_invalid", "An error output message cannot be empty.", step.Name, property: "message"));
                break;
        }
    }

    private async Task ValidateArtifactOutputAsync(
        FlowStepDefinition step,
        IReadOnlyList<FlowTransitionDefinition> transitions,
        FlowValidationContext context,
        List<FlowValidationIssue> issues,
        CancellationToken token)
    {
        var artifact = step.ArtifactOutput;
        if (artifact is null) return;
        if (step is not (AgentFlowStepDefinition or ToolFlowStepDefinition or ToolRouteFlowStepDefinition
            or FlowCallStepDefinition or RepeatFlowStepDefinition or OutputFlowStepDefinition))
        {
            issues.Add(Error("step_artifact_output_unsupported",
                $"Step type '{step.Type()}' cannot save its result as an Artifact.", step.Name, property: "artifactOutput"));
            return;
        }

        if (artifact.FileName is { } fileName)
        {
            if (fileName.StartsWith("${", StringComparison.Ordinal))
                ValidateExpression(fileName, issues, step.Name, "artifactOutput.fileName");
            else if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 255
                || fileName.Contains('/') || fileName.Contains('\\'))
                issues.Add(Error("step_artifact_file_name_invalid",
                    "Artifact output fileName must be a simple file name of at most 255 characters.",
                    step.Name, property: "artifactOutput.fileName"));
        }
        if (!string.IsNullOrWhiteSpace(artifact.MediaType)
            && artifact.MediaType.StartsWith("${", StringComparison.Ordinal))
            ValidateExpression(artifact.MediaType, issues, step.Name, "artifactOutput.mediaType");
        else if (string.IsNullOrWhiteSpace(artifact.MediaType)
            || artifact.MediaType.Length > 255
            || !artifact.MediaType.Contains('/', StringComparison.Ordinal))
            issues.Add(Error("step_artifact_media_type_invalid",
                "Artifact output mediaType must be a valid non-empty media type.",
                step.Name, property: "artifactOutput.mediaType"));
        if (artifact.MaximumBytes is <= 0 or > MaximumStepArtifactBytes)
            issues.Add(Error("step_artifact_maximum_bytes_invalid",
                $"Artifact output maximumBytes must be between 1 and {MaximumStepArtifactBytes}.",
                step.Name, property: "artifactOutput.maximumBytes"));
        if (artifact.StagingBinding is { } binding
            && (string.IsNullOrWhiteSpace(binding.Name) || binding.Name.Contains('/', StringComparison.Ordinal)))
            issues.Add(Error("step_artifact_staging_binding_invalid",
                "Artifact output stagingBinding must use a logical binding name.",
                step.Name, property: "artifactOutput.stagingBinding"));
        ValidateJsonExpressions(artifact.ContentMapping, issues, step.Name, "artifactOutput.contentMapping");
        if (artifact.StorageFlow is { } storageFlow)
        {
            await ValidateFlowCallAsync(new FlowCallStepDefinition
            {
                Name = step.Name,
                Flow = storageFlow,
                InputMapping = JsonSerializer.SerializeToElement(new
                {
                    stagedArtifactId = "staged-artifact",
                    producerFlowRunId = "flow-run",
                    producerFlowStepId = step.Name
                })
            }, transitions, context, issues, token);
        }
    }

    private async Task ValidateToolRouteAsync(
        ToolRouteFlowStepDefinition step,
        FlowValidationContext context,
        List<FlowValidationIssue> issues,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(step.ToolSet.ResourceId)
            || string.IsNullOrWhiteSpace(step.ToolSet.Version)
            || string.IsNullOrWhiteSpace(step.Capability))
        {
            issues.Add(Error("tool_route_reference_invalid", "ToolRoute requires a ToolSet, exact version, and capability.", step.Name, property: "toolSet"));
            return;
        }
        ValidateJsonExpressions(step.ArgumentsMapping, issues, step.Name, "argumentsMapping");
        if (!context.ResolveResources || context.WorkspaceId is null || context.OwnerFlowId is null) return;
        var resolved = await resources.ResolveToolRouteAsync(context.WorkspaceId.Value,
            context.OwnerFlowId.Value.Namespace, step, token);
        if (resolved is null)
        {
            issues.Add(Error("tool_route_not_found", "The ToolSet route could not be resolved deterministically.", step.Name, property: "toolSet"));
            return;
        }
        ValidateMappingAgainstSchema(step.Name, "argumentsMapping", step.ArgumentsMapping,
            resolved.InputSchema, "tool_route_argument", issues);
    }

    private async Task<JsonElement?> ValidateToolAsync(
        ToolFlowStepDefinition step,
        FlowValidationContext context,
        List<FlowValidationIssue> issues,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(step.Tool.ResourceId) || step.Tool.ResourceId.Contains('/', StringComparison.Ordinal))
        {
            issues.Add(Error("tool_reference_invalid", "Tool references must use a logical Tool name.", step.Name, property: "tool.resourceId"));
            return null;
        }

        ValidateJsonExpressions(step.ArgumentsMapping, issues, step.Name, "argumentsMapping");
        if (step.UpstreamAgentInstructionsOverride?.Length > FlowDataContracts.MaximumUpstreamAgentInstructionsLength)
            issues.Add(Error("flow_tool_upstream_instructions_too_long", "Upstream Agent instructions exceed the maximum length.",
                step.Name, property: "upstreamAgentInstructionsOverride"));
        if (!context.ResolveResources || context.WorkspaceId is null || context.OwnerFlowId is null) return step.Tool.InputSchema;

        var target = await resources.ResolveToolAsync(context.WorkspaceId.Value, context.OwnerFlowId.Value.Namespace, step.Tool, token);
        if (target is null)
        {
            issues.Add(Error("tool_resource_not_found", $"Tool '{step.Tool.ResourceId}' was not found.", step.Name, property: "tool"));
            return null;
        }
        if (!target.Enabled)
            issues.Add(Error("tool_disabled", $"Tool '{step.Tool.ResourceId}' is disabled.", step.Name, property: "tool"));
        if (!target.Available)
            issues.Add(Error("tool_unavailable", $"Tool '{step.Tool.ResourceId}' is unavailable from its provider.", step.Name, property: "tool"));
        if (!ValidContractSchema(target.InputSchema))
        {
            issues.Add(Error("tool_input_schema_invalid", "The selected Tool has an invalid or unsupported input schema.", step.Name, property: "tool.inputSchema"));
            return null;
        }
        if (step.ArgumentsMapping is not null || FlowDataContracts.ToolHandoffTarget(step, string.Empty, target.InputSchema) is null)
            ValidateMappingAgainstSchema(step.Name, "argumentsMapping", step.ArgumentsMapping, target.InputSchema, "tool_argument", issues,
                allowCompleteObjectReference: true);
        return target.InputSchema;
    }

    private async Task ValidateToolHandoffsAsync(FlowGraphDefinition graph, IReadOnlyDictionary<string, JsonElement> toolInputs,
        FlowValidationContext context, List<FlowValidationIssue> issues, CancellationToken token)
    {
        if (toolInputs.Count == 0) return;
        foreach (var agent in graph.Steps.OfType<AgentFlowStepDefinition>())
        {
            if (FlowDataContracts.UnconditionalSuccessTarget(graph, agent.Name) is not ToolFlowStepDefinition tool
                || !toolInputs.TryGetValue(tool.Name, out var schema)
                || FlowDataContracts.ToolHandoffTarget(tool, agent.Name, schema) is not { } input) continue;

            if (FlowDataContracts.HandoffAgent(graph, agent) is not { } reference) continue;
            var output = reference.OutputSchema ?? reference.OutputContract?.Schema;
            if (context.ResolveResources && constraintAgents is not null && context.OwnerScopeRef is { } owner
                && context.OwnerFlowId is { } flow
                && !issues.Any(issue => issue.StepId == agent.Name && issue.PropertyPath == "agent.resourceId"))
            {
                try
                {
                    output = await constraintAgents.PreviewOutputSchemaAsync(owner, flow.Namespace, reference, token);
                }
                catch (FlowValidationException error)
                {
                    issues.Add(Error(error.Code, error.Message, agent.Name, property: "agent.resourceId"));
                    continue;
                }
            }
            if (ToolHandoffIssue(agent, tool, output, input) is { } issue) issues.Add(issue);
        }
    }

    internal static FlowValidationIssue? ToolHandoffIssue(AgentFlowStepDefinition agent, ToolFlowStepDefinition tool,
        JsonElement? output, JsonElement input) =>
        output is { } declared && FlowDataContracts.ToolHandoffIsIncompatible(tool, declared, input)
            ? Error("flow_agent_tool_contract_incompatible",
                $"The declared output contract for Agent step '{agent.Name}' does not guarantee the input contract for Tool step '{tool.Name}'.",
                agent.Name, property: agent.Agent.OutputContract is null ? "agent.outputSchema" : "agent.outputContract")
            : null;

    private async Task ValidateFlowCallAsync(
        FlowCallStepDefinition step,
        IReadOnlyList<FlowTransitionDefinition> transitions,
        FlowValidationContext context,
        List<FlowValidationIssue> issues,
        CancellationToken token)
    {
        var reference = step.Flow;
        if (string.IsNullOrWhiteSpace(reference.ResourceId) || reference.ResourceId.Contains('/', StringComparison.Ordinal))
        {
            issues.Add(Error("flow_reference_invalid", "Flow references must use a logical Flow name.", step.Name, property: "flow.resourceId"));
            return;
        }

        if (reference.VersionStrategy == FlowCallVersionStrategy.Exact && string.IsNullOrWhiteSpace(reference.Version))
            issues.Add(Error("flow_version_required", "An exact Flow reference requires a version.", step.Name, property: "flow.version"));
        if (reference.VersionStrategy == FlowCallVersionStrategy.Active && reference.Version is not null)
            issues.Add(Error("flow_active_version_must_be_implicit", "An active Flow reference cannot declare an exact version.", step.Name, property: "flow.version"));

        ValidateJsonExpressions(step.InputMapping, issues, step.Name, "inputMapping");
        if (!context.ResolveResources || context.WorkspaceId is null || context.OwnerFlowId is null) return;

        var target = await resources.ResolveFlowAsync(context.WorkspaceId.Value, context.OwnerFlowId.Value.Namespace, reference, token);
        if (target is null)
        {
            issues.Add(Error("flow_resource_not_found", $"Published Flow '{reference.ResourceId}' was not found for the selected version strategy.", step.Name, property: "flow"));
            return;
        }

        if (!ValidContractSchema(target.InputSchema))
            issues.Add(Error("flow_input_schema_invalid", "The selected Flow has an invalid or unsupported input schema.", step.Name, property: "flow.inputSchema"));
        if (!ValidContractSchema(target.OutputSchema))
            issues.Add(Error("flow_output_schema_invalid", "The selected Flow has an invalid or unsupported output schema.", step.Name, property: "flow.outputSchema"));
        foreach (var output in target.Outputs ?? [])
            if (!ValidContractSchema(output.Schema))
                issues.Add(Error("flow_output_schema_invalid", $"Named output '{output.Name}' has an invalid or unsupported schema.", step.Name, property: $"flow.outputs.{output.Name}.schema"));
        if (target.Outputs is { Count: > 0 })
        {
            var outputNames = target.Outputs.Select(output => output.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var transition in transitions.Where(transition => transition.FromStep == step.Name && !outputNames.Contains(transition.Event)))
                issues.Add(Error(
                    "transition_event_invalid",
                    $"Flow step '{step.Name}' does not expose named output '{transition.Event}'.",
                    step.Name,
                    transition.Id,
                    "event"));

            var errorOutputNames = target.Outputs
                .Where(output => output.Outcome == FlowOutputOutcome.Error)
                .Select(output => output.Name)
                .ToHashSet(StringComparer.Ordinal);
            if (errorOutputNames.Count > 0
                && !transitions.Any(transition => transition.FromStep == step.Name && errorOutputNames.Contains(transition.Event)))
                issues.Add(Error(
                    "error_transition_required",
                    $"Step '{step.Name}' requires a transition for one of its error outputs.",
                    step.Name,
                    property: "transitions"));
        }
        ValidateMappingAgainstSchema(step, target.InputSchema, issues);
        if (await resources.CreatesFlowCycleAsync(context.WorkspaceId.Value, context.OwnerFlowId.Value, target, token))
            issues.Add(Error("flow_dependency_cycle", $"Calling Flow '{target.FlowId}' would create a direct or indirect dependency cycle.", step.Name, property: "flow"));
    }

    private async Task ValidateRepeatNextInputAsync(
        RepeatFlowStepDefinition step,
        FlowValidationContext context,
        List<FlowValidationIssue> issues,
        CancellationToken token)
    {
        if (step.NextInputMapping is null
            || !context.ResolveResources
            || context.WorkspaceId is null
            || context.OwnerFlowId is null)
            return;

        var target = await resources.ResolveFlowAsync(
            context.WorkspaceId.Value,
            context.OwnerFlowId.Value.Namespace,
            step.Flow,
            token);
        if (target is null || !ValidContractSchema(target.InputSchema)) return;
        if (target.InputSchema is { } schema)
        {
            if (step.NextInputMapping is { ValueKind: JsonValueKind.String } mapping
                && FlowExpressionParser.TryParse(mapping.GetString()!, out var expression, out _)
                && IsCompleteObjectReference(expression.Body))
                return;
            ValidateMappingAgainstSchema(step.Name, "nextInputMapping", step.NextInputMapping, schema, "flow_next_input_mapping", issues);
        }
    }

    private static void ValidateMappingAgainstSchema(FlowCallStepDefinition step, JsonElement? schema, List<FlowValidationIssue> issues)
    {
        if (schema is not { ValueKind: JsonValueKind.Object } value) return;
        if (step.InputMapping is { ValueKind: JsonValueKind.String } mapping
            && FlowExpressionParser.TryParse(mapping.GetString()!, out var expression, out _)
            && IsCompleteObjectReference(expression.Body)) return;
        if (FlowInputValues.IsString(value))
        {
            if (step.InputMapping is { ValueKind: not (JsonValueKind.String or JsonValueKind.Object) })
                issues.Add(Error("flow_input_mapping_type_invalid", "A text input requires text or a serializable object.", step.Name, property: "inputMapping"));
            return;
        }
        if (step.InputMapping is { ValueKind: JsonValueKind.String } scalarMapping
            && FlowExpressionParser.TryParse(scalarMapping.GetString()!, out _, out _)) return;
        if (FlowInputValues.IsTypeOnly(value) && step.InputMapping is null) return;
        ValidateMappingAgainstSchema(step.Name, "inputMapping", step.InputMapping, value, "flow_input_mapping", issues);
    }

    private static bool IsCompleteObjectReference(string expression) =>
        string.Equals(expression, "input", StringComparison.Ordinal)
        || string.Equals(expression, "transition.output", StringComparison.Ordinal)
        || (expression.StartsWith("steps.", StringComparison.Ordinal)
            && expression.EndsWith(".output", StringComparison.Ordinal)
            && expression.Count(character => character == '.') == 2);

    private static void ValidateMappingAgainstSchema(
        string stepName,
        string propertyPath,
        JsonElement? candidate,
        JsonElement schema,
        string codePrefix,
        List<FlowValidationIssue> issues,
        bool allowCompleteObjectReference = false)
    {
        if (allowCompleteObjectReference
            && candidate is { ValueKind: JsonValueKind.String } expressionValue
            && FlowExpressionParser.TryParse(expressionValue.GetString()!, out var expression, out _)
            && IsCompleteObjectReference(expression.Body))
            return;
        if (candidate is not { ValueKind: JsonValueKind.Object } mapping)
        {
            issues.Add(Error($"{codePrefix}_object_required", "The selected resource requires an object mapping.", stepName, property: propertyPath));
            return;
        }

        var allowed = schema.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Object
            ? properties.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal)
            : [];
        foreach (var property in mapping.EnumerateObject().Where(property => !allowed.Contains(property.Name)))
            issues.Add(Error($"{codePrefix}_unknown", $"Mapping property '{property.Name}' is not declared by the selected resource.", stepName, property: $"{propertyPath}.{property.Name}"));

        if (!schema.TryGetProperty("required", out var required) || required.ValueKind != JsonValueKind.Array) return;
        var mapped = mapping.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var property in required.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).Where(property => !mapped.Contains(property)))
            issues.Add(Error($"{codePrefix}_required", $"Required property '{property}' is not mapped.", stepName, property: $"{propertyPath}.{property}"));
    }

    private static bool ValidContractSchema(JsonElement? schema)
    {
        try { _ = Agentstration.Schemas.DataContracts.Declared(schema, "flow-definition"); return true; }
        catch (Agentstration.Schemas.DataContractException) { return false; }
    }

    private static void ValidateSchemaContract(JsonElement? legacy, SchemaBinding? binding,
        string property, string? stepName, List<FlowValidationIssue> issues)
    {
        if (legacy is not null && binding is not null)
        {
            issues.Add(Error("schema_binding_ambiguous",
                "A Flow contract cannot declare both a legacy JSON schema and a Schema binding.",
                stepName, property: property));
            return;
        }
        if (binding is null) return;
        var forms = (binding.Inline is null ? 0 : 1) + (binding.Reference is null ? 0 : 1);
        if (forms != 1)
        {
            issues.Add(Error("schema_binding_invalid",
                "A Schema binding must contain exactly one inline definition or version reference.",
                stepName, property: property));
            return;
        }
        if (binding.Inline is { } inline
            && (string.IsNullOrWhiteSpace(inline.Format)
                || inline.Content.ValueKind == JsonValueKind.Undefined))
            issues.Add(Error("schema_binding_inline_invalid",
                "An inline Schema binding requires a format and content.", stepName, property: property));
        if (binding.Reference is { } reference
            && (string.IsNullOrWhiteSpace(reference.Name) || string.IsNullOrWhiteSpace(reference.Version)))
            issues.Add(Error("schema_binding_reference_invalid",
                "A Schema reference requires a name and an exact published version.",
                stepName, property: property));
    }

    private async Task ValidateResourceAsync(FlowResourceReference reference, string step, string property,
        FlowValidationContext context, List<FlowValidationIssue> issues, CancellationToken token)
    {
        var resourceId = reference.ResourceId;
        if (resourceId.StartsWith("${", StringComparison.Ordinal))
        {
            ValidateExpression(resourceId, issues, step, property: property);
            return;
        }
        if (string.IsNullOrWhiteSpace(resourceId) || resourceId.Contains('/', StringComparison.Ordinal))
        {
            issues.Add(Error("agent_reference_invalid", "Agent references must use a logical Agent name.", step, property: property));
            return;
        }
        if (!context.ResolveResources) return;
        var exists = reference.ScopeRef is { } scopeRef
            ? await resources.ExistsExactAsync(scopeRef, resourceId, reference.Namespace, token)
            : await resources.ExistsAsync(resourceId, reference.Namespace, token);
        if (!exists) issues.Add(Error("agent_resource_not_found", $"Agent '{resourceId}' was not found.", step, property: property));
    }

    private static void ValidateJsonExpressions(JsonElement? value, List<FlowValidationIssue> issues, string step, string property)
    {
        if (value is null) return;
        foreach (var expression in EnumerateStrings(value.Value).Where(text => text.Contains("${", StringComparison.Ordinal))) ValidateExpression(expression, issues, step, property: property);
    }

    private static IEnumerable<string> EnumerateStrings(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) { yield return value.GetString()!; yield break; }
        if (value.ValueKind == JsonValueKind.Object) foreach (var property in value.EnumerateObject()) foreach (var text in EnumerateStrings(property.Value)) yield return text;
        if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) foreach (var text in EnumerateStrings(item)) yield return text;
    }

    private static void ValidateExpression(string? expression, List<FlowValidationIssue> issues, string? step = null, string? transitionId = null, string? property = null)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            issues.Add(Error("expression_invalid", "An expression is required.", step, transitionId, property));
            return;
        }
        if (!FlowExpressionParser.TryParse(expression, out _, out var error)) issues.Add(Error("expression_invalid", error!, step, transitionId, property));
    }

    private static HashSet<string> Reachable(string entry, IReadOnlyList<FlowTransitionDefinition> transitions)
    {
        var result = new HashSet<string>(StringComparer.Ordinal) { entry };
        var queue = new Queue<string>(); queue.Enqueue(entry);
        while (queue.TryDequeue(out var current)) foreach (var next in transitions.Where(item => item.FromStep == current).Select(item => item.ToStep)) if (result.Add(next)) queue.Enqueue(next);
        return result;
    }

    private static bool HasCycle(string entry, IReadOnlyList<FlowTransitionDefinition> transitions)
    {
        var visiting = new HashSet<string>(StringComparer.Ordinal); var visited = new HashSet<string>(StringComparer.Ordinal);
        bool Visit(string node)
        {
            if (!visiting.Add(node)) return true;
            if (visited.Contains(node)) { visiting.Remove(node); return false; }
            foreach (var next in transitions.Where(item => item.FromStep == node).Select(item => item.ToStep)) if (Visit(next)) return true;
            visiting.Remove(node); visited.Add(node); return false;
        }
        return Visit(entry);
    }

    private static FlowValidationIssue Error(string code, string message, string? step = null, string? transitionId = null, string? property = null) =>
        new(code, FlowValidationSeverity.Error, message, step, transitionId, property);
}

public sealed record ParsedExpression(string Source, string Body);
public sealed record ExpressionParseResult(ParsedExpression? Expression, string? Error) { public bool IsValid => Expression is not null; }
public sealed record ExpressionValidationResult(bool IsValid, string? Error = null);
public sealed record FlowExpressionContext(IReadOnlyCollection<string> StepNames);
public sealed record FlowExecutionContext(
    JsonElement Input,
    IReadOnlyDictionary<string, JsonElement?> StepOutputs,
    JsonElement? TransitionOutput = null,
    FlowExecutionMetadata? Execution = null,
    JsonElement? CurrentStepOutput = null);

public sealed record FlowExecutionMetadata(
    string FlowRunId,
    string RootFlowRunId,
    string? ParentFlowRunId,
    string StepName,
    string? CorrelationId,
    string? StepDisplayName = null);

public interface IExpressionParser { ExpressionParseResult Parse(string expression); }
public interface IExpressionValidator { ExpressionValidationResult Validate(ParsedExpression expression, FlowExpressionContext context); }
public interface IExpressionEvaluator { ValueTask<JsonElement?> EvaluateAsync(ParsedExpression expression, FlowExecutionContext context, CancellationToken cancellationToken); }

public sealed class FlowExpressionParser : IExpressionParser, IExpressionValidator, IExpressionEvaluator
{
    public ExpressionParseResult Parse(string expression) => TryParse(expression, out var parsed, out var error) ? new(parsed, null) : new(null, error);

    public ExpressionValidationResult Validate(ParsedExpression expression, FlowExpressionContext context)
    {
        var path = ComparisonParts(expression.Body)[0];
        if (path.StartsWith("execution", StringComparison.Ordinal)
            && !IsSupportedExecutionPath(path))
            return new(false, $"Expression references unknown execution context property '{path}'.");
        if ((path.Equals("step", StringComparison.Ordinal) || path.StartsWith("step.", StringComparison.Ordinal))
            && path is not "step.name" and not "step.displayName" and not "step.output"
            && !path.StartsWith("step.output.", StringComparison.Ordinal))
            return new(false, $"Expression references unknown current step property '{path}'.");
        if (path.StartsWith("steps.", StringComparison.Ordinal))
        {
            var segments = path.Split('.');
            if (segments.Length < 3 || !context.StepNames.Contains(segments[1])) return new(false, $"Expression references unknown step '{(segments.Length > 1 ? segments[1] : path)}'.");
        }
        return new(true);
    }

    public ValueTask<JsonElement?> EvaluateAsync(ParsedExpression expression, FlowExecutionContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parts = ComparisonParts(expression.Body);
        var left = Resolve(parts[0], context);
        if (parts.Length == 1) return ValueTask.FromResult(left);
        var right = ResolveLiteral(parts[2]);
        var result = Compare(left, parts[1], right);
        return ValueTask.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(result));
    }

    internal static bool TryParse(string expression, out ParsedExpression parsed, out string? error)
    {
        parsed = null!; error = null;
        if (string.IsNullOrWhiteSpace(expression) || !expression.StartsWith("${", StringComparison.Ordinal) || !expression.EndsWith('}')) { error = "Expressions must use '${...}'."; return false; }
        var body = expression[2..^1].Trim();
        if (body.Length == 0 || body.Contains(';') || body.Contains('(') || body.Contains(')')) { error = "The expression contains unsupported syntax."; return false; }
        var first = ComparisonParts(body)[0];
        if (!first.StartsWith("input", StringComparison.Ordinal)
            && !first.StartsWith("steps.", StringComparison.Ordinal)
            && first is not "step.name"
            && first is not "step.displayName"
            && first is not "step.output"
            && !first.StartsWith("step.output.", StringComparison.Ordinal)
            && !first.StartsWith("transition.output", StringComparison.Ordinal)
            && !first.StartsWith("execution.", StringComparison.Ordinal))
        {
            error = "Expressions may reference only input, execution context, the incoming transition output, or step outputs.";
            return false;
        }
        if (first.StartsWith("execution.", StringComparison.Ordinal) && !IsSupportedExecutionPath(first))
        {
            error = $"Expression references unknown execution context property '{first}'.";
            return false;
        }
        parsed = new ParsedExpression(expression, body); return true;
    }

    private static string[] ComparisonParts(string body)
    {
        foreach (var op in new[] { ">=", "<=", "!=", "==", ">", "<" })
        {
            var index = body.IndexOf(op, StringComparison.Ordinal);
            if (index > 0) return [body[..index].Trim(), op, body[(index + op.Length)..].Trim()];
        }
        return [body.Trim()];
    }

    private static JsonElement? Resolve(string path, FlowExecutionContext context)
    {
        var segments = path.Split('.'); JsonElement? current;
        var offset = 1;
        if (segments[0] == "input") current = context.Input;
        else if (segments[0] == "execution") return ResolveExecution(path, context.Execution);
        else if (segments[0] == "step") return ResolveCurrentStep(path, context);
        else if (segments[0] == "transition") { current = context.TransitionOutput; offset = 2; }
        else { if (segments.Length < 3 || !context.StepOutputs.TryGetValue(segments[1], out current)) return null; offset = segments[2] == "output" ? 3 : 2; }
        for (var index = offset; index < segments.Length; index++)
        {
            if (current is null || current.Value.ValueKind != JsonValueKind.Object || !current.Value.TryGetProperty(segments[index], out var property)) return null;
            current = property;
        }
        return current;
    }

    private static JsonElement? ResolveExecution(string path, FlowExecutionMetadata? execution) => path switch
    {
        "execution.flowRunId" when execution is not null => JsonSerializer.SerializeToElement(execution.FlowRunId),
        "execution.rootFlowRunId" when execution is not null => JsonSerializer.SerializeToElement(execution.RootFlowRunId),
        "execution.parentFlowRunId" when execution?.ParentFlowRunId is { } value => JsonSerializer.SerializeToElement(value),
        "execution.stepName" when execution is not null => JsonSerializer.SerializeToElement(execution.StepName),
        "execution.correlationId" when execution?.CorrelationId is { } value => JsonSerializer.SerializeToElement(value),
        _ => null
    };

    private static JsonElement? ResolveCurrentStep(string path, FlowExecutionContext context)
    {
        if (path == "step.name" && context.Execution is not null)
            return JsonSerializer.SerializeToElement(context.Execution.StepName);
        if (path == "step.displayName" && context.Execution is not null)
            return JsonSerializer.SerializeToElement(
                context.Execution.StepDisplayName ?? context.Execution.StepName);
        if (path == "step.output") return context.CurrentStepOutput;
        if (!path.StartsWith("step.output.", StringComparison.Ordinal)) return null;
        JsonElement? current = context.CurrentStepOutput;
        foreach (var segment in path["step.output.".Length..].Split('.'))
        {
            if (current is null || current.Value.ValueKind != JsonValueKind.Object
                || !current.Value.TryGetProperty(segment, out var property)) return null;
            current = property;
        }
        return current;
    }

    private static bool IsSupportedExecutionPath(string path) => path is
        "execution.flowRunId"
        or "execution.rootFlowRunId"
        or "execution.parentFlowRunId"
        or "execution.stepName"
        or "execution.correlationId";

    private static JsonElement ResolveLiteral(string value)
    {
        if ((value.StartsWith('"') && value.EndsWith('"')) || (value.StartsWith('\'') && value.EndsWith('\''))) return JsonSerializer.SerializeToElement(value[1..^1]);
        if (bool.TryParse(value, out var boolean)) return JsonSerializer.SerializeToElement(boolean);
        if (decimal.TryParse(value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var number)) return JsonSerializer.SerializeToElement(number);
        return JsonSerializer.SerializeToElement(value);
    }

    private static bool Compare(JsonElement? left, string op, JsonElement right)
    {
        if (left is null) return op == "!=";
        if (left.Value.ValueKind == JsonValueKind.Number && right.ValueKind == JsonValueKind.Number && left.Value.TryGetDecimal(out var l) && right.TryGetDecimal(out var r)) return op switch { "==" => l == r, "!=" => l != r, ">" => l > r, ">=" => l >= r, "<" => l < r, "<=" => l <= r, _ => false };
        var ls = left.Value.ToString(); var rs = right.ToString(); var comparison = string.Compare(ls, rs, StringComparison.OrdinalIgnoreCase);
        return op switch { "==" => comparison == 0, "!=" => comparison != 0, ">" => comparison > 0, ">=" => comparison >= 0, "<" => comparison < 0, "<=" => comparison <= 0, _ => false };
    }
}
