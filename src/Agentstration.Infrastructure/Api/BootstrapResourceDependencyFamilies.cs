using System.Globalization;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.DataSources;
using Agentstration.Knowledge;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using static Agentstration.ResourceGraph.Contracts.ResourceGraphNativeReference;

namespace Agentstration.Web.Hosting;

internal static class BootstrapResourceDependencyFamilies
{
    internal const string CombinedStoreProfilePublication = "bootstrap_store_profile_publication_requires_separate_action";

    internal static bool RequestsCombinedStoreProfilePublication(string kind, JsonElement definition) =>
        kind == StoreProfileKinds.Definition && Field(definition, "publish").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

    internal static IReadOnlyList<IResourceGraphFamily> All { get; } =
    [
        new Family("Agent", Agent, new AgentResourceGraphFamily()),
        new Family("DataSource", DataSource, new DataSourceResourceGraphFamily()),
        new Family("DataSourceProfile", DataSourceProfile),
        new Family(ToolResourceKinds.ToolSet, ToolSet),
        new Family("Projection", Projection, new KnowledgeSourceResourceGraphFamily()),
        new Family("Schema", Schema, new SchemaResourceGraphFamily()),
        new Family("Flow", Flow),
        new Family("ConnectedServiceOperationDiscovery", Discovery),
        new Family("DataSourceQueryExposure", QueryExposure),
        new Family("DataMaterialization", Materialization),
        new Family("Store", Store),
        new Family(StoreProfileKinds.Definition, definition => new([
            Requirement("storage", "Storage implementing the Store profile.", StorageResourceKinds.Storage,
                "definition.storage", Field(definition, "storage"))
        ])),
        new Family("StoreProducerBinding", ProducerBinding),
        new Family("Knowledge", definition => new([]) { Publications = Publications(definition, "publish") }),
        new Family("KnowledgeBinding", KnowledgeBinding)
    ];

    private static ResourceGraphDescription Discovery(JsonElement definition) => new([
        Reference(definition, "ConnectedService", "connectedService")
    ])
    {
        Outputs = Items(Field(definition, "operations")).Where(operation => Field(operation, "enabled").ValueKind != JsonValueKind.False)
            .Select(operation => Text(operation, "name")).OfType<string>()
            .Select(name => new ResourceGraphOutput(name, "ConnectedServiceOperation")).ToArray()
    };

    private static ResourceGraphDescription QueryExposure(JsonElement definition) => new([
        Reference(definition, "DataSource", "dataSource")
    ]);

    private static ResourceGraphDescription Materialization(JsonElement definition) => new([
        Reference(definition, "Schema", "draft", "source", "reference")
    ])
    { Publications = Publications(definition, "version") };

    private static ResourceGraphDescription Store(JsonElement definition) => new([
        Reference(definition, "Storage", "storage"),
        Reference(definition, "DataMaterialization", "materialization")
    ]);

    private static ResourceGraphDescription ProducerBinding(JsonElement definition)
    {
        var producer = Field(definition, "producer");
        var kind = Text(producer, "kind");
        var requirements = new List<ResourceGraphRequirement> { Reference(definition, "Store", "store") };
        if (kind is "DataSource" or "Projection")
            requirements.Add(Reference(definition, kind, "producer"));
        return new(requirements);
    }

    private static ResourceGraphDescription Schema(JsonElement definition)
    {
        var baseDescription = new SchemaResourceGraphFamily().Describe(definition);
        if (Text(definition, "format") != "xml-json-transformation") return baseDescription;
        return baseDescription with
        {
            Requirements = [
                Reference(definition, "TransformationFunction", "content", "engine"),
                Reference(definition, "Schema", "content", "input"),
                Reference(definition, "Schema", "content", "output")
            ]
        };
    }

    private static ResourceGraphDescription DataSource(JsonElement definition)
    {
        var description = new DataSourceResourceGraphFamily().Describe(definition);
        return description with
        {
            Requirements = [.. description.Requirements,
                Reference(definition, "DataMaterialization", "materializationBinding", "materialization"),
                Reference(definition, "Store", "materializationBinding", "store"),
                Reference(definition, "Schema", "materializationBinding", "technicalAdaptation")]
        };
    }

    private static ResourceGraphDescription DataSourceProfile(JsonElement definition)
    {
        var dependencies = new List<ResourceGraphRequirement>();
        foreach (var field in new[] { "acquisitionFlow", "discoveryFlow" })
        {
            var flow = Field(definition, field);
            if (Field(flow, "useActiveVersion").ValueKind == JsonValueKind.False
                && (Text(flow, "scopeRef") is not null || Text(flow, "namespace") is not null))
            {
                var requirement = Reference(definition, "Flow", field);
                dependencies.Add(requirement with
                { References = requirement.References.Select(reference => reference with { InConsumerScope = true }).ToArray() });
            }
        }
        foreach (var field in new[] { "toolBindings", "discoveryToolBindings" })
        {
            var index = 0;
            foreach (var binding in Items(Field(definition, field)))
            {
                var path = "definition." + field + "[" + index.ToString(CultureInfo.InvariantCulture) + "]";
                index++;
                foreach (var (member, kind) in new[] { ("tool", ToolResourceKinds.Tool), ("requiredProvider", ToolResourceKinds.ToolProvider) })
                {
                    var reference = Field(binding, member);
                    if (Text(reference, "scopeRef") is not null)
                        dependencies.Add(Requirement(path + "." + member, "Tool dependency of the Data Source Profile.",
                            kind, path + "." + member, reference));
                }
            }
        }
        return new(dependencies) { Publications = Publications(definition, "version") };
    }

    private static ResourceGraphDescription ToolSet(JsonElement definition)
    {
        var dependencies = new List<ResourceGraphRequirement>();
        var index = 0;
        foreach (var member in Items(Field(definition, "members")))
        {
            var path = "definition.members[" + index.ToString(CultureInfo.InvariantCulture) + "].tool";
            index++;
            var tool = Field(member, "tool");
            if (Text(tool, "scopeRef") is not null)
                dependencies.Add(Requirement(path, "Tool bound to the ToolSet member.", ToolResourceKinds.Tool, path, tool));
        }
        return new(dependencies)
        {
            Publications = Field(definition, "publish").ValueKind == JsonValueKind.True
                ? Publications(definition, "version") : []
        };
    }

    private static ResourceGraphDescription Projection(JsonElement definition)
    {
        var description = new KnowledgeSourceResourceGraphFamily().Describe(definition);
        return description with
        {
            Requirements = [.. description.Requirements,
                Reference(definition, "DataMaterialization", "materializationBinding", "materialization"),
                Reference(definition, "Store", "materializationBinding", "store")]
        };
    }

    private static ResourceGraphDescription KnowledgeBinding(JsonElement definition)
    {
        var knowledge = Reference(definition, "Knowledge", "knowledge");
        if (Text(definition, "version") is { } version)
            knowledge = knowledge with { References = knowledge.References.Select(reference => reference with { Version = version }).ToArray() };
        return new([
            knowledge,
            Many("dataSources", "Data Sources implementing the Knowledge units.", "DataSource", "definition.units", Field(definition, "units"), "dataSource"),
            Many("stores", "Stores implementing the Knowledge units.", "Store", "definition.units", Field(definition, "units"), "existingStore")
        ]);
    }

    private static ResourceGraphDescription Agent(JsonElement definition)
    {
        var description = new AgentResourceGraphFamily().Describe(definition);
        return description with
        {
            Requirements = [.. description.Requirements,
                Many("knowledgeBindings", "Knowledge referenced by the agent.", "KnowledgeBinding", "definition.knowledgeRequirements",
                    Field(definition, "knowledgeRequirements"), "binding"), .. PrivateStoreProfiles(definition)],
            Publications = ["1"]
        };
    }

    private static IEnumerable<ResourceGraphRequirement> PrivateStoreProfiles(JsonElement definition)
    {
        const string field = "definition.privateStoreRequirements";
        const string description = "Published Store profile used by the agent's private store.";
        var requirements = Field(definition, "privateStoreRequirements");
        if (requirements.ValueKind == JsonValueKind.Undefined) yield break;
        if (requirements.ValueKind != JsonValueKind.Array || requirements.GetArrayLength() > 16)
        {
            yield return new(field, description, StoreProfileKinds.Definition, field);
            yield break;
        }
        var index = 0;
        foreach (var requirement in requirements.EnumerateArray())
        {
            var path = field + "[" + index.ToString(CultureInfo.InvariantCulture) + "].profile";
            index++;
            var profile = Read(Field(requirement, "profile"));
            yield return new(path, description, StoreProfileKinds.Definition, path)
            {
                References = profile is not null && Text(requirement, "version") is { Length: > 0 } version
                    ? [profile with { Version = version }] : []
            };
        }
    }

    private static ResourceGraphDescription Flow(JsonElement definition)
    {
        var requirements = new List<ResourceGraphRequirement>();
        if (Field(definition, "spec", "target") is { ValueKind: JsonValueKind.Object } target
            && Text(target, "kind") == "agent")
            requirements.Add(ReferenceId("target", "Agent", "definition.spec.target", target, "id"));
        var steps = Items(Field(definition, "graph", "steps")).ToArray();
        for (var index = 0; index < steps.Length; index++)
        {
            var step = steps[index];
            var path = "definition.graph.steps[" + index.ToString(CultureInfo.InvariantCulture) + "]";
            foreach (var (member, kind) in new[] { ("agent", "Agent"), ("flow", "Flow"), ("function", "TransformationFunction") })
            {
                var value = Field(step, member);
                if (value.ValueKind != JsonValueKind.Object) continue;
                requirements.Add(member == "function"
                    ? Requirement(path + "." + member, "Transformation called by the Flow.", kind, path + "." + member, value)
                    : ReferenceId(path + "." + member, kind, path + "." + member, value, "resourceId"));
            }
            if (Text(Field(step, "source"), "kind") == "knowledge")
                requirements.Add(Requirement(path + ".source", "Knowledge queried by the Flow.", "KnowledgeBinding", path + ".source.resource",
                    Field(step, "source", "resource")));
        }
        return new(requirements)
        {
            Publications = Field(definition, "publish").ValueKind == JsonValueKind.True
            ? Publications(definition, "version") : []
        };
    }

    private static ResourceGraphRequirement Reference(JsonElement definition, string kind, params string[] path)
    {
        var location = "definition." + string.Join('.', path);
        var value = Field(definition, path);
        return Requirement(location, kind, kind, location, value, minimum: value.ValueKind == JsonValueKind.Object ? 1 : 0);
    }

    private static ResourceGraphRequirement ReferenceId(string name, string kind, string path, JsonElement value, string key)
    {
        var id = Text(value, key);
        var scope = Text(value, "scopeRef");
        var ns = Text(value, "namespace");
        var version = kind != "Flow" || string.Equals(Text(value, "versionStrategy"), "exact", StringComparison.OrdinalIgnoreCase)
            ? Field(value, "version") : default;
        var exactVersion = version.ValueKind switch
        {
            JsonValueKind.Number => version.GetRawText(),
            JsonValueKind.String => version.GetString(),
            _ => null
        };
        return new(name, kind, kind, path)
        {
            References = id is null ? [] : [new(new(id, scope is null ? null : Agentstration.Resources.ResourceScopeRef.Parse(scope),
                ns is null ? null : Agentstration.Resources.ResourceNamespace.Parse(ns)), exactVersion,
                Uid: Guid.TryParse(Text(value, "resourceUid"), out var uid) ? uid : null)
                { InConsumerScope = kind == "Flow" && exactVersion is not null && ns is not null }]
        };
    }

    private static IReadOnlyList<string> Publications(JsonElement definition, string member) =>
        Text(definition, member) is { } version ? [version] : [];

    private static IEnumerable<JsonElement> Items(JsonElement array) => array.ValueKind == JsonValueKind.Array
        ? array.EnumerateArray().ToArray() : [];

    private sealed class Family(string kind, Func<JsonElement, ResourceGraphDescription> describe, IResourceGraphFamily? binder = null)
        : IResourceGraphFamily
    {
        public string Kind => kind;
        public ResourceGraphDescription Describe(JsonElement definition) => describe(definition);
        public JsonElement Bind(JsonElement definition, string requirement, ResourceGraphReference target) =>
            binder?.Bind(definition, requirement, target) ?? throw new NotSupportedException();
    }
}
