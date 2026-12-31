using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Aep.Abstractions;
using Agentstration.Flows;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed record AepDataSourceProfileBundleInstallResult(
    string BundleId,
    string Version,
    IReadOnlyList<BootstrapResourcePlanDetail> Resources);

public sealed class AepDataSourceProfileBundleInstaller(IEnumerable<IBootstrapResourceHandler> handlers)
{
    public async Task<AepDataSourceProfileBundleInstallResult> InstallAsync(
        AepDataSourceProfileBundleContribution bundle,
        BootstrapApplicationTarget target,
        IReadOnlyDictionary<string, ResourceReference> toolBindings,
        CancellationToken cancellationToken,
        Func<BootstrapResourceDocument, CancellationToken, Task>? reconcileResource = null)
    {
        var profileScope = TargetScope(target);
        var requiredTools = bundle.RequiredTools ?? [];
        var missing = requiredTools.Where(value => !toolBindings.ContainsKey(value)).ToArray();
        if (missing.Length > 0)
            throw new InvalidOperationException($"Data Source Profile bundle '{bundle.Id}' requires Tool bindings: {string.Join(", ", missing)}.");

        var documents = ResolveDocuments(bundle, toolBindings);
        var operationFlowsOnly = documents.Count > 0 && documents.All(value => value.Kind == "Flow"
            && value.Definition.TryGetProperty("metadata", out var metadata)
            && metadata.TryGetProperty("flow.contract", out var contract)
            && contract.GetString() is "connected-service-operation-discovery/v1" or "connected-service-operation-acquisition/v1");
        if (!operationFlowsOnly && !documents.Any(value => string.Equals(value.Kind, "DataSourceProfile", StringComparison.Ordinal)))
            throw new InvalidOperationException($"Data Source Profile bundle '{bundle.Id}' does not declare a DataSourceProfile resource.");

        var operation = new BootstrapResourceOperationContext(
            $"aep:{bundle.Id}:{bundle.Version}",
            $"aep://{bundle.Id}/{bundle.Version}",
            profileScope,
            target);
        var planning = new BootstrapPlanningContext();
        var planned = new List<(BootstrapResourceDocument Document, IBootstrapResourceHandler Handler, BootstrapResourcePlanResult Plan)>();
        foreach (var document in documents)
        {
            var handler = handlers.SingleOrDefault(value => string.Equals(value.Kind, document.Kind, StringComparison.Ordinal)
                && value.SupportsProfileScope(profileScope))
                ?? throw new InvalidOperationException($"AEP bundle resource kind '{document.Kind}' is not supported.");
            var plan = await handler.PlanAsync(document, operation, planning, cancellationToken);
            if (plan.Disposition is BootstrapResourceDisposition.Invalid or BootstrapResourceDisposition.Conflict or BootstrapResourceDisposition.Failed)
                throw new InvalidOperationException($"AEP bundle resource '{document.Kind}/{document.Metadata.Name}' cannot be installed ({plan.Disposition}).");
            planned.Add((document, handler, plan));
        }

        var results = new List<BootstrapResourcePlanDetail>(planned.Count);
        foreach (var item in planned)
        {
            var disposition = item.Plan.Disposition;
            if (disposition == BootstrapResourceDisposition.Create)
            {
                var applied = await item.Handler.ApplyAsync(item.Document, operation, cancellationToken);
                disposition = applied switch
                {
                    BootstrapResourceApplyResult.Created => BootstrapResourceDisposition.Create,
                    BootstrapResourceApplyResult.Skipped => BootstrapResourceDisposition.Skip,
                    _ => throw new InvalidOperationException(
                        $"AEP bundle resource '{item.Document.Kind}/{item.Document.Metadata.Name}' cannot be installed ({BootstrapResourceDisposition.Conflict}).")
                };
            }
            if (reconcileResource is not null)
                await reconcileResource(item.Document, cancellationToken);
            results.Add(new(item.Document.Kind, item.Document.Metadata.Name, disposition));
        }
        return new(bundle.Id, bundle.Version, results);
    }

    private static BootstrapProfileScope TargetScope(BootstrapApplicationTarget target)
    {
        if (target.WorkspaceId is not null) return BootstrapProfileScope.Workspace;
        if (target.TenantId is not null) return BootstrapProfileScope.Tenant;
        return BootstrapProfileScope.Instance;
    }

    internal static IReadOnlyList<BootstrapResourceDocument> ResolveDocuments(AepDataSourceProfileBundleContribution bundle,
        IReadOnlyDictionary<string, ResourceReference> toolBindings) =>
        bundle.ResourceManifests.Select(value => Resolve(value, toolBindings)).ToArray();

    private static BootstrapResourceDocument Resolve(
        string manifest,
        IReadOnlyDictionary<string, ResourceReference> toolBindings)
    {
        var element = ResourceManifestSerializer.FromYaml<JsonElement>(manifest);
        var node = JsonNode.Parse(element.GetRawText())
            ?? throw new InvalidOperationException("The AEP bundle contains an empty resource manifest.");
        if (node is JsonObject root && root.ContainsKey("scopeRef"))
            throw new InvalidOperationException("An AEP bundle resource cannot override the enrollment scope.");
        // The metadata envelope contains strings, including legitimate keys named "binding".
        if (node is JsonObject document && document["kind"]?.GetValue<string>() == FlowResourceKinds.Flow)
        {
            _ = FlowMetadataPatch.FromEnvelope(element.GetProperty("metadata"));
            if (document["definition"] is JsonObject definition)
                foreach (var property in definition.Where(pair => pair.Key != "metadata"))
                    ResolveBindings(property.Value, toolBindings);
        }
        else
            ResolveBindings(node, toolBindings);
        return ResourceManifestSerializer.FromJsonStrict<BootstrapResourceDocument>(node.ToJsonString());
    }

    private static void ResolveBindings(JsonNode? node, IReadOnlyDictionary<string, ResourceReference> bindings)
    {
        if (node is JsonObject value)
        {
            if (value.Count == 1 && value["binding"] is JsonValue bindingValue
                && bindingValue.TryGetValue<string>(out var name))
            {
                if (!bindings.TryGetValue(name, out var reference))
                    throw new InvalidOperationException($"AEP bundle Tool binding '{name}' was not supplied.");
                value.Clear();
                foreach (var property in JsonSerializer.SerializeToNode(reference)!.AsObject())
                    value[property.Key] = property.Value?.DeepClone();
                return;
            }
            foreach (var property in value.ToArray()) ResolveBindings(property.Value, bindings);
            return;
        }
        if (node is JsonArray array)
            foreach (var item in array) ResolveBindings(item, bindings);
    }
}
