using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Schemas;

namespace Agentstration.Flows;

using Agentstration.Resources;
using Agentstration.Schemas.Contracts;

public sealed record FlowResourceReference(
    string ResourceId,
    string VersionStrategy = "UseDeploymentVersion",
    long? Version = null,
    ResourceNamespace? Namespace = null,
    ResourceScopeRef? ScopeRef = null,
    Guid? ResourceUid = null,
    Guid? RevisionUid = null,
    string? DefinitionHash = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? InputSchema { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? OutputSchema { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DataContractDefinition? OutputContract { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyCollection<string>? AuthorizedToolIds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyDictionary<string, bool>? ToolCallPolicies { get; init; }
}
public sealed record FlowNodePosition(double X, double Y);
public sealed record FlowViewportMetadata(double X, double Y, double Zoom = 1);
public sealed record FlowDesignerMetadata
{
    public IReadOnlyDictionary<string, FlowNodePosition> NodePositions { get; init; } = new Dictionary<string, FlowNodePosition>();
    public string? PreferredLayout { get; init; } = "Horizontal";
    public FlowViewportMetadata? Viewport { get; init; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(InputFlowStepDefinition), "input")]
[JsonDerivedType(typeof(AgentFlowStepDefinition), "agent")]
[JsonDerivedType(typeof(RouterFlowStepDefinition), "router")]
[JsonDerivedType(typeof(ConditionFlowStepDefinition), "condition")]
[JsonDerivedType(typeof(TransformFlowStepDefinition), "transform")]
[JsonDerivedType(typeof(ForeachFlowStepDefinition), "foreach")]
[JsonDerivedType(typeof(ForeachArtifactsFlowStepDefinition), "foreachArtifacts")]
[JsonDerivedType(typeof(FlowCallStepDefinition), "flow")]
[JsonDerivedType(typeof(FlowCompositionPointStepDefinition), "composition")]
[JsonDerivedType(typeof(RepeatFlowStepDefinition), "repeat")]
[JsonDerivedType(typeof(ToolFlowStepDefinition), "tool")]
[JsonDerivedType(typeof(ToolRouteFlowStepDefinition), "toolRoute")]
[JsonDerivedType(typeof(OutputFlowStepDefinition), "output")]
public abstract record FlowStepDefinition
{
    public required string Name { get; init; }
    public string? DisplayName { get; init; }
    public string? Description { get; init; }
    public FlowStepArtifactOutputDefinition? ArtifactOutput { get; init; }
}

public sealed record FlowStepArtifactOutputDefinition
{
    public string? FileName { get; init; }
    public string MediaType { get; init; } = "application/json";
    public FlowStepArtifactContentEncoding ContentEncoding { get; init; }
    public JsonElement? ContentMapping { get; init; }
    public long? MaximumBytes { get; init; }
    public ResourceReference? StagingBinding { get; init; }
    public FlowCallReference? StorageFlow { get; init; }
    public FlowStepArtifactCleanupMode Clean { get; init; }
}

[JsonConverter(typeof(FlowStepArtifactCleanupModeJsonConverter))]
public enum FlowStepArtifactCleanupMode
{
    Auto,
    Always,
    Never
}

public sealed class FlowStepArtifactCleanupModeJsonConverter : JsonConverter<FlowStepArtifactCleanupMode>
{
    public override FlowStepArtifactCleanupMode Read(ref Utf8JsonReader reader, Type typeToConvert,
        JsonSerializerOptions options) => reader.TokenType switch
        {
            JsonTokenType.True => FlowStepArtifactCleanupMode.Always,
            JsonTokenType.False => FlowStepArtifactCleanupMode.Never,
            JsonTokenType.String when reader.GetString()?.Equals("auto", StringComparison.OrdinalIgnoreCase) == true =>
                FlowStepArtifactCleanupMode.Auto,
            JsonTokenType.String when bool.TryParse(reader.GetString(), out var clean) =>
                clean ? FlowStepArtifactCleanupMode.Always : FlowStepArtifactCleanupMode.Never,
            _ => throw new JsonException("Artifact output clean must be 'auto', true, or false.")
        };

    public override void Write(Utf8JsonWriter writer, FlowStepArtifactCleanupMode value,
        JsonSerializerOptions options)
    {
        if (value == FlowStepArtifactCleanupMode.Auto) writer.WriteStringValue("auto");
        else writer.WriteBooleanValue(value == FlowStepArtifactCleanupMode.Always);
    }
}

[JsonConverter(typeof(JsonStringEnumConverter<FlowStepArtifactContentEncoding>))]
public enum FlowStepArtifactContentEncoding
{
    [JsonStringEnumMemberName("auto")]
    Auto,
    [JsonStringEnumMemberName("json")]
    Json,
    [JsonStringEnumMemberName("utf8")]
    Utf8,
    [JsonStringEnumMemberName("base64")]
    Base64
}

public sealed record InputFlowStepDefinition : FlowStepDefinition
{
    public JsonElement? Schema { get; init; }
    public SchemaBinding? SchemaBinding { get; init; }
}

public sealed record AgentFlowStepDefinition : FlowStepDefinition
{
    public required FlowResourceReference Agent { get; init; }
    public JsonElement? InputMapping { get; init; }
    public FlowResourceReference? ModelProfileOverride { get; init; }
    public string? AdditionalInstructions { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? RequiredToolCalls { get; init; }
    public int? TimeoutSeconds { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<FlowAgentConstraint>? Constraints { get; init; }
}

public sealed record FlowRouterCandidate(string Route, FlowResourceReference Agent, string? Description = null, IReadOnlyList<string>? Examples = null);
public sealed record RouterFlowStepDefinition : FlowStepDefinition
{
    public string Strategy { get; init; } = "Rules";
    public IReadOnlyList<FlowRouterCandidate> Candidates { get; init; } = [];
    public string? SelectionInstructions { get; init; }
    public double? MinimumConfidence { get; init; }
    public FlowResourceReference? Fallback { get; init; }
}

public sealed record ConditionFlowStepDefinition : FlowStepDefinition
{
    public string Mode { get; init; } = "Simple";
    public string? Left { get; init; }
    public string Operator { get; init; } = "equals";
    public string? Right { get; init; }
    public string? Expression { get; init; }
}

public sealed record TransformFlowStepDefinition : FlowStepDefinition
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, SchemaBinding>? FunctionSchemas { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, SchemaBindingSnapshot>? FunctionSchemaSnapshots { get; init; }
    public Agentstration.Functions.Contracts.FunctionReference? Function { get; init; }
    public JsonElement? FunctionInputSchema { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? FunctionParameters { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DerivedItemSchemaParentHash { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DerivedProjectionInputHash { get; init; }
    public string Mode { get; init; } = "Mapping";
    public JsonElement? Mapping { get; init; }
    public string? Expression { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Schema { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SchemaBinding? SchemaBinding { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<FlowCallVersionStrategy>))]
public enum FlowCallVersionStrategy
{
    [JsonStringEnumMemberName("active")]
    Active,
    [JsonStringEnumMemberName("exact")]
    Exact
}

public sealed record FlowCallReference(
    string ResourceId,
    FlowCallVersionStrategy VersionStrategy = FlowCallVersionStrategy.Active,
    string? Version = null,
    ResourceNamespace? Namespace = null,
    ResourceScopeRef? ScopeRef = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DefinitionHash { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ResourceUid { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? InputSchema { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? OutputSchema { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? OutputMediaType { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public Agentstration.Schemas.Contracts.SchemaBindingSnapshot? OutputSchemaSnapshot { get; init; }
    public FlowId Resolve(ResourceNamespace ownerNamespace) => new(ResourceId, Namespace ?? ownerNamespace);
}

public sealed record FlowCallStepDefinition : FlowStepDefinition
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CompositionPoint { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? CompositionParameters { get; init; }
    public required FlowCallReference Flow { get; init; }
    public JsonElement? InputMapping { get; init; }
}

public sealed record RepeatFlowStepDefinition : FlowStepDefinition
{
    public required FlowCallReference Flow { get; init; }
    public JsonElement? InputMapping { get; init; }
    public JsonElement? NextInputMapping { get; init; }
    public required string Until { get; init; }
    public int MaximumIterations { get; init; } = 100;
}

public sealed record FlowToolReference(
    string ResourceId,
    ResourceNamespace? Namespace = null,
    ResourceScopeRef? ScopeRef = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? InputSchema { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? OutputSchema { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UpstreamAgentInstructions { get; init; }
    public ResourceNamespace ResolveNamespace(ResourceNamespace ownerNamespace) => Namespace ?? ownerNamespace;
}

public sealed record ToolFlowStepDefinition : FlowStepDefinition
{
    public required FlowToolReference Tool { get; init; }
    public JsonElement? ArgumentsMapping { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UpstreamAgentInstructionsOverride { get; init; }
    public Agentstration.Functions.Contracts.ResolvedTransformationFunction? FunctionBinding { get; init; }
    public JsonElement? FunctionParameters { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, SchemaBindingSnapshot>? FunctionSchemaSnapshots { get; init; }
    public JsonElement? FunctionOutputSchema { get; init; }
}

public sealed record FlowToolSetReference(
    string ResourceId,
    string Version,
    ResourceNamespace? Namespace = null,
    ResourceScopeRef? ScopeRef = null)
{
    public ResourceNamespace ResolveNamespace(ResourceNamespace ownerNamespace) => Namespace ?? ownerNamespace;
}

public sealed record ToolRouteFlowStepDefinition : FlowStepDefinition
{
    public required FlowToolSetReference ToolSet { get; init; }
    public required string Capability { get; init; }
    public string? Route { get; init; }
    public JsonElement? ArgumentsMapping { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<FlowOutputOutcome>))]
public enum FlowOutputOutcome
{
    [JsonStringEnumMemberName("success")]
    Success,
    [JsonStringEnumMemberName("error")]
    Error
}
public sealed record OutputFlowStepDefinition : FlowStepDefinition
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlowOutputOutcome? Outcome { get; init; }
    public JsonElement? OutputMapping { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Schema { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SchemaBinding? SchemaBinding { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Code { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DetailsExpression { get; init; }
}

public sealed record FlowOutputDefinition(
    string Name,
    string? DisplayName,
    FlowOutputOutcome Outcome,
    JsonElement? Schema);

public sealed record FlowTransitionDefinition(
    string Id,
    string FromStep,
    string Event,
    string ToStep,
    string? Condition = null,
    int? Priority = null)
{
    [JsonPropertyName("targetInput")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetInput { get; init; }
}

public sealed record FlowGraphDefinition
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ContentTransformation { get; init; }
    public required string EntryStep { get; init; }
    public JsonElement? InputSchema { get; init; }
    public SchemaBinding? InputSchemaBinding { get; init; }
    public IReadOnlyList<FlowStepDefinition> Steps { get; init; } = [];
    public IReadOnlyList<FlowTransitionDefinition> Transitions { get; init; } = [];
    public JsonElement? OutputSchema { get; init; }
    public SchemaBinding? OutputSchemaBinding { get; init; }
    public FlowDesignerMetadata Designer { get; init; } = new();
}

public sealed record FlowDraft
{
    public required Agentstration.Resources.WorkspaceId WorkspaceId { get; init; }
    public Agentstration.Resources.ResourceScopeRef? ScopeRef { get; init; }
    public required string Id { get; init; }
    public required FlowId FlowId { get; init; }
    public required string DisplayName { get; init; }
    public string? Description { get; init; }
    public IReadOnlyDictionary<string, string> Configuration { get; init; } = new Dictionary<string, string>();
    public required FlowGraphDefinition Definition { get; init; }
    public long Revision { get; init; } = 1;
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public string UpdatedBy { get; init; } = "local-user";
    public string DefinitionHash => FlowDefinitionHash.Compute(Definition);
}

public enum FlowValidationSeverity { Error, Warning, Information }
public sealed record FlowValidationIssue(string Code, FlowValidationSeverity Severity, string Message, string? StepId = null, string? TransitionId = null, string? PropertyPath = null);
public sealed record FlowValidationResult(IReadOnlyList<FlowValidationIssue> Issues)
{
    public bool IsValid => Issues.All(issue => issue.Severity != FlowValidationSeverity.Error);
}

public enum FlowDefinitionState { Draft, Published }

public static class FlowStepDefinitionExtensions
{
    public static string Type(this FlowStepDefinition step) => step switch
    {
        InputFlowStepDefinition => "input",
        AgentFlowStepDefinition => "agent",
        RouterFlowStepDefinition => "router",
        ConditionFlowStepDefinition => "condition",
        TransformFlowStepDefinition => "transform",
        ForeachFlowStepDefinition => "foreach",
        ForeachArtifactsFlowStepDefinition => "foreachArtifacts",
        FlowCallStepDefinition => "flow",
        FlowCompositionPointStepDefinition => "composition",
        RepeatFlowStepDefinition => "repeat",
        ToolFlowStepDefinition => "tool",
        ToolRouteFlowStepDefinition => "toolRoute",
        OutputFlowStepDefinition => "output",
        _ => throw new ArgumentOutOfRangeException(nameof(step))
    };

    public static IReadOnlyList<string> OutputEvents(this FlowStepDefinition step) => step switch
    {
        InputFlowStepDefinition => ["completed"],
        AgentFlowStepDefinition => ["success", "error"],
        RouterFlowStepDefinition => ["selected", "failed"],
        ConditionFlowStepDefinition => ["true", "false"],
        TransformFlowStepDefinition { Function: not null } => ["completed", "error"],
        TransformFlowStepDefinition => ["completed"],
        ForeachArtifactsFlowStepDefinition => ["process", "completed", "error"],
        ForeachFlowStepDefinition => ["process", "completed", "error"],
        FlowCompositionPointStepDefinition => ["completed"],
        ToolFlowStepDefinition => ["success", "error"],
        ToolRouteFlowStepDefinition => ["success", "error"],
        FlowCallStepDefinition => [],
        OutputFlowStepDefinition => [],
        _ => throw new ArgumentOutOfRangeException(nameof(step))
    };
}

public static class FlowGraphDefinitionExtensions
{
    public static JsonElement? ResolveInputSchema(this FlowGraphDefinition definition) =>
        FlowInputValues.EffectiveSchema(definition.Steps.OfType<InputFlowStepDefinition>().FirstOrDefault()?.Schema
        ?? definition.InputSchema);

    public static JsonElement? ResolveSingleSuccessOutputSchema(
        this FlowGraphDefinition definition,
        out bool ambiguous)
    {
        ambiguous = false;
        var outputs = definition.GetOutputs()
            .Where(output => output.Outcome is FlowOutputOutcome.Success)
            .ToArray();
        if (outputs.Length == 0) return definition.OutputSchema;

        var distinct = new List<JsonElement?>();
        foreach (var output in outputs)
        {
            if (distinct.Any(existing => SameSchema(existing, output.Schema))) continue;
            distinct.Add(output.Schema?.Clone());
        }

        ambiguous = distinct.Count > 1;
        return distinct.Count == 1 ? distinct[0] : null;
    }

    public static IReadOnlyList<FlowOutputDefinition> GetOutputs(this FlowGraphDefinition definition) =>
        definition.Steps
            .OfType<OutputFlowStepDefinition>()
            .Select(output => new FlowOutputDefinition(
                output.Name,
                output.DisplayName,
                output.Outcome ?? FlowOutputOutcome.Success,
                definition.ResolveOutputSchema(output, out _)?.Clone()))
            .ToArray();

    private static bool SameSchema(JsonElement? left, JsonElement? right)
    {
        if (left is null) return right is null;
        return right is not null && JsonElement.DeepEquals(left.Value, right.Value);
    }

    public static JsonElement? ResolveOutputSchema(
        this FlowGraphDefinition definition,
        OutputFlowStepDefinition output,
        out bool ambiguous)
    {
        ambiguous = false;
        if (output.Schema is { } declared) return declared;
        if (output.Outcome is FlowOutputOutcome.Error) return null;
        if (output.Outcome is not FlowOutputOutcome.Error && definition.OutputSchema is { } legacy) return legacy;
        var incoming = FlowProcessGraph.ActivationInputs(definition, output).ToArray();
        if (output.OutputMapping is { } mapping && (mapping.ValueKind != JsonValueKind.String
            || mapping.GetString() != "${transition.output}"
                && (incoming.Select(edge => edge.FromStep).Distinct(StringComparer.Ordinal).Count() != 1
                    || mapping.GetString() != "${steps." + incoming[0].FromStep + ".output}"))) return null;

        var candidates = incoming
            .Select(transition => definition.Steps.FirstOrDefault(step => step.Name == transition.FromStep))
            .Select(step => step switch
            {
                InputFlowStepDefinition input => input.Schema ?? definition.InputSchema,
                TransformFlowStepDefinition transform => transform.Schema,
                AgentFlowStepDefinition agent => agent.Agent.OutputSchema,
                ToolFlowStepDefinition tool => tool.Tool.OutputSchema,
                FlowCallStepDefinition flow => flow.Flow.OutputSchema,
                _ => null
            })
            .ToArray();
        var distinct = new List<JsonElement?>();
        foreach (var candidate in candidates)
            if (!distinct.Any(existing => existing is null && candidate is null
                || existing is { } left && candidate is { } right && JsonElement.DeepEquals(left, right))) distinct.Add(candidate);
        ambiguous = distinct.Count > 1;
        return distinct.Count == 1 ? distinct[0] : null;
    }
}

public static class FlowDefinitionHash
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public static string Compute(FlowDefinition definition)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(definition, JsonOptions));
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    public static string Compute(FlowGraphDefinition definition)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(definition, JsonOptions));
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
