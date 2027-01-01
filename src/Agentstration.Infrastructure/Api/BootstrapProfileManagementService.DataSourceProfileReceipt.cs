using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private Task<BootstrapDeclarativeEffectReceipt?> AddNativePublicationAsync(
        BootstrapDeclarativeEffectReceipt receipt, ScopedResourceAddress address, CancellationToken cancellationToken) =>
        address.Kind == ToolResourceKinds.ToolSet
            ? AddToolSetPublicationAsync(receipt, address, cancellationToken)
            : AddDataSourceProfilePublicationAsync(receipt, address, cancellationToken);

    private async Task<BootstrapDeclarativeEffectReceipt?> AddToolSetPublicationAsync(
        BootstrapDeclarativeEffectReceipt receipt, ScopedResourceAddress address, CancellationToken cancellationToken)
    {
        var draft = await store.GetExactAsync<ToolSetResource>(address, cancellationToken);
        if (receipt.Revision is not { } expected || draft is null || draft.Value.Uid != expected.Uid
            || draft.Value.Generation != expected.Generation || draft.ETag != expected.ETag)
            return null;
        if (!draft.Value.Definition.Publish) return receipt;

        var version = draft.Value.Definition.Version;
        var publicationAddress = new ScopedResourceAddress(address.ScopeRef, address.Namespace,
            ToolResourceKinds.ToolSetVersion, ToolSetService.VersionResourceName(address.Name, version));
        var publication = await store.GetExactAsync<ToolSetVersionResource>(publicationAddress, cancellationToken);
        if (publication is null || publication.Value.Uid == Guid.Empty || string.IsNullOrWhiteSpace(publication.ETag)
            || publication.Value.ToolSetUid != draft.Value.Uid || publication.Value.ToolSetName != address.Name
            || publication.Value.ToolSetGeneration != draft.Value.Generation || publication.Value.Version != version)
            return null;

        return receipt with
        {
            ToolSetPublication = new(publicationAddress,
                new(publication.Value.Uid, publication.Value.Generation, publication.ETag, version))
        };
    }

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
