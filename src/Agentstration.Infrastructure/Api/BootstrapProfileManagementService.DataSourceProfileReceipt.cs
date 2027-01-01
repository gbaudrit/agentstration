using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private async Task<BootstrapDeclarativeEffectReceipt?> AddDataSourceProfilePublicationAsync(
        BootstrapDeclarativeEffectReceipt receipt, ScopedResourceAddress address, CancellationToken cancellationToken)
    {
        if (address.Kind != DataSourceResourceKinds.DataSourceProfile) return receipt;

        // A draft write on its own does not prove that the profile was published and activated.
        var stored = await store.GetExactAsync<DataSourceProfileResource>(address, cancellationToken);
        if (receipt.Revision is not { } expected || stored is null || stored.Value.Uid != expected.Uid
            || stored.Value.Generation != expected.Generation || stored.ETag != expected.ETag
            || stored.Value.ScopeRef != address.ScopeRef || stored.Value.Address != address.Address
            || stored.Value.ActiveVersion is not { } version || version != stored.Value.Definition.Version)
            return null;

        var publicationAddress = new ScopedResourceAddress(address.ScopeRef, address.Namespace,
            DataSourceResourceKinds.DataSourceProfileRevision, DataSourceProfileService.RevisionName(address.Name, version));
        var publication = await store.GetExactAsync<DataSourceProfileRevisionResource>(publicationAddress, cancellationToken);
        if (publication is null || publication.Value.Uid == Guid.Empty || string.IsNullOrWhiteSpace(publication.ETag)
            || publication.Value.ScopeRef != address.ScopeRef || publication.Value.Address != publicationAddress.Address
            || publication.Value.ProfileUid != stored.Value.Uid || publication.Value.ProfileName != address.Name
            || publication.Value.Version != version || publication.Value.ProfileGeneration != stored.Value.Generation - 1
            || !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(stored.Value.Definition, JsonSerializerOptions.Web),
                JsonSerializer.SerializeToElement(publication.Value.Definition, JsonSerializerOptions.Web)))
            return null;

        return receipt with
        {
            DataSourceProfilePublication = new(publicationAddress,
                new(publication.Value.Uid, publication.Value.Generation, publication.ETag, version))
        };
    }
}
