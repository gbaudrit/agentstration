using System.Text.Json;
using Agentstration.Extensions.Contracts;
using Agentstration.Models;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Secrets.Abstractions;
using Microsoft.Extensions.AI;

namespace Agentstration.ModelProviders;

public sealed record ModelProviderConfiguration
{
    public required Guid Uid { get; init; }
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef? ScopeRef { get; init; }
    public required string Name { get; init; }
    public required string AdapterType { get; init; }
    public required string ContributionId { get; init; }
    public required ResourceReference Extension { get; init; }
    public required Uri Endpoint { get; init; }
    public bool ExtensionEnabled { get; init; } = true;
    public string? ExpectedExtensionId { get; init; }
    public string? DisplayName { get; init; }
    public ExtensionRegistrationSource RegistrationSource { get; init; } = ExtensionRegistrationSource.Manual;
    public string? EndpointDisplayName { get; init; }
    public ResourceScopeRef? ExtensionScopeRef { get; init; }
    public Guid? ExtensionRegistrationUid { get; init; }
    public AepTransportAuthenticationMode AuthenticationMode { get; init; }
    public ResourceReference? Credential { get; init; }
    public IReadOnlyList<ModelProviderValueBinding> ValueBindings { get; init; } = [];
    public IReadOnlyDictionary<string, ModelSpecificationOverride> SpecificationOverrides { get; init; }
        = new Dictionary<string, ModelSpecificationOverride>(StringComparer.Ordinal);
}

public sealed record ModelDeploymentConfiguration
{
    public required string Name { get; init; }
    public ResourceNamespace Namespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef? ScopeRef { get; init; }
    public required string ProviderName { get; init; }
    public ResourceNamespace ProviderNamespace { get; init; } = ResourceNamespace.Default;
    public ResourceScopeRef ProviderScopeRef { get; init; } = ResourceScopeRef.Instance;
    public required string ModelName { get; init; }
    public ModelSpecification? EffectiveSpecification { get; init; }
    public IReadOnlyDictionary<string, VersionedExtensionOptions> ProviderOptions { get; init; } = new Dictionary<string, VersionedExtensionOptions>();
    public IReadOnlyList<SecretBinding> SecretBindings { get; init; } = [];
}

public static class ModelSpecificationCapabilities
{
    public static AgentRuntimeCapabilities Map(ModelSpecification specification)
    {
        ArgumentNullException.ThrowIfNull(specification);
        return new AgentRuntimeCapabilities
        {
            Streaming = Feature(specification.Features.Streaming?.Support),
            Tools = Feature(specification.Features.Tools?.Support),
            StructuredOutput = Feature(specification.Features.StructuredOutput?.Support),
            Reasoning = new ReasoningCapability
            {
                Support = Support(specification.Features.Reasoning?.Support),
                SupportedEfforts = specification.Features.Reasoning?.Efforts.Keys
                    .Select(value => value.ToString().ToLowerInvariant())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? []
            }
        };
    }

    private static FeatureCapability Feature(ModelFeatureSupport? support) => new(Support(support));

    private static CapabilitySupport Support(ModelFeatureSupport? support) => support switch
    {
        ModelFeatureSupport.Native => CapabilitySupport.Native,
        ModelFeatureSupport.Emulated => CapabilitySupport.Emulated,
        ModelFeatureSupport.Partial => CapabilitySupport.Partial,
        _ => CapabilitySupport.Unsupported
    };
}

public sealed record ModelProfileConfiguration
{
    public required string Name { get; init; }
    public required string DeploymentName { get; init; }
    public ModelGenerationOptions Generation { get; init; } = new();
    public ModelReasoningOptions Reasoning { get; init; } = new();
    public ModelOutputOptions Output { get; init; } = new();
    public IReadOnlyDictionary<string, VersionedExtensionOptions> ProviderOptions { get; init; } = new Dictionary<string, VersionedExtensionOptions>();
}

public sealed record ModelChatClientMetadata(
    string ModelProfile,
    string Deployment,
    string ContributionId,
    string ProviderName,
    string ModelName,
    ModelGenerationOptions? Generation = null,
    ModelReasoningOptions? Reasoning = null,
    ModelOutputOptions? Output = null,
    IReadOnlyDictionary<string, VersionedExtensionOptions>? ProviderOptions = null,
    AgentRuntimeCapabilities? ProviderCapabilities = null,
    AgentRuntimeCapabilities? ModelCapabilities = null,
    AgentRuntimeCapabilities? AdapterCapabilities = null)
{
    public void ApplyOutputOptions(ChatOptions options)
    {
        options.ResponseFormat = Output?.Format switch
        {
            null => null,
            ModelOutputFormat.Text => ChatResponseFormat.Text,
            ModelOutputFormat.JsonObject => ChatResponseFormat.Json,
            ModelOutputFormat.JsonSchema when Output.JsonSchema is { } schema => ChatResponseFormat.ForJsonSchema(schema, "agentstration_output"),
            ModelOutputFormat.JsonSchema => throw new InvalidOperationException("A JSON schema is required for JsonSchema output."),
            _ => throw new InvalidOperationException($"Unsupported model output format '{Output.Format}'.")
        };
        if (Output is { Format: ModelOutputFormat.JsonSchema, Strict: true })
        {
            options.AdditionalProperties ??= [];
            options.AdditionalProperties.TryAdd("json_schema_strict", true);
        }
    }
}

public sealed record ResolvedModelProviderCapabilities(
    AgentRuntimeCapabilities Provider,
    AgentRuntimeCapabilities Model,
    AgentRuntimeCapabilities Adapter);

public sealed record DiscoveredModel(
    string Name,
    string DisplayName,
    string Status,
    ModelSpecification Specification,
    ModelIdentity? Identity = null,
    ModelSpecification? ObservedSpecification = null,
    ModelSpecificationOverride? SpecificationOverride = null,
    string? ResourceName = null);

public sealed record ModelProviderHealth(string Status, string? Details = null);

public interface IModelProvider
{
    string ProviderType { get; }
    bool CanHandle(string providerType) => string.Equals(ProviderType, providerType, StringComparison.OrdinalIgnoreCase);
    IChatClient CreateChatClient(ModelProviderConfiguration provider, ModelDeploymentConfiguration deployment);
}

public interface IModelProviderOptionsValidator
{
    string ProviderType { get; }
    bool CanHandle(string providerType) => string.Equals(ProviderType, providerType, StringComparison.OrdinalIgnoreCase);
    void Validate(IReadOnlyDictionary<string, JsonElement> providerOptions);
}

public interface IModelProviderCapabilitiesResolver
{
    string ProviderType { get; }
    bool CanHandle(string providerType) => string.Equals(ProviderType, providerType, StringComparison.OrdinalIgnoreCase);
    ValueTask<ResolvedModelProviderCapabilities> ResolveCapabilitiesAsync(
        ModelProviderConfiguration provider,
        ModelDeploymentConfiguration deployment,
        CancellationToken cancellationToken = default);
}

public interface IModelProviderResolver
{
    IModelProvider GetRequiredProvider(string providerType);
}

public interface IModelProfileStore
{
    ValueTask<ModelProfileConfiguration> GetRequiredAsync(string name, CancellationToken cancellationToken = default);
    ValueTask<ModelProfileConfiguration> GetRequiredAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default) =>
        @namespace.IsDefault
            ? GetRequiredAsync(name, cancellationToken)
            : ValueTask.FromException<ModelProfileConfiguration>(new ModelProfileNotFoundException($"{@namespace}/{name}"));
    ValueTask<ModelProfileConfiguration> GetRequiredAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace,
        string name, CancellationToken cancellationToken = default) =>
        GetRequiredAsync(@namespace, name, cancellationToken);
}

public interface IModelDeploymentStore
{
    ValueTask<ModelDeploymentConfiguration> GetRequiredAsync(string name, CancellationToken cancellationToken = default);
    ValueTask<ModelDeploymentConfiguration> GetRequiredAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default) =>
        @namespace.IsDefault
            ? GetRequiredAsync(name, cancellationToken)
            : ValueTask.FromException<ModelDeploymentConfiguration>(new ModelDeploymentNotFoundException($"{@namespace}/{name}"));
    ValueTask<ModelDeploymentConfiguration> GetRequiredAsync(ResourceScopeRef scopeRef, ResourceNamespace @namespace,
        string name, CancellationToken cancellationToken = default) =>
        GetRequiredAsync(@namespace, name, cancellationToken);
}

public interface IModelProviderConfigurationStore
{
    ValueTask<ModelProviderConfiguration> GetRequiredAsync(string name, CancellationToken cancellationToken = default);
    ValueTask<ModelProviderConfiguration> GetRequiredAsync(ResourceNamespace @namespace, string name, CancellationToken cancellationToken = default) =>
        @namespace.IsDefault
            ? GetRequiredAsync(name, cancellationToken)
            : ValueTask.FromException<ModelProviderConfiguration>(new ModelProviderConfigurationNotFoundException($"{@namespace}/{name}"));
    ValueTask<ModelProviderConfiguration> GetRequiredForConsumerAsync(ResourceScopeRef providerScopeRef,
        ResourceNamespace @namespace, string name, ResourceScopeRef consumerScopeRef,
        CancellationToken cancellationToken = default) =>
        GetRequiredAsync(@namespace, name, cancellationToken);
    ValueTask<IReadOnlyList<ModelProviderConfiguration>> ListAsync(CancellationToken cancellationToken = default);
}

public interface IModelProviderDiscovery
{
    string ProviderType { get; }
    bool CanHandle(string providerType) => string.Equals(ProviderType, providerType, StringComparison.OrdinalIgnoreCase);
    ValueTask<ModelProviderHealth> GetHealthAsync(ModelProviderConfiguration provider, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<DiscoveredModel>> ListModelsAsync(ModelProviderConfiguration provider, CancellationToken cancellationToken = default);
}

public interface IChatClientResolver
{
    ValueTask<IChatClient> ResolveAsync(string modelProfileName, CancellationToken cancellationToken = default);
    ValueTask<IChatClient> ResolveAsync(ResourceNamespace @namespace, string modelProfileName, CancellationToken cancellationToken = default) =>
        @namespace.IsDefault
            ? ResolveAsync(modelProfileName, cancellationToken)
            : ValueTask.FromException<IChatClient>(new ModelProfileNotFoundException($"{@namespace}/{modelProfileName}"));
    ValueTask<IChatClient> ResolveAsync(ResourceScopeRef profileScopeRef, ResourceNamespace @namespace,
        string modelProfileName, CancellationToken cancellationToken = default) =>
        ResolveAsync(@namespace, modelProfileName, cancellationToken);
}

public sealed class ModelProviderResolver(IEnumerable<IModelProvider> providers) : IModelProviderResolver
{
    private readonly IReadOnlyDictionary<string, IModelProvider> providersByType = providers.ToDictionary(
        provider => provider.ProviderType,
        StringComparer.OrdinalIgnoreCase);

    public IModelProvider GetRequiredProvider(string providerType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerType);
        if (providersByType.TryGetValue(providerType, out var provider)) return provider;
        provider = providersByType.Values.SingleOrDefault(value => value.CanHandle(providerType));
        return provider ?? throw new ModelProviderNotFoundException(providerType);
    }
}

public abstract class ModelProviderResolutionException(string message) : Exception(message);
public sealed class ModelProfileNotFoundException(string name) : ModelProviderResolutionException($"Model profile '{name}' was not found.");
public sealed class ModelDeploymentNotFoundException(string name) : ModelProviderResolutionException($"Model deployment '{name}' was not found.");
public sealed class ModelProviderConfigurationNotFoundException(string name) : ModelProviderResolutionException($"Model provider configuration '{name}' was not found.");
public sealed class ModelProviderAccessDeniedException()
    : ModelProviderResolutionException("The model provider dependency is unavailable in this context.");
public sealed class ModelProviderNotFoundException(string providerType) : ModelProviderResolutionException($"Model provider implementation '{providerType}' is not registered.");
public sealed class ModelProviderConfigurationException(string message) : ModelProviderResolutionException(message);
