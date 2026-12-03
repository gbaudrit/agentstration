using System.Text.Json;
using Agentstration.ResourceGraph.Contracts;

namespace Agentstration.Agents;

/// <summary>Agent authoring references; immutable revision pins are intentionally not reconstructed here.</summary>
public sealed class AgentResourceGraphFamily : IResourceGraphFamily
{
    public string Kind => AgentResourceKinds.Agent;

    public ResourceGraphDescription Describe(JsonElement nativeDefinition)
    {
        var runtime = ResourceGraphNativeReference.Field(nativeDefinition, "runtimeProfile");
        var requirements = new List<ResourceGraphRequirement>
        {
            ResourceGraphNativeReference.Requirement("model", "Model profile used by the agent for generation.", "ModelProfile", "definition.modelProfile", ResourceGraphNativeReference.Field(nativeDefinition, "modelProfile")),
            runtime.ValueKind == JsonValueKind.Undefined
                ? new("runtime", "Runtime profile used to execute the agent.", "RuntimeProfile", "definition.runtimeProfile")
                { References = [new(new("maf-builtin", @namespace: Agentstration.Resources.ResourceNamespace.Default))] }
                : ResourceGraphNativeReference.Requirement("runtime", "Runtime profile used to execute the agent.", "RuntimeProfile", "definition.runtimeProfile", runtime)
        };
        AddMany("tools", "Tools directly selected by the agent.", "Tool", "tools");
        AddMany("toolSets", "Versioned ToolSets selected by the agent.", "ToolSet", "toolSets");
        return new(requirements.AsReadOnly());

        void AddMany(string name, string description, string kind, string field)
        {
            var value = ResourceGraphNativeReference.Field(nativeDefinition, field);
            var references = new List<ResourceGraphReference>();
            if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray())
                {
                    var target = name == "toolSets" ? ResourceGraphNativeReference.Field(item, "toolSet") : item;
                    if (ResourceGraphNativeReference.Read(target) is not { } reference) continue;
                    references.Add(reference with { Version = name == "toolSets" ? ResourceGraphNativeReference.Text(item, "version") : null });
                }
            requirements.Add(new(name, description, kind, "definition." + field) { Minimum = 0, Maximum = null, References = references.AsReadOnly() });
        }
    }

    public JsonElement Bind(JsonElement nativeDefinition, string requirement, ResourceGraphReference target) => requirement switch
    {
        "model" => ResourceGraphNativeReference.Write(nativeDefinition, target, "modelProfile"),
        "runtime" => ResourceGraphNativeReference.Write(nativeDefinition, target, "runtimeProfile"),
        _ => throw new ArgumentException("agent_binding_requires_native_collection_edit", nameof(requirement))
    };
}
