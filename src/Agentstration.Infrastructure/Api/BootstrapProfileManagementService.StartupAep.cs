using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.Web.Hosting;

internal sealed record BootstrapStartupAepBinding(string Name, string? Tool = null);
internal sealed record BootstrapStartupAepCatalogueStep(string Kind, string Name, string Release, string Version,
    string Digest, IReadOnlyList<BootstrapStartupAepBinding>? Bindings = null);
internal sealed record BootstrapStartupAepSelection(string ExtensionId, string Catalogue,
    IReadOnlyList<string> Tools, IReadOnlyList<BootstrapStartupAepCatalogueStep> Publications,
    Guid? InstanceId = null, IReadOnlyList<string>? InactiveTools = null);

public sealed partial class BootstrapProfileManagementService
{
    // These selections come from administrator-selected local startup files. A published catalogue
    // supplies declarations and MCP contracts, while the local file authorizes the named effects.
    internal async Task ApplyStartupAepAsync(BootstrapStartupAepSelection selection, ResourceScopeRef owner,
        BootstrapApplicationTarget? target, Guid actor, CancellationToken token)
    {
        if (planExtensionReferences is null || aepCatalogues is null)
            throw new DeclarativeBootstrapException("bootstrap_startup_aep_unavailable");
        var context = await ResolveTargetContextAsync(target, actor, token);
        var caller = context ?? new RequestContext(actor, target?.TenantId ?? Guid.Empty, Guid.Empty);
        BootstrapAepInstallationPin pin;
        BootstrapAepSelectionCatalogue catalogue;
        ResourceReference registered;
        using (scopes.PushSystem())
        {
            var requests = await store.ListExactAsync<AepEnrollmentRequestResource>(ResourceScopeRef.Instance,
                ExtensionKinds.AepEnrollmentRequest, 0, 1000, token);
            var matches = requests.Where(request => request.Value.Definition is { State: AepEnrollmentState.Available } definition
                && definition.ExtensionId == selection.ExtensionId && definition.TargetScopeRef == owner
                && (selection.InstanceId is null || definition.InstanceId == selection.InstanceId)).Take(2).ToArray();
            if (requests.Count == 1000 || matches is not [var enrollment])
                throw new DeclarativeBootstrapException("bootstrap_startup_aep_installation_unavailable");
            var installed = enrollment.Value.Definition;
            if (installed.RegistrationName is not { } name)
                throw new DeclarativeBootstrapException("bootstrap_startup_aep_installation_unavailable");
            registered = new(name, owner, ResourceNamespace.Default);
            var registration = await store.GetExactAsync<ExtensionRegistrationResource>(new(owner, ResourceNamespace.Default,
                ExtensionKinds.ExtensionRegistration, name), token);
            if (registration is not { Value.Definition.Enabled: true }
                || !BootstrapExtensionReferenceResolver.MatchesInstallation(installed, registration.Value))
                throw new DeclarativeBootstrapException("bootstrap_startup_aep_installation_unavailable");
            pin = new(installed.ExtensionId, installed.ExtensionVersion, installed.InstanceId,
                new(registration.Value.Uid, registration.Value.Generation, registration.ETag),
                new(enrollment.Value.Uid, enrollment.Value.Generation, enrollment.ETag));
        }
        using (PushStagedActorScope(owner, actor, context))
            catalogue = await aepCatalogues.BrowseSelectionAsync(new(target, selection.ExtensionId, pin.InstanceId), owner, caller, token);

        var scope = BootstrapAepToolMaterialization.ProfileScope(owner);
        foreach (var (tool, enable) in selection.Tools.Select(tool => (tool, true))
                     .Concat((selection.InactiveTools ?? []).Select(tool => (tool, false))))
        {
            var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 2)
            { MaterializeAepTool = new(pin, tool) { EnableOnCreate = enable } };
            await ApplyStartupAepStepAsync(new([], target) { DeclarativePlanOptions = options }, new { pin, tool, enable }, owner, actor, token);
        }

        foreach (var step in selection.Publications)
        {
            BootstrapVersionedComposition composition;
            if (step.Kind == "profile")
            {
                var matching = catalogue.Profiles.Where(value => value.Enrolled is { } profile && profile.Name == step.Name
                    && profile.Version == step.Version && profile.Digest == step.Digest && profile.Locale == "neutral"
                    && ExactCatalogue(profile.Catalogue, step)).Take(2).ToArray();
                if (matching is not [{ Enrolled: { } selected } choice]) throw StartupPublicationChanged(step);
                var summary = await GetAepProfileAsync(choice, actor, token);
                composition = new(BootstrapCompositionContract.Format, scope, [new(selected.Version, summary.Digest) { Aep = selected }], []);
            }
            else
            {
                var selected = catalogue.Units.Where(value => value.Aep is { } release && ExactCatalogue(release, step)
                    && value.Reference.Manifest.Kind == step.Kind && value.Reference.Manifest.Name == step.Name
                    && value.Reference.Manifest.Version == step.Version && value.Reference.Manifest.Locale == "neutral"
                    && value.ContentDigest == step.Digest).Take(2).ToArray();
                if (selected is not [var unit]) throw StartupPublicationChanged(step);
                var bindings = new List<ResourceManifestBindingSelection>();
                foreach (var binding in step.Bindings ?? [])
                {
                    var reference = registered;
                    var kind = ToolResourceKinds.ToolProvider;
                    if (binding.Tool is { } contribution)
                    {
                        using var actorScope = PushStagedActorScope(owner, actor, context);
                        reference = (await planExtensionReferences.ResolveContributionAsync(new()
                        {
                            ExtensionId = pin.ExtensionId,
                            InstanceId = pin.InstanceId,
                            Kind = ToolResourceKinds.Tool,
                            ContributionId = contribution
                        }, owner, token)).Reference;
                        kind = ToolResourceKinds.Tool;
                    }
                    if (reference.ScopeRef != owner || reference.Namespace is null) throw StartupPublicationChanged(step);
                    bindings.Add(new(binding.Name, new(Reference: new(owner, reference.Namespace.Value, kind, reference.Name))));
                }
                composition = new(BootstrapCompositionContract.Format, scope, [], [unit], [new(unit, bindings)]);
            }
            await ApplyStartupAepStepAsync(new([], target)
            {
                Composition = composition,
                DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, step.Kind == "profile" ? 16 : 1)
            }, new { pin, step }, owner, actor, token);
        }

        bool ExactCatalogue(BootstrapAepCataloguePin cataloguePin, BootstrapStartupAepCatalogueStep step) =>
            cataloguePin.Installation == pin && cataloguePin.Namespace == selection.Catalogue && cataloguePin.Version == step.Release;
    }

    private async Task ApplyStartupAepStepAsync(BootstrapProfileSelection selection, object key, ResourceScopeRef owner,
        Guid actor, CancellationToken token)
    {
        var requestId = new Guid(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { StartupCatalogue = key })).AsSpan(0, 16));
        var applicationId = DeclarativeApplicationId(owner, requestId);
        var address = new ScopedResourceAddress(owner, ResourceNamespace.Default, BootstrapKinds.BootstrapApplication, applicationId.ToString("N"));
        using var system = scopes.PushSystem();
        var application = (await store.GetExactAsync<BootstrapApplicationResource>(address, token))?.Value;
        if (application is null)
        {
            var preview = await PreviewAsync(selection, actor, token);
            var plan = preview.DeclarativePlan;
            if (!preview.CanApply || plan is null)
                throw new DeclarativeBootstrapException("bootstrap_startup_aep_plan_blocked: " + string.Join(", ",
                    preview.Resources.Where(resource => resource.Disposition is BootstrapResourceDisposition.Invalid or BootstrapResourceDisposition.Conflict)
                        .Select(resource => $"{resource.Kind}/{resource.Name} {resource.Message}")
                        .Concat(preview.Composition?.Dependencies?.Issues.Select(issue => $"{issue.Resource.Kind}/{issue.Resource.Name} {issue.Requirement} {issue.Code}") ?? [])
                        .Concat(plan?.Issues.Select(issue => issue.Code) ?? [])));
            application = await PersistDeclarativeApprovalAsync(owner, applicationId, requestId, null, selection, preview, plan,
                preview.Digest, actor, BootstrapApplicationSource.Startup, token);
        }
        if (application.Definition.Source != BootstrapApplicationSource.Startup || application.Definition.DeclarativeExecution is null)
            throw new DeclarativeBootstrapException("bootstrap_request_identity_conflict");
        await CompleteStartupAepApplicationAsync(application, async _ =>
            (await store.GetExactAsync<BootstrapApplicationResource>(address, token))?.Value, token);
    }

    private static DeclarativeBootstrapException StartupPublicationChanged(BootstrapStartupAepCatalogueStep step) =>
        new($"bootstrap_startup_aep_publication_changed: {step.Kind}/{step.Name}@{step.Version} in release {step.Release}");
}
