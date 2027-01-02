using Agentstration.Bootstrap.Contracts;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.Components.Pages;

public partial class BootstrapProfiles
{
    [SupplyParameterFromQuery(Name = "packProfile")] public string? PackProfileLink { get; set; }
    private BootstrapPinnedProfile? packSelection;
    private BootstrapProfileSummary? packProfile;
    private string? loadedPackLink;

    private string PackCatalogueHref => ResourceOwnershipContext.PreserveNavigation(packSelection?.Pack is { } pack
        ? pack.Build is { } build ? PackProfileNavigation.ForBuild(build, pack.Selection.Archive)
            : PackProfileNavigation.ForRetained(pack.Selection.Archive.Identity, pack.Selection.Archive.Version)
        : PackProfileNavigation.RetainedPath, Services);

    private string ProfilePreparationDescription => packProfile is { } profile
        ? $"{profile.DisplayName} · {T("ProfileVersion")} {profile.Version}" : T("Description");

    private async Task LoadPackSelectionAsync()
    {
        if (loadedPackLink == PackProfileLink && packProfile is not null) return;
        var link = loadedPackLink = PackProfileLink;
        ResetInfrastructure();
        packSelection = null;
        packProfile = null;
        sourceSelection = null;
        sourceProfile = null;
        selectedProfiles.Clear();
        selectedRevisions.Clear();
        targetChoices.Clear();
        workspaceDestinations.Clear();
        bindingTargets.Clear();
        bindingOptions.Clear();
        inputSelections = [];
        preview = null;
        previewSelection = null;
        if (link is null) return;
        var selection = PackProfileNavigation.Read(link);
        if (selection is null || TrySourceSelection() is not null)
        {
            error = T("PackProfileUnavailable");
            return;
        }
        var profile = await Client.GetPackProfileAsync(selection, lifetime.Token);
        if (link != PackProfileLink || link != loadedPackLink) return;
        if (profile.Version != selection.Version || profile.Digest != selection.Digest)
        {
            error = T("PackProfileUnavailable");
            return;
        }
        packSelection = selection;
        packProfile = profile;
        selectedProfiles.Add(profile.Name);
        selectedRevisions.Add(profile.Name, profile);
        SyncBindings();
        await LoadBindingOptionsAsync();
    }

    private BootstrapProfileSelection SelectPinnedProfile(BootstrapProfileSummary profile, BootstrapPinnedProfile pin)
    {
        var target = SelectedTarget(profile.Name)?.Target;
        var planned = workspaceDestinations.GetValueOrDefault(profile.Name);
        var applicationProfile = profile.BundledPackProfile ?? profile.Name;
        var bindings = Bindings().Select(binding => binding with { Profile = applicationProfile }).ToArray();
        return new([], target, bindings, Inputs: inputSelections.Where(input => input.Profile == applicationProfile).ToArray())
        {
            Composition = new(BootstrapCompositionContract.Format, profile.Scope, [pin], []),
            DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 512,
                planned?.Target.WorkspaceName is { } name ? new(planned.TenantId, name, planned.DisplayName) : null)
        };
    }
}
