using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Artifacts.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Infrastructure.Artifacts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Knowledge;

public sealed class KnowledgePlatformResourceProvisioner(
    IResourceStore store,
    FlowService flows,
    DataSourceProfileService dataSourceProfiles,
    IResourceAccessPolicyService accessPolicies,
    TimeProvider timeProvider,
    IResourceGovernanceContext governance)
{
    public const string DatasetOrchestrationFlowName = "data-source-orchestration-builtin";
    public const string CompositionFlowVersion = "1.0.0";
    public const string KnowledgeOrchestrationFlowName = "knowledge-orchestration-builtin";
    public const string TransformationSequenceFlowName = "content-transformation-sequence-builtin";
    public const string RetrievalToolSetName = "knowledge-retrieval-builtin";
    public const string ProjectionFlowName = "knowledge-projection-builtin";
    public const string RetrievalFlowName = "knowledge-retrieval-builtin";
    public const string WebAcquisitionFlowName = "data-source-web-acquisition-builtin";
    public const string RestAcquisitionFlowName = "data-source-rest-acquisition-builtin";
    public const string ArtifactImportAcquisitionFlowName = "data-source-artifact-import-acquisition-builtin";
    public const string ToolSetVersion = "1.0.0";
    public const string RetrievalFlowVersion = "1.0.0";
    public const string ProjectionFlowVersion = "1.0.0";
    public const string ProfileFlowVersion = "1.0.0";
    public const string ProfileVersion = "1.0.0";

    public async Task EnsureAsync(ResourceScopeRef tenantScope, ResourceScopeRef workspaceScope,
        CancellationToken cancellationToken)
    {
        if (tenantScope.Kind != ResourceScopeKind.Tenant)
            throw new InvalidOperationException("Built-in Knowledge resources require a Tenant scope.");
        if (workspaceScope.Kind != ResourceScopeKind.Workspace)
            throw new InvalidOperationException("Built-in Knowledge resources require a Workspace scope.");
        using var governanceScope = governance.Push(ResourceGovernance.Core("knowledge.platform"));
        var instanceScope = ResourceScopeRef.Instance;
        await EnsureToolSetAsync(instanceScope, RetrievalToolSetName,
            "Knowledge retrieval · Built-in", "Local-first deterministic search, query, and read over Snapshot Artifacts.",
            [
                (KnowledgeFlowContracts.Search, KnowledgeBuiltinToolNames.RetrievalSearch),
                (KnowledgeFlowContracts.Query, KnowledgeBuiltinToolNames.RetrievalQuery),
                (KnowledgeFlowContracts.Read, KnowledgeBuiltinToolNames.RetrievalRead)
            ], cancellationToken);
        var retrievalToolSet = await store.GetExactAsync<ToolSetResource>(ScopedResourceAddress.Create(
            instanceScope, ResourceNamespace.Default, ToolResourceKinds.ToolSet, RetrievalToolSetName), cancellationToken)
            ?? throw new InvalidOperationException("The built-in Knowledge retrieval ToolSet was not reconciled.");
        await EnsureTenantAccessAsync(retrievalToolSet.Value, tenantScope, cancellationToken);
        foreach (var operation in new[] { KnowledgeSourceOperation.Read, KnowledgeSourceOperation.SearchRegex, KnowledgeSourceOperation.GetStatus, KnowledgeSourceOperation.Describe, KnowledgeSourceOperation.StructuredQuery })
        {
            var native = await store.GetExactAsync<ToolResource>(new(instanceScope, ResourceNamespace.Default,
                ToolResourceKinds.Tool, AgentstrationToolProvider.ToolResourceName(KnowledgeAccessSchemas.ToolName(operation))), cancellationToken);
            if (native is not null) await EnsureTenantAccessAsync(native.Value, tenantScope, cancellationToken);
        }
        await EnsureCompositionFlowsAsync(instanceScope, tenantScope, cancellationToken);
        await EnsureProjectionFlowAsync(instanceScope, cancellationToken);
        await EnsureSnapshotOrchestrationAsync(instanceScope, tenantScope, cancellationToken);
        await EnsureRetrievalFlowAsync(instanceScope, cancellationToken);
        await EnsureHttpAcquisitionFlowAsync(instanceScope, WebAcquisitionFlowName,
            "Web resource acquisition · Built-in", WebFetchMcpTool.ToolName, cancellationToken);
        await EnsureHttpAcquisitionFlowAsync(instanceScope, RestAcquisitionFlowName,
            "REST resource acquisition · Built-in", RestGetMcpTool.ToolName, cancellationToken);
        await EnsureArtifactImportFlowAsync(instanceScope, cancellationToken);
        await EnsureDataSourceProfilesAsync(instanceScope, tenantScope, cancellationToken);
    }

    private async Task EnsureDataSourceProfilesAsync(ResourceScopeRef scope, ResourceScopeRef tenantScope,
        CancellationToken cancellationToken)
    {
        await EnsureDataSourceProfileAsync(Profile(scope, "web-builtin", "Web · Built-in",
            "Fetches one bounded public HTTP(S) Web resource.", WebAcquisitionFlowName,
            WebFetchMcpTool.ToolName, "web.fetch", UrlSchema()), tenantScope, cancellationToken);
        await EnsureDataSourceProfileAsync(Profile(scope, "rest-builtin", "REST · Built-in",
            "Fetches one bounded public unauthenticated HTTP(S) GET response.", RestAcquisitionFlowName,
            RestGetMcpTool.ToolName, "rest.get", UrlSchema()), tenantScope, cancellationToken);
        await EnsureDataSourceProfileAsync(Profile(scope, "artifact-import-builtin",
            "Artifact import · Built-in", "Imports selected governed durable Artifacts.", ArtifactImportAcquisitionFlowName,
            DataSourceBuiltinToolNames.ArtifactImport, "artifact.import", ArtifactImportSchema()), tenantScope, cancellationToken);
    }

    private static DataSourceProfileResource Profile(
        ResourceScopeRef scope,
        string name,
        string displayName,
        string description,
        string acquisitionFlow,
        string externalTool,
        string capability,
        JsonElement configurationSchema) => new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceProfile,
            Metadata = new ResourceMetadata
            {
                Name = name,
                Annotations = new Dictionary<string, string>
                {
                    [ResourceProvenanceAnnotations.BuiltIn] = "true",
                    [ResourceProvenanceAnnotations.Origin] = "agentstration.core",
                    [ResourceProvenanceAnnotations.Owner] = "agentstration"
                }
            },
            ScopeRef = scope,
            Generation = 1,
            Status = Succeeded(),
            Definition = new DataSourceProfileProperties
            {
                DisplayName = displayName,
                Description = description,
                Version = ProfileVersion,
                Enabled = true,
                ConfigurationSchema = configurationSchema,
                AcquisitionFlow = new()
                {
                    Name = acquisitionFlow,
                    ScopeRef = scope,
                    Version = ProfileFlowVersion,
                    UseActiveVersion = false
                },
                ToolBindings =
            [
                new()
                {
                    Name = "acquire",
                    Capability = capability,
                    Tool = new ResourceReference(AgentstrationToolProvider.ToolResourceName(externalTool), scope, ResourceNamespace.Default)
                }
            ],
                Limits = new Dictionary<string, JsonElement>
                {
                    ["maximumBytes"] = JsonSerializer.SerializeToElement(1024 * 1024),
                    ["maximumRedirects"] = JsonSerializer.SerializeToElement(3),
                    ["timeoutSeconds"] = JsonSerializer.SerializeToElement(20)
                },
                Policies = new Dictionary<string, JsonElement>
                {
                    ["publicNetworkOnly"] = JsonSerializer.SerializeToElement(true),
                    ["credentialsAllowed"] = JsonSerializer.SerializeToElement(false)
                }
            }
        };

    private async Task EnsureDataSourceProfileAsync(
        DataSourceProfileResource desired,
        ResourceScopeRef tenantScope,
        CancellationToken cancellationToken)
    {
        var existing = await dataSourceProfiles.GetAsync(desired.Namespace, desired.Name, desired.ScopeRef, cancellationToken);
        if (existing is null)
            existing = await dataSourceProfiles.CreateAsync(desired, cancellationToken);
        else if (!existing.Value.Metadata.Annotations.TryGetValue(ResourceProvenanceAnnotations.BuiltIn, out var builtIn)
            || !string.Equals(builtIn, "true", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Reserved built-in Data Source Profile identity '{desired.Name}' is already in use.");

        var revision = await dataSourceProfiles.GetRevisionAsync(desired.Namespace, desired.Name,
            ProfileVersion, desired.ScopeRef, cancellationToken);
        if (revision is null)
            _ = await dataSourceProfiles.PublishAsync(desired.Namespace, desired.Name, desired.ScopeRef,
                new(ProfileVersion), cancellationToken);
        else if (!string.Equals(existing.Value.ActiveVersion, ProfileVersion, StringComparison.Ordinal))
            _ = await dataSourceProfiles.ActivateAsync(desired.Namespace, desired.Name, desired.ScopeRef,
                new(ProfileVersion), existing.ETag, cancellationToken);
        var current = await dataSourceProfiles.GetAsync(desired.Namespace, desired.Name, desired.ScopeRef,
            cancellationToken) ?? throw new InvalidOperationException(
                $"Built-in Data Source Profile '{desired.Name}' disappeared during provisioning.");
        await EnsureTenantAccessAsync(current.Value, tenantScope, cancellationToken);
    }

    private async Task EnsureTenantAccessAsync(Resource resource, ResourceScopeRef tenantScope,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var current = await accessPolicies.GetAsync(resource.Uid, cancellationToken);
            var grants = current?.Policy.Grants.ToList() ?? [];
            var existing = grants.FindIndex(value => value.TargetScopeRef == tenantScope);
            var desired = new ResourceAccessGrant(tenantScope,
                [ResourceAccessAction.Discover, ResourceAccessAction.Use], true);
            if (existing >= 0
                && grants[existing].IncludeDescendants
                && desired.Actions.All(grants[existing].Actions.Contains))
                return;
            if (existing >= 0) grants[existing] = desired;
            else grants.Add(desired);
            try
            {
                _ = await accessPolicies.PutAsync(new(new(resource.Uid, resource.ScopeRef!.Value,
                    resource.Namespace, resource.Kind, resource.Generation), grants), current?.ETag, cancellationToken);
                return;
            }
            catch (ResourceConcurrencyException) when (attempt < 2) { }
        }
    }

    private static JsonElement UrlSchema() => JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new { url = new { type = "string", format = "uri", minLength = 8, maxLength = 2048 } },
        required = new[] { "url" },
        additionalProperties = false
    });

    private static JsonElement ArtifactImportSchema() => JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new
        {
            artifactIds = new
            {
                type = "array",
                maxItems = 100,
                items = new { type = "string" }
            }
        },
        required = new[] { "artifactIds" },
        additionalProperties = false
    });

    private async Task EnsureToolSetAsync(ResourceScopeRef scope, string name, string displayName, string description,
        IReadOnlyList<(string Capability, string Tool)> routes, CancellationToken cancellationToken)
    {
        var address = ScopedResourceAddress.Create(scope, ResourceNamespace.Default, ToolResourceKinds.ToolSet, name);
        var toolSet = await store.GetExactAsync<ToolSetResource>(address, cancellationToken);
        if (toolSet is null)
        {
            toolSet = await CreateOrReadAsync(new ToolSetResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ToolResourceKinds.ToolSet,
                Metadata = new ResourceMetadata
                {
                    Name = name,
                    Annotations = new Dictionary<string, string> { [ResourceProvenanceAnnotations.BuiltIn] = "true" }
                },
                ScopeRef = scope,
                Generation = 1,
                Status = Succeeded(),
                Definition = new ToolSetProperties
                {
                    DisplayName = displayName,
                    Description = description,
                    Category = new ResourceReference("knowledge-source", scope, ResourceNamespace.Default),
                    Version = ToolSetVersion,
                    Publish = true,
                    Members = routes.Select(route => new ToolSetMember
                    {
                        Tool = new ResourceReference(AgentstrationToolProvider.ToolResourceName(route.Tool), scope, ResourceNamespace.Default),
                        Capability = route.Capability,
                        Route = "default"
                    }).ToArray()
                }
            }, scope, cancellationToken);
        }

        var versionName = VersionResourceName(name, ToolSetVersion);
        var versionAddress = ScopedResourceAddress.Create(scope, ResourceNamespace.Default, ToolResourceKinds.ToolSetVersion, versionName);
        if (await store.GetExactAsync<ToolSetVersionResource>(versionAddress, cancellationToken) is not null) return;
        var members = new List<PublishedToolSetMember>(routes.Count);
        foreach (var route in routes)
        {
            var toolName = AgentstrationToolProvider.ToolResourceName(route.Tool);
            var tool = await store.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(
                scope, ResourceNamespace.Default, ToolResourceKinds.Tool, toolName), cancellationToken)
                ?? throw new InvalidOperationException($"Built-in Knowledge Tool '{toolName}' was not projected.");
            var provider = tool.Value.Definition.Provider?.Resolve(ResourceNamespace.Default, ToolResourceKinds.ToolProvider)
                ?? throw new InvalidOperationException($"Built-in Knowledge Tool '{toolName}' has no provider.");
            var storedProvider = await store.GetExactAsync<ToolProviderResource>(ScopedResourceAddress.Create(
                scope, provider.Namespace, ToolResourceKinds.ToolProvider, provider.Name), cancellationToken)
                ?? throw new InvalidOperationException($"Built-in Knowledge Tool '{toolName}' references missing provider '{provider}'.");
            members.Add(new PublishedToolSetMember
            {
                Capability = route.Capability,
                Route = "default",
                ToolName = tool.Value.Name,
                ToolNamespace = tool.Value.Namespace,
                ToolScopeRef = scope,
                ToolUid = tool.Value.Uid,
                ToolGeneration = tool.Value.Generation,
                ProviderName = provider.Name,
                ProviderNamespace = provider.Namespace,
                ProviderScopeRef = scope,
                ProviderUid = storedProvider.Value.Uid,
                ProviderGeneration = storedProvider.Value.Generation,
                ExternalToolId = tool.Value.Definition.ExternalId!,
                InputSchema = tool.Value.Definition.Schema!.Input.Clone(),
                OutputSchema = tool.Value.Definition.Schema.Output?.Clone(),
                RequiresApproval = tool.Value.Definition.RequiresApproval
            });
        }
        _ = await CreateOrReadAsync(new ToolSetVersionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolSetVersion,
            Metadata = new ResourceMetadata
            {
                Name = versionName,
                Annotations = new Dictionary<string, string> { [ResourceProvenanceAnnotations.BuiltIn] = "true" }
            },
            ScopeRef = scope,
            Generation = 1,
            Status = Succeeded(),
            ToolSetUid = toolSet.Value.Uid,
            ToolSetName = name,
            ToolSetGeneration = toolSet.Value.Generation,
            Version = ToolSetVersion,
            DefinitionHash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(members))),
            PublishedAt = timeProvider.GetUtcNow(),
            Members = members
        }, scope, cancellationToken);
    }

    private async Task EnsureHttpAcquisitionFlowAsync(
        ResourceScopeRef scope,
        string name,
        string displayName,
        string externalToolId,
        CancellationToken cancellationToken)
    {
        var input = KnowledgeBuiltinSchemas.DataSourceAcquisitionFlowInput;
        var output = KnowledgeBuiltinSchemas.ArtifactManifestOutput;
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            InputSchema = input,
            OutputSchema = output,
            Steps =
            [
                new InputFlowStepDefinition { Name = "input", DisplayName = "Acquisition request", Schema = input },
                new ToolFlowStepDefinition
                {
                    Name = "fetch",
                    DisplayName = "Acquire source content",
                    Tool = new(AgentstrationToolProvider.ToolResourceName(externalToolId)),
                    ArgumentsMapping = JsonSerializer.SerializeToElement(new
                    {
                        sourceConfiguration = "${input.sourceConfiguration}"
                    })
                },
                new FlowCallStepDefinition
                {
                    Name = "persist",
                    DisplayName = "Persist acquired content",
                    Flow = new(ArtifactPlatformResourceProvisioner.StorageWriteFlowName,
                        FlowCallVersionStrategy.Exact, ArtifactPlatformResourceProvisioner.StorageFlowVersion,
                        ScopeRef: scope),
                    InputMapping = JsonSerializer.SerializeToElement(new
                    {
                        stagedArtifactId = "${steps.fetch.output.stagedArtifactId}",
                        producerFlowRunId = "${steps.fetch.output.producerFlowRunId}",
                        producerFlowStepId = "${steps.fetch.output.producerFlowStepId}"
                    })
                },
                new OutputFlowStepDefinition
                {
                    Name = "output",
                    DisplayName = "Acquisition manifest",
                    OutputMapping = JsonSerializer.SerializeToElement(new
                    {
                        artifacts = new[]
                        {
                            new
                            {
                                artifactId = "${steps.persist.output.flowRunArtifactId}",
                                kind = "durable",
                                disposition = "publishable",
                                name = "${steps.fetch.output.fileName}",
                                mediaType = "${steps.fetch.output.mediaType}"
                            }
                        }
                    })
                },
                new OutputFlowStepDefinition { Name = "failure", Outcome = FlowOutputOutcome.Error, Code = "acquisition_failed", Message = "Data Source acquisition failed.", DetailsExpression = "${transition.output}" }
            ],
            Transitions =
            [
                new("input-fetch", "input", "completed", "fetch"),
                new("fetch-persist", "fetch", "success", "persist"),
                new("fetch-failure", "fetch", "error", "failure"),
                new("persist-output", "persist", "completed", "output"),
                new("persist-failure", "persist", "error", "failure")
            ]
        };
        await CreateAndPublishFlowAsync(scope, name, displayName,
            DataSourceFlowContracts.Acquisition, null, ProfileFlowVersion, graph, cancellationToken);
    }

    private async Task EnsureArtifactImportFlowAsync(ResourceScopeRef scope, CancellationToken cancellationToken)
    {
        var input = KnowledgeBuiltinSchemas.DataSourceAcquisitionFlowInput;
        var output = KnowledgeBuiltinSchemas.ArtifactManifestOutput;
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            InputSchema = input,
            OutputSchema = output,
            Steps =
            [
                new InputFlowStepDefinition { Name = "input", DisplayName = "Artifact import request", Schema = input },
                new ToolFlowStepDefinition
                {
                    Name = "import",
                    DisplayName = "Import durable Artifacts",
                    Tool = new(AgentstrationToolProvider.ToolResourceName(DataSourceBuiltinToolNames.ArtifactImport)),
                    ArgumentsMapping = JsonSerializer.SerializeToElement(new
                    {
                        sourceConfiguration = "${input.sourceConfiguration}"
                    })
                },
                new OutputFlowStepDefinition
                {
                    Name = "output",
                    DisplayName = "Acquisition manifest",
                    OutputMapping = JsonSerializer.SerializeToElement("${steps.import.output}")
                },
                new OutputFlowStepDefinition { Name = "failure", Outcome = FlowOutputOutcome.Error, Code = "artifact_import_failed", Message = "Artifact import failed.", DetailsExpression = "${transition.output}" }
            ],
            Transitions =
            [
                new("input-import", "input", "completed", "import"),
                new("import-output", "import", "success", "output"),
                new("import-failure", "import", "error", "failure")
            ]
        };
        await CreateAndPublishFlowAsync(scope, ArtifactImportAcquisitionFlowName,
            "Artifact import acquisition · Built-in", DataSourceFlowContracts.Acquisition, null,
            ProfileFlowVersion, graph, cancellationToken);
    }

    private async Task EnsureRetrievalFlowAsync(ResourceScopeRef scope, CancellationToken cancellationToken)
    {
        var input = KnowledgeBuiltinSchemas.RetrievalInput;
        var output = KnowledgeBuiltinSchemas.RetrievalOutput;
        ToolRouteFlowStepDefinition Route(string name, string displayName, string capability) => new()
        {
            Name = name,
            DisplayName = displayName,
            ToolSet = new(RetrievalToolSetName, ToolSetVersion),
            Capability = capability,
            Route = "default",
            ArgumentsMapping = JsonSerializer.SerializeToElement("${input}")
        };
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            InputSchema = input,
            OutputSchema = output,
            Steps =
            [
                new InputFlowStepDefinition { Name = "input", DisplayName = "Retrieval request", Schema = input },
                new ConditionFlowStepDefinition { Name = "is-search", DisplayName = "Route search", Left = "${input.operation}", Operator = "equals", Right = "search" },
                Route("search", "Search Snapshot", KnowledgeFlowContracts.Search),
                new ConditionFlowStepDefinition { Name = "is-query", DisplayName = "Route query", Left = "${input.operation}", Operator = "equals", Right = "query" },
                Route("query", "Query Snapshot", KnowledgeFlowContracts.Query),
                Route("read", "Read Snapshot Artifact", KnowledgeFlowContracts.Read),
                new OutputFlowStepDefinition { Name = "search-output", OutputMapping = JsonSerializer.SerializeToElement("${steps.search.output}") },
                new OutputFlowStepDefinition { Name = "query-output", OutputMapping = JsonSerializer.SerializeToElement("${steps.query.output}") },
                new OutputFlowStepDefinition { Name = "read-output", OutputMapping = JsonSerializer.SerializeToElement("${steps.read.output}") },
                new OutputFlowStepDefinition { Name = "failure", Outcome = FlowOutputOutcome.Error, Code = "knowledge_retrieval_failed", Message = "Knowledge retrieval failed.", DetailsExpression = "${transition.output}" }
            ],
            Transitions =
            [
                new("input-route", "input", "completed", "is-search"),
                new("route-search", "is-search", "true", "search"),
                new("route-non-search", "is-search", "false", "is-query"),
                new("route-query", "is-query", "true", "query"),
                new("route-read", "is-query", "false", "read"),
                new("search-output", "search", "success", "search-output"),
                new("search-failure", "search", "error", "failure"),
                new("query-output", "query", "success", "query-output"),
                new("query-failure", "query", "error", "failure"),
                new("read-output", "read", "success", "read-output"),
                new("read-failure", "read", "error", "failure")
            ]
        };
        await CreateAndPublishFlowAsync(scope, RetrievalFlowName, "Knowledge retrieval · Built-in",
            KnowledgeFlowContracts.Retrieval,
            string.Join(',', KnowledgeFlowContracts.Search, KnowledgeFlowContracts.Query, KnowledgeFlowContracts.Read),
            RetrievalFlowVersion, graph, cancellationToken);
    }

    private async Task EnsureCompositionFlowsAsync(ResourceScopeRef scope, ResourceScopeRef tenant, CancellationToken ct)
    {
        var value = JsonSerializer.SerializeToElement(new { type = "object" });
        foreach (var (name, contract, boundary) in new[]
        {
            (DatasetOrchestrationFlowName, "datasource.orchestration/v1", "acquisition"),
            (KnowledgeOrchestrationFlowName, "knowledge.orchestration/v1", "projection"),
            (TransformationSequenceFlowName, "artifact.sequence/v1", (string?)null)
        })
        {
            // The acquisition request is an object envelope; its business response can be any JSON.
            // The exact Operation schema is pinned and checked independently by the acquisition adapter.
            var result = boundary == "acquisition" ? JsonSerializer.SerializeToElement(new { }) : KnowledgeBuiltinSchemas.ArtifactManifestOutput;
            var sequence = boundary is null ? "transformations" : boundary == "acquisition" ? "transformations" : "postAggregate";
            var nodes = new List<FlowStepDefinition> { new InputFlowStepDefinition { Name = "input", Schema = boundary is null ? result : value } };
            if (boundary is not null) nodes.Add(new FlowCompositionPointStepDefinition
            {
                Name = boundary,
                Point = boundary,
                AllowEmpty = false,
                InputSchema = value,
                OutputSchema = result,
                InputMapping = JsonSerializer.SerializeToElement("${input}")
            });
            nodes.Add(new FlowCompositionPointStepDefinition
            {
                Name = sequence,
                DisplayName = sequence == "postAggregate" ? "Transform before publication" : "Transformations",
                Point = sequence,
                AllowEmpty = true,
                InputSchema = result,
                OutputSchema = result,
                InputMapping = JsonSerializer.SerializeToElement(boundary is null ? "${input}" : "${steps." + boundary + ".output}")
            });
            if (boundary == "acquisition")
                foreach (var phase in new[] { "prepare", "seal", "register" })
                    nodes.Add(new ToolFlowStepDefinition
                    {
                        Name = "publication-" + phase,
                        Tool = new(AgentstrationToolProvider.ToolResourceName("data-source.publication." + phase), ScopeRef: scope),
                        ArgumentsMapping = JsonSerializer.SerializeToElement(new { acquisitionId = "${input.acquisitionId}" })
                    });
            nodes.Add(new OutputFlowStepDefinition
            {
                Name = "output",
                Schema = result,
                OutputMapping = JsonSerializer.SerializeToElement("${steps." + sequence + ".output}")
            });
            var graph = new FlowGraphDefinition
            {
                EntryStep = "input",
                InputSchema = boundary is null ? result : value,
                OutputSchema = result,
                Steps = nodes,
                Transitions = nodes.Zip(nodes.Skip(1), (left, right) => new FlowTransitionDefinition(left.Name + "-next", left.Name,
                    left is ToolFlowStepDefinition ? "success" : "completed", right.Name)).ToArray()
            };
            if (boundary == "acquisition")
            {
                var legacyNodes = nodes.Where(node => !node.Name.StartsWith("publication-", StringComparison.Ordinal)).ToArray();
                await CreateAndPublishFlowAsync(scope, name, name, contract, null, CompositionFlowVersion, graph with
                {
                    Steps = legacyNodes,
                    Transitions = legacyNodes.Zip(legacyNodes.Skip(1), (left, right) => new FlowTransitionDefinition(left.Name + "-next", left.Name, "completed", right.Name)).ToArray()
                }, ct);
            }
            if (boundary == "acquisition")
                graph = graph with
                {
                    Steps = [.. graph.Steps, new OutputFlowStepDefinition { Name = "publication-failure", Outcome = FlowOutputOutcome.Error }],
                    Transitions = [.. graph.Transitions, .. new[] { "prepare", "seal", "register" }.Select(phase =>
                        new FlowTransitionDefinition("publication-" + phase + "-failed", "publication-" + phase, "error", "publication-failure"))]
                };
            await CreateAndPublishFlowAsync(scope, name, name, contract, null, boundary == "acquisition" ? "2.0.0" : CompositionFlowVersion, graph, ct);
            await EnsureCompositionFlowAccessAsync(scope, tenant, name, ct);
        }
    }

    private async Task EnsureCompositionFlowAccessAsync(ResourceScopeRef scope, ResourceScopeRef tenant, string name, CancellationToken ct)
    {
        var flow = (await flows.GetExactAsync(scope, new(name), ct))!.Value;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var policy = await accessPolicies.GetAsync(flow.Uid, ct);
            var grants = policy?.Policy.Grants.ToList() ?? [];
            if (grants.Any(grant => grant.TargetScopeRef == tenant && grant.IncludeDescendants
                && grant.Actions.Contains(ResourceAccessAction.Discover) && grant.Actions.Contains(ResourceAccessAction.Use))) break;
            grants.RemoveAll(grant => grant.TargetScopeRef == tenant);
            grants.Add(new(tenant, [ResourceAccessAction.Discover, ResourceAccessAction.Use], true));
            try { _ = await accessPolicies.PutAsync(new(new(flow.Uid, scope, flow.Id.Namespace, FlowResourceKinds.Flow), grants), policy?.ETag, ct); break; }
            catch (ResourceConcurrencyException) when (attempt < 2) { }
        }
    }

    private async Task EnsureSnapshotOrchestrationAsync(ResourceScopeRef scope, ResourceScopeRef tenant, CancellationToken token)
    {
        var value = JsonSerializer.SerializeToElement(new { type = "object" });
        FlowStepDefinition[] steps = [new InputFlowStepDefinition { Name = "input", Schema = value },
            .. Enum.GetValues<KnowledgeProjectionStage>().Select(stage => new FlowCompositionPointStepDefinition
            {
                Name = stage.ToString().ToLowerInvariant(), Point = stage.ToString().ToLowerInvariant(),
                AllowEmpty = true, InputSchema = value, OutputSchema = value
            }),
            new OutputFlowStepDefinition { Name = "output", Schema = value,
                OutputMapping = JsonSerializer.SerializeToElement("${steps.publication.output}") }];
        const string name = KnowledgeProjectionService.OrchestrationFlowName;
        await CreateAndPublishFlowAsync(scope, name, "Knowledge Snapshot orchestration · Built-in",
            "knowledge.snapshot.orchestration/v1", null, KnowledgeProjectionService.OrchestrationVersion,
            new FlowGraphDefinition
            {
                EntryStep = "input",
                InputSchema = value,
                OutputSchema = value,
                Steps = steps,
                Transitions = steps.Zip(steps.Skip(1), (left, right) => new FlowTransitionDefinition(left.Name + "-next", left.Name, "completed", right.Name)).ToArray()
            }, token);
        await EnsureCompositionFlowAccessAsync(scope, tenant, name, token);
    }

    private async Task EnsureProjectionFlowAsync(ResourceScopeRef scope, CancellationToken cancellationToken)
    {
        var input = KnowledgeBuiltinSchemas.ProjectionInput;
        var output = KnowledgeBuiltinSchemas.ArtifactManifestOutput;
        var graph = new FlowGraphDefinition
        {
            EntryStep = "input",
            InputSchema = input,
            OutputSchema = output,
            Steps =
            [
                new InputFlowStepDefinition
                {
                    Name = "input",
                    DisplayName = "Projection inputs",
                    Schema = input
                },
                new OutputFlowStepDefinition
                {
                    Name = "output",
                    DisplayName = "Projected artifacts",
                    OutputMapping = JsonSerializer.SerializeToElement(new { artifacts = "${input.artifacts}" })
                }
            ],
            Transitions = [new("input-output", "input", "completed", "output")]
        };
        await CreateAndPublishFlowAsync(scope, ProjectionFlowName, "Knowledge projection · Built-in",
            KnowledgeFlowContracts.Projection, null, ProjectionFlowVersion, graph, cancellationToken);
    }

    private async Task CreateAndPublishFlowAsync(ResourceScopeRef scope, string name, string displayName, string contract,
        string? capabilities, string version, FlowGraphDefinition graph, CancellationToken cancellationToken)
    {
        var nodes = graph.Steps.Select(step => new FlowNode(step.Name, step switch
        {
            InputFlowStepDefinition => FlowNodeKind.Input,
            ConditionFlowStepDefinition => FlowNodeKind.Condition,
            FlowCallStepDefinition => FlowNodeKind.Function,
            FlowCompositionPointStepDefinition => FlowNodeKind.Function,
            ToolFlowStepDefinition => FlowNodeKind.Function,
            ToolRouteFlowStepDefinition => FlowNodeKind.Function,
            OutputFlowStepDefinition => FlowNodeKind.Output,
            _ => FlowNodeKind.Custom
        })).ToArray();
        var metadata = new Dictionary<string, string>
        {
            ["systemManaged"] = "true",
            ["systemKind"] = "KnowledgeFlow",
            [ResourceProvenanceAnnotations.BuiltIn] = "true",
            [FlowMetadataKeys.Contract] = contract
        };
        if (name == DatasetOrchestrationFlowName && version == "2.0.0") metadata["flow.durableGraph"] = "true";
        if (name == KnowledgeProjectionService.OrchestrationFlowName) metadata[FlowMetadataKeys.AuthorityCoordinated] = "true";
        if (capabilities is not null) metadata[KnowledgeFlowContracts.CapabilitiesMetadataKey] = capabilities;
        var id = new FlowId(name);
        var existing = await flows.GetExactAsync(scope, id, cancellationToken);
        if (existing is not null
            && (!existing.Value.Metadata.TryGetValue(ResourceProvenanceAnnotations.BuiltIn, out var builtIn)
                || !string.Equals(builtIn, "true", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Reserved built-in Flow identity '{name}' is already in use.");
        if (existing is not null && await flows.GetVersionExactAsync(scope, id, version, cancellationToken) is not null)
        {
            _ = await flows.ActivateVersionExactAsync(scope, id, version, cancellationToken);
            return;
        }

        var description = $"Built-in local-first implementation of {contract}.";
        var definition = new WorkflowFlowDefinition(graph.EntryStep, nodes,
            graph.Transitions.Select(value => new FlowEdge(value.FromStep, value.ToStep)).ToArray(),
            graph.Steps.OfType<OutputFlowStepDefinition>().Select(value => value.Name).ToArray());
        try
        {
            if (existing is null)
                _ = await flows.CreateExactAsync(scope, new CreateFlowCommand(name,
                    description, version, true, definition, metadata, graph, displayName),
                    ResourceNamespace.Default, cancellationToken);
            else
            {
                _ = await flows.UpdateExactAsync(scope, id, new UpdateFlowCommand(
                    description, version, true, definition, metadata, graph, displayName), existing.ETag, cancellationToken);
            }
            _ = await flows.PublishVersionExactAsync(scope, id, version, true, cancellationToken,
                "Built-in local-first Knowledge contract implementation.");
        }
        catch (FlowConcurrencyException)
        {
            if (await flows.GetVersionExactAsync(scope, id, version, cancellationToken) is null) throw;
            _ = await flows.ActivateVersionExactAsync(scope, id, version, cancellationToken);
        }
        catch (FlowValidationException exception) when (exception.Code == "flow_version_already_published")
        {
            _ = await flows.ActivateVersionExactAsync(scope, id, version, cancellationToken);
        }
    }

    private async Task<StoredResource<T>> CreateOrReadAsync<T>(T resource, ResourceScopeRef scope, CancellationToken cancellationToken)
        where T : Resource
    {
        try { return await store.PutExactAsync(scope, resource, null, true, cancellationToken); }
        catch (ResourceConcurrencyException)
        {
            var existing = await store.GetExactAsync<T>(ScopedResourceAddress.Create(
                scope, resource.Namespace, resource.Kind, resource.Name), cancellationToken);
            if (existing is null) throw;
            return existing;
        }
    }

    private static string VersionResourceName(string name, string version) =>
        $"{name}--{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(version)))[..16]}";
    private static ResourceStatus Succeeded() => new() { ProvisioningState = ProvisioningState.Succeeded };
}
