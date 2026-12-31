using Agentstration.ResourceManagement.Contracts;
using Agentstration.Sources.Contracts;

namespace Agentstration.Bootstrap.Contracts;

public interface IBootstrapProfileApiService
{
    Task<BootstrapProfileFiles> GetFilesAsync(BootstrapProfileFilesRequest request, Guid actorPrincipalId, CancellationToken cancellationToken);
    Task<BootstrapManagementView> GetAsync(Guid actorPrincipalId, CancellationToken cancellationToken);
    Task<BootstrapCompositionPreview> PreviewAsync(BootstrapProfileSelection selection, Guid actorPrincipalId, CancellationToken cancellationToken);
    Task<IReadOnlyList<AppliedBootstrapVersion>> RegisterCompositionAsync(BootstrapProfileSelection selection,
        Guid actorPrincipalId, CancellationToken cancellationToken);
    Task<BootstrapProfileSummary> GetSourceProfileAsync(BootstrapSourceProfileSelection selection, Guid actorPrincipalId, CancellationToken cancellationToken);
    Task<BootstrapAepSelectionCatalogue> BrowseAepCatalogueAsync(BootstrapAepCatalogueBrowseRequest request, Guid actorPrincipalId,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<bool> CancelAepCatalogueAsync(BootstrapAepCatalogueCancellation request, Guid actorPrincipalId,
        CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<BootstrapProfileSummary> GetAepProfileAsync(BootstrapAepProfilePreviewRequest request, Guid actorPrincipalId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
    Task<BootstrapProfileSummary> GetPackProfileAsync(BootstrapPinnedProfile selection, Guid actorPrincipalId, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
    Task<IReadOnlyList<BootstrapBindingTargetOption>> GetBindingTargetsAsync(
        BootstrapApplicationTarget? target,
        BootstrapBindingTargetKind targetKind,
        IReadOnlyList<string> profiles,
        Guid actorPrincipalId,
        CancellationToken cancellationToken,
        BootstrapSourceProfileSelection? source = null, string? variant = null);
    Task<IReadOnlyList<BootstrapBindingTargetOption>> GetPlanBindingTargetsAsync(BootstrapBindingTargetsRequest request, Guid actorPrincipalId, CancellationToken cancellationToken);
    Task<BootstrapApplicationResource?> GetApplicationAsync(string applicationId, Guid actorPrincipalId, CancellationToken cancellationToken);
    Task<BootstrapApplicationResource?> CancelAsync(string applicationId, Guid actorPrincipalId, CancellationToken cancellationToken);
    Task<BootstrapApplicationResource?> ResumeDeclarativeAsync(string applicationId, BootstrapDeclarativeResumeRequest request,
        Guid actorPrincipalId, CancellationToken cancellationToken) => Task.FromResult<BootstrapApplicationResource?>(null);
    Task<BootstrapApplicationResource> StartAsync(ApplyBootstrapProfilesRequest request, Guid actorPrincipalId, CancellationToken cancellationToken);
    Task<BootstrapApplicationResource> ApplyAsync(BootstrapProfileSelection selection, string expectedDigest, Guid actorPrincipalId, CancellationToken cancellationToken);
}
