using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Agents.Contracts;
using Agentstration.Models.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Web.Console;

public sealed class AgentEditorModel
{
    [Required, RegularExpression("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    public string Name { get; set; } = string.Empty;
    [Required] public string Namespace { get; set; } = ResourceNamespace.DefaultValue;
    [Required] public string DisplayName { get; set; } = string.Empty;
    public string? Description { get; set; }
    [Required] public string Handler { get; set; } = "prompt-agent";
    [Required] public string Instructions { get; set; } = string.Empty;
    [Required] public string ModelProfileName { get; set; } = string.Empty;
    [Required] public string ModelProfileNamespace { get; set; } = ResourceNamespace.Default.Value;
    public ResourceScopeRef? ModelProfileScopeRef { get; set; }
    [Required] public string RuntimeProfileName { get; set; } = string.Empty;
    [Required] public string RuntimeProfileNamespace { get; set; } = ResourceNamespace.Default.Value;
    public ResourceScopeRef? RuntimeProfileScopeRef { get; set; }
    public IReadOnlyList<ResourceReference> Tools { get; set; } = [];
    public string ToolNames
    {
        get => string.Join(Environment.NewLine, Tools.Select(tool => tool.Name));
        set => Tools = Lines(value).Select(name => new ResourceReference(name)).ToArray();
    }
    public IReadOnlyList<RuntimeToolFieldPresentation> ToolPresentations { get; set; } = [];
    public IReadOnlyList<AgentToolSetSelection> ToolSets { get; set; } = [];
    public IReadOnlyList<Agentstration.Runtime.Abstractions.RuntimeKnowledgeRequirement> Knowledge { get; set; } = [];
    public IReadOnlyList<AgentPrivateStoreRequirement> PrivateStores { get; set; } = [];
    public IReadOnlyDictionary<string, bool>? ToolCallPolicies { get; set; }
    public string Tags { get; set; } = string.Empty;
    public string Annotations { get; set; } = string.Empty;
    public AgentProperties? SourceDefinition { get; set; }
    public JsonElement? InputSchema { get; set; }
    public SchemaBinding? InputSchemaBinding { get; set; }
    public Agentstration.Schemas.DataContractDefinition? OutputContract { get; set; }
    public JsonElement? OutputSchema { get; set; }
    public SchemaBinding? OutputSchemaBinding { get; set; }

    public bool SelectModelProfile(ModelProfileSummaryResponse profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.Equals(ModelProfileName, profile.Name, StringComparison.Ordinal)
            && string.Equals(ModelProfileNamespace, profile.Namespace, StringComparison.Ordinal)
            && ModelProfileScopeRef == profile.ScopeRef)
            return false;
        ModelProfileName = profile.Name;
        ModelProfileNamespace = profile.Namespace;
        ModelProfileScopeRef = profile.ScopeRef;
        return true;
    }

    public AgentResourceRequest ToRequest()
    {
        var tools = Tools.ToArray();
        if (tools.Select(tool => tool.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != tools.Length)
            throw new ArgumentException("Tool names cannot be duplicated.");
        return new AgentResourceRequest
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new ResourceMetadata { Name = Name.Trim(), Namespace = ResourceNamespace.Parse(Namespace), Tags = ParseMap(Tags, "tag"), Annotations = ParseMap(Annotations, "annotation") },
            Definition = (SourceDefinition ?? new AgentProperties
            {
                DisplayName = DisplayName.Trim(),
                Instructions = Instructions.Trim(),
                ModelProfile = new ResourceReference(ModelProfileName.Trim(), ModelProfileScopeRef, ResourceNamespace.Parse(ModelProfileNamespace))
            }) with
            {
                DisplayName = DisplayName.Trim(),
                Description = NullIfWhiteSpace(Description),
                Handler = Handler.Trim(),
                Instructions = Instructions.Trim(),
                ModelProfile = new ResourceReference(ModelProfileName.Trim(), ModelProfileScopeRef, ResourceNamespace.Parse(ModelProfileNamespace)),
                RuntimeProfile = new ResourceReference(RuntimeProfileName.Trim(), RuntimeProfileScopeRef, ResourceNamespace.Parse(RuntimeProfileNamespace)),
                Tools = tools,
                ToolPresentations = ToolPresentations,
                ToolSets = ToolSets,
                Knowledge = Knowledge,
                PrivateStores = PrivateStores,
                ToolCallPolicies = ToolCallPolicies,
                InputSchema = InputSchema?.Clone(),
                InputSchemaBinding = InputSchemaBinding,
                OutputContract = OutputContract,
                OutputSchema = OutputSchema?.Clone(),
                OutputSchemaBinding = OutputSchemaBinding
            }
        };
    }

    public static AgentEditorModel FromResource(AgentResource resource) => new()
    {
        Name = resource.Metadata.Name,
        Namespace = resource.Namespace.Value,
        DisplayName = resource.Definition.DisplayName,
        Description = resource.Definition.Description,
        Handler = resource.Definition.Handler,
        Instructions = resource.Definition.Instructions,
        ModelProfileName = resource.Definition.ModelProfile.Name,
        ModelProfileNamespace = (resource.Definition.ModelProfile.Namespace ?? resource.Namespace).Value,
        ModelProfileScopeRef = resource.Definition.ModelProfile.ScopeRef,
        RuntimeProfileName = resource.Definition.RuntimeProfile.Name,
        RuntimeProfileNamespace = (resource.Definition.RuntimeProfile.Namespace ?? resource.Namespace).Value,
        RuntimeProfileScopeRef = resource.Definition.RuntimeProfile.ScopeRef,
        Tools = resource.Definition.Tools.ToArray(),
        ToolSets = resource.Definition.ToolSets,
        ToolPresentations = resource.Definition.ToolPresentations,
        Knowledge = resource.Definition.Knowledge,
        PrivateStores = resource.Definition.PrivateStores,
        ToolCallPolicies = resource.Definition.ToolCallPolicies,
        InputSchema = resource.Definition.InputSchema?.Clone(),
        InputSchemaBinding = resource.Definition.InputSchemaBinding,
        OutputContract = resource.Definition.OutputContract,
        OutputSchema = (resource.Definition.OutputSchema ?? (resource.Definition.OutputContract is { Mode: Agentstration.Schemas.DataContractMode.Fixed } ? resource.Definition.OutputContract.Schema : null))?.Clone(),
        OutputSchemaBinding = resource.Definition.OutputSchemaBinding,
        Tags = Format(resource.Metadata.Tags),
        Annotations = Format(resource.Metadata.Annotations),
        SourceDefinition = resource.Definition
    };

    public static AgentEditorModel FromRequest(AgentResourceRequest request) => new()
    {
        Name = request.Metadata.Name,
        Namespace = request.Metadata.Namespace.Value,
        DisplayName = request.Definition.DisplayName,
        Description = request.Definition.Description,
        Handler = request.Definition.Handler,
        Instructions = request.Definition.Instructions,
        ModelProfileName = request.Definition.ModelProfile.Name,
        ModelProfileNamespace = (request.Definition.ModelProfile.Namespace ?? ResourceNamespace.Default).Value,
        ModelProfileScopeRef = request.Definition.ModelProfile.ScopeRef,
        RuntimeProfileName = request.Definition.RuntimeProfile.Name,
        RuntimeProfileNamespace = (request.Definition.RuntimeProfile.Namespace ?? ResourceNamespace.Default).Value,
        RuntimeProfileScopeRef = request.Definition.RuntimeProfile.ScopeRef,
        Tools = request.Definition.Tools.ToArray(),
        ToolSets = request.Definition.ToolSets,
        Knowledge = request.Definition.Knowledge,
        PrivateStores = request.Definition.PrivateStores,
        ToolCallPolicies = request.Definition.ToolCallPolicies,
        InputSchema = request.Definition.InputSchema?.Clone(),
        InputSchemaBinding = request.Definition.InputSchemaBinding,
        OutputContract = request.Definition.OutputContract,
        OutputSchema = (request.Definition.OutputSchema ?? (request.Definition.OutputContract is { Mode: Agentstration.Schemas.DataContractMode.Fixed } ? request.Definition.OutputContract.Schema : null))?.Clone(),
        OutputSchemaBinding = request.Definition.OutputSchemaBinding,
        Tags = Format(request.Metadata.Tags),
        Annotations = Format(request.Metadata.Annotations),
        SourceDefinition = request.Definition
    };

    internal static IReadOnlyDictionary<string, string> ParseMap(string value, string label)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Lines(value))
        {
            var separator = line.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0 || separator == line.Length - 1) throw new ArgumentException($"Each {label} must use key=value.");
            if (!result.TryAdd(line[..separator].Trim(), line[(separator + 1)..].Trim())) throw new ArgumentException($"Duplicate {label} key.");
        }
        return result;
    }

    private static string Format(IReadOnlyDictionary<string, string> values) => string.Join(Environment.NewLine, values.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
    private static string[] Lines(string value) => value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static string? NullIfWhiteSpace(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
