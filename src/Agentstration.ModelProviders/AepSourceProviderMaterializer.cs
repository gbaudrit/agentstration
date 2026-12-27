using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Sources.Contracts;

namespace Agentstration.ModelProviders;

public sealed class AepSourceProviderMaterializer(IHttpClientFactory httpClients, ISecretResolver? secrets = null,
    IRequestContextScopeFactory? requestScopes = null, IExtensionConfigurationSynchronizer? configurationSynchronizer = null,
    AepDescriptorDiscovery? descriptorDiscovery = null) : ISourceProviderMaterializer
{
    public async Task<ResolvedSourceRevision> ResolveAsync(
        SourceProviderInvocation invocation,
        CancellationToken cancellationToken)
    {
        try
        {
            if (configurationSynchronizer is not null && !string.IsNullOrWhiteSpace(invocation.ExtensionName))
                await configurationSynchronizer.EnsureAsync(new ResourceReference(invocation.ExtensionName, invocation.ExtensionScopeRef), invocation.Namespace, cancellationToken);
            var result = await Client(invocation).ResolveAsync(
                new(Map(invocation.Configuration)), cancellationToken);
            return new(result.Revision, new(result.Integrity.Algorithm, result.Integrity.Digest));
        }
        catch (AepProtocolException exception)
        {
            throw new SourceRetrievalException(exception.Code, exception.Message, exception);
        }
    }

    public async Task<MaterializedSourceRevision> MaterializeAsync(
        SourceProviderInvocation invocation,
        string revision,
        SourceMaterializationLimits limits,
        CancellationToken cancellationToken)
    {
        try
        {
            if (configurationSynchronizer is not null && !string.IsNullOrWhiteSpace(invocation.ExtensionName))
                await configurationSynchronizer.EnsureAsync(new ResourceReference(invocation.ExtensionName, invocation.ExtensionScopeRef), invocation.Namespace, cancellationToken);
            var result = await Client(invocation).MaterializeAsync(new(
                Map(invocation.Configuration),
                revision,
                new(limits.MaxArchiveBytes, limits.MaxEntries, limits.MaxExpandedBytes, limits.TimeoutSeconds)), cancellationToken);
            return new(
                result.Revision,
                result.Archive.MediaType,
                result.Archive.Content,
                result.Archive.ExpandedBytes,
                result.Archive.EntryCount,
                new(result.Archive.Integrity.Algorithm, result.Archive.Integrity.Digest));
        }
        catch (AepProtocolException exception)
        {
            throw new SourceRetrievalException(exception.Code, exception.Message, exception);
        }
    }

    private AepSourceProviderClient Client(SourceProviderInvocation invocation)
    {
        var http = httpClients.CreateClient("agentstration-aep");
        if (http.BaseAddress != invocation.Endpoint) http.BaseAddress = invocation.Endpoint;
        return new AepClient(
            http,
            AepExtensionCredentials.Create(
                invocation.AuthenticationMode,
                invocation.Credential,
                invocation.Namespace,
                invocation.ExtensionScopeRef,
                invocation.ExtensionName,
                secrets, requestScopes),
            expectedExtensionId: invocation.ExpectedExtensionId, descriptorDiscovery: descriptorDiscovery).CreateSourceProvider(invocation.ContributionId);
    }

    private static AepVersionedOptions Map(SourceChannelConfiguration configuration) =>
        new(configuration.OptionSet, configuration.Version, configuration.SchemaDigest, configuration.Values.Clone());
}
