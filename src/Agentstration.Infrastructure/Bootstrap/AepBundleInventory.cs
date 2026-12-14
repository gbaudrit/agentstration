using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.DataSources.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Bootstrap;

internal static class AepBundleInventory
{
    public static ExtensionManagedResource Describe(ToolSetResource draft, ResourceScopeRef scopeRef) =>
        Describe(draft, scopeRef, draft.Definition.Version, DefinitionHash(draft.Definition), false);

    public static ExtensionManagedResource Describe(DataSourceProfileResource draft, ResourceScopeRef scopeRef) =>
        Describe(draft, scopeRef, draft.Definition.Version, DefinitionHash(draft.Definition), false);

    public static string DefinitionHash<T>(T definition) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(definition, AepProtocol.JsonOptions))));

    public static ExtensionManagedResource Describe(
        Resource resource,
        ResourceScopeRef scopeRef,
        string? version,
        string? definitionHash,
        bool published) => new()
        {
            Kind = resource.Kind,
            Namespace = resource.Namespace,
            Name = resource.Name,
            ScopeRef = scopeRef,
            Uid = resource.Uid,
            Generation = resource.Generation,
            Version = version,
            DefinitionHash = definitionHash,
            Published = published
        };

    public static void VerifyRecordedResources(IReadOnlyList<ExtensionManagedResource> expected,
        IReadOnlyList<ExtensionManagedResource> actual)
    {
        foreach (var resource in expected)
        {
            var current = actual.SingleOrDefault(value => value.Kind == resource.Kind && value.Namespace == resource.Namespace
                && value.Name == resource.Name && value.ScopeRef == resource.ScopeRef && value.Published == resource.Published);
            if (current != resource)
                throw new AepBundleConflictException("extension_bundle_resource_drift", $"Governed resource '{resource.Kind}/{resource.Namespace}/{resource.Name}' no longer matches its recorded identity, version or definition.");
        }
    }
}
