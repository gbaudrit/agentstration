using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;

namespace Agentstration.Sources;

internal static class SourceChannelOptionAdoption
{
    internal static async Task ValidateAsync(IAepOptionSetLifecycle? optionLifecycle, IResourceReferenceResolver references,
        SourceProviderResource provider, IReadOnlyList<SourceChannelDefinition> channels, CancellationToken cancellationToken)
    {
        if (optionLifecycle is null || channels.Count == 0) return;
        var owner = provider.ScopeRef ?? throw new InvalidOperationException($"Resource '{provider.Address}' has no ownership scope.");
        var extension = await references.ResolveAsync<ExtensionRegistrationResource>(provider.Definition.Extension,
            provider.Namespace, ExtensionKinds.ExtensionRegistration, owner, cancellationToken);
        if (extension is null) return;

        foreach (var channel in channels)
        {
            var pin = channel.Configuration;
            ResourceLifecycleSnapshot? lifecycle;
            try
            {
                lifecycle = await optionLifecycle.FindAsync(extension.Value.Uid, "source-provider",
                    provider.Definition.ContributionId, ExtensionOptionScopes.SourceChannel, pin.OptionSet,
                    pin.Version, pin.SchemaDigest, cancellationToken);
            }
            catch (ResourceLifecycleException exception)
            {
                throw new SourceValidationException(exception.Code, exception.Message);
            }
            if (lifecycle?.State.IsListed == false)
                throw new SourceValidationException("source_channel_option_version_unlisted",
                    $"Channel '{channel.Name}' option set '{pin.OptionSet}' version '{pin.Version}' is unlisted for new use.");
        }
    }
}
