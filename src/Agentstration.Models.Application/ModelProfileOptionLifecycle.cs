using Agentstration.Aep.Abstractions;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.Models;

internal static class ModelProfileOptionLifecycle
{
    internal static async Task<bool> IsUnlistedAsync(IAepOptionSetLifecycle? lifecycle, ModelProviderConfiguration provider,
        string optionSet, string version, string schemaDigest, CancellationToken cancellationToken)
    {
        if (lifecycle is null || provider.ExtensionRegistrationUid is not { } registrationUid) return false;
        var state = await lifecycle.FindAsync(registrationUid, AepContributionKinds.ModelProvider, provider.ContributionId,
            ExtensionOptionScopes.ModelProfile, optionSet, version, schemaDigest, cancellationToken);
        return state?.State.IsListed == false;
    }
}
