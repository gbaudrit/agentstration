using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Models;
using Agentstration.Models.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Components.Pages;

public partial class BootstrapProfiles
{
    private string? infrastructureVariant;
    private long infrastructureRequest;
    private CancellationTokenSource? activeModelRead;
    private bool loadingInfrastructureModels;
    private bool infrastructureModelsUnavailable;
    private IReadOnlyDictionary<ModelLookup, IReadOnlyList<AvailableModelResponse>> infrastructureModels =
        new Dictionary<ModelLookup, IReadOnlyList<AvailableModelResponse>>();
    private readonly Dictionary<ModelSelectionKey, string> infrastructureSelections = [];

    private IReadOnlyList<BootstrapProfileSummary> InfrastructureProfiles => selectedProfiles.Select(Profile)
        .Where(profile => profile.Infrastructure is not null).ToArray();

    private bool UsesProfileWizard => packSelection is not null || InfrastructureProfiles.Count > 0
        || selectedProfiles.Count == 1 && Profile(selectedProfiles[0]).Scope == BootstrapProfileScope.Workspace;

    private IReadOnlyList<string> InfrastructureVariants
    {
        get
        {
            var profiles = InfrastructureProfiles;
            return profiles.Count == 0 ? [] : profiles[0].Infrastructure!.Variants
                .Where(candidate => profiles.All(profile => profile.Infrastructure!.Variants.Any(variant => variant.Name == candidate.Name)))
                .Select(variant => variant.Name).ToArray();
        }
    }

    private string? ActiveInfrastructureVariant => infrastructureVariant is { } variant
        && InfrastructureVariants.Contains(variant, StringComparer.Ordinal) ? variant : null;

    private bool TargetsReady => selectedProfiles.Count > 0 && selectedProfiles.All(name => Profile(name).Scope == BootstrapProfileScope.Instance
        || SelectedTarget(name) is not null || (packSelection?.Pack?.Imported is not null || Profile(name).BundledPackProfile is not null)
            && workspaceDestinations.ContainsKey(name));

    private bool BindingsReady => SelectedBindings.All(item =>
        !item.Binding.Required || !string.IsNullOrWhiteSpace(bindingTargets[BindingKey(item.Profile, item.Binding.Name)].Name));

    private IReadOnlyList<CreationWizardStep> PreparationSteps =>
    [
        new("destination", T("PlanTargets"), PreparationTargets) { IsComplete = TargetsReady },
        new("infrastructure", T("InfrastructureStep"), PreparationInfrastructure)
            { Visible = InfrastructureProfiles.Count > 0, IsComplete = InfrastructureReady },
        new("bindings", T("ResolveBindings"), PreparationBindings) { Visible = SelectedBindings.Count > 0, IsComplete = BindingsReady }
    ];

    private bool InfrastructureReady
    {
        get
        {
            if (InfrastructureProfiles.Count == 0) return true;
            if (ActiveInfrastructureVariant is not { } variant || loadingInfrastructureModels || infrastructureModelsUnavailable) return false;
            var groups = InfrastructureGroups(variant);
            return groups is not null && groups.All(group => CompatibleModels(group).Any(model => model.Name == SelectedModel(group)));
        }
    }

    private IReadOnlyList<ModelGroup>? InfrastructureGroups(string variant)
    {
        var groups = new List<ModelGroup>();
        foreach (var profile in InfrastructureProfiles)
        {
            var declarations = profile.Infrastructure!.Variants.Single(candidate => candidate.Name == variant).ModelRoles;
            var inputs = profile.InfrastructureModelInputs?.Where(input => input.Variant == variant).ToArray() ?? [];
            var scope = InfrastructureScope(profile.Name);
            if (scope is null || inputs.Length != declarations.Count
                || !inputs.Select(input => input.Role).ToHashSet().SetEquals(declarations.Select(declaration => declaration.Role)))
                return null;

            var target = workspaceDestinations.GetValueOrDefault(profile.Name)?.Target.WorkspaceName;
            foreach (var group in inputs.GroupBy(input =>
                (input.Configuration, FixedRole: input.Configuration is null ? input.Role : (BootstrapModelRole?)null)))
            {
                var input = group.First();
                if (group.Any(candidate => candidate.Provider != input.Provider || candidate.FixedModel != input.FixedModel)
                    || input.Provider.ScopeRef != ResourceScopeRef.Instance || input.Provider.Namespace is not { } providerNamespace)
                    return null;
                var lookup = new ModelLookup(providerNamespace, input.Provider.Name, scope.Value);
                var selection = new ModelSelectionKey(profile.Name, profile.Digest, variant, group.Key.Configuration, group.Key.FixedRole, lookup, target);
                groups.Add(new(selection, input.Configuration, input.FixedModel, group.ToArray()));
            }
        }
        return groups;
    }

    private ResourceScopeRef? InfrastructureScope(string profile)
    {
        if (Profile(profile).Scope == BootstrapProfileScope.Instance) return ResourceScopeRef.Instance;
        var target = SelectedTarget(profile)?.Target;
        if (target?.WorkspaceId is { } workspace) return ResourceScopeRef.Workspace(workspace);
        if (target?.TenantId is { } tenant) return ResourceScopeRef.Tenant(tenant);
        if (workspaceDestinations.GetValueOrDefault(profile) is { } destination
            && view?.Tenants.Any(tenant => tenant.Id == destination.TenantId) == true)
            return ResourceScopeRef.Tenant(destination.TenantId);
        return null;
    }

    private IEnumerable<AvailableModelResponse> CompatibleModels(ModelGroup group) =>
        infrastructureModels.GetValueOrDefault(group.Key.Lookup, [])
            .Where(model => (group.FixedModel is null || model.Name == group.FixedModel)
                && string.Equals(model.Status, "available", StringComparison.OrdinalIgnoreCase)
                && group.Roles.All(role => SupportsRole(model.Specification.Features, role)))
            .OrderBy(model => model.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(model => model.Name, StringComparer.Ordinal);

    private static bool SupportsRole(ModelFeatureSpecifications features, BootstrapInfrastructureModelInput role) => role.Role switch
    {
        BootstrapModelRole.ToolChat => features.Tools?.Support is ModelFeatureSupport.Native or ModelFeatureSupport.Emulated,
        BootstrapModelRole.JsonClassification => features.StructuredOutput?.Support is ModelFeatureSupport.Native or ModelFeatureSupport.Emulated,
        _ => false
    };

    private string SelectedModel(ModelGroup group) => group.FixedModel ?? infrastructureSelections.GetValueOrDefault(group.Key, string.Empty);

    private void SelectInfrastructureModel(ModelGroup group, string model)
    {
        if (group.Configuration is null || loadingInfrastructureModels) return;
        if (CompatibleModels(group).Any(candidate => candidate.Name == model)) infrastructureSelections[group.Key] = model;
        else infrastructureSelections.Remove(group.Key);
        preview = null;
        previewSelection = null;
    }

    private async Task SelectInfrastructureVariantAsync(string variant)
    {
        infrastructureVariant = InfrastructureVariants.Contains(variant, StringComparer.Ordinal) ? variant : null;
        preview = null;
        previewSelection = null;
        bindingOptions.Clear();
        await ReadInfrastructureModelsAsync();
        if (ActiveInfrastructureVariant is not null) await LoadBindingOptionsAsync();
    }

    private async Task ReadInfrastructureModelsAsync()
    {
        InvalidateInfrastructureModels();
        var request = infrastructureRequest;
        if (ActiveInfrastructureVariant is not { } variant || InfrastructureGroups(variant) is not { Count: > 0 } groups)
            return;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        activeModelRead = cancellation;
        loadingInfrastructureModels = true;
        try
        {
            var client = Services.GetRequiredService<IModelProvidersClient>();
            var available = new Dictionary<ModelLookup, IReadOnlyList<AvailableModelResponse>>();
            foreach (var lookup in groups.Select(group => group.Key.Lookup).Distinct())
            {
                if (request != infrastructureRequest || ActiveInfrastructureVariant != variant) return;
                available[lookup] = await client.GetProviderModelsAsync(lookup.Namespace, lookup.Name, lookup.Scope, cancellation.Token);
            }
            if (request != infrastructureRequest || ActiveInfrastructureVariant != variant
                || InfrastructureGroups(variant) is not { } current || !current.Select(group => group.Key).SequenceEqual(groups.Select(group => group.Key)))
                return;
            infrastructureModels = available;
            foreach (var group in groups.Where(group => group.Configuration is not null))
            {
                var choices = CompatibleModels(group).Select(model => model.Name).ToHashSet(StringComparer.Ordinal);
                if (choices.Contains(SelectedModel(group))) continue;
                infrastructureSelections.Remove(group.Key);
                var defaults = group.Roles.Select(role => role.DefaultModel).Distinct(StringComparer.Ordinal).ToArray();
                if (defaults is [string defaultModel] && choices.Contains(defaultModel)) infrastructureSelections[group.Key] = defaultModel;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (AgentstrationApiException)
        {
            if (request == infrastructureRequest) infrastructureModelsUnavailable = true;
        }
        catch (HttpRequestException)
        {
            if (request == infrastructureRequest) infrastructureModelsUnavailable = true;
        }
        finally
        {
            if (request == infrastructureRequest)
            {
                activeModelRead = null;
                loadingInfrastructureModels = false;
            }
        }
    }

    private Task InfrastructureStepReadyAsync(string step) =>
        step == "infrastructure" && ActiveInfrastructureVariant is not null ? ReadInfrastructureModelsAsync() : Task.CompletedTask;

    private void InvalidateInfrastructureModels()
    {
        ++infrastructureRequest;
        activeModelRead?.Cancel();
        activeModelRead = null;
        loadingInfrastructureModels = false;
        infrastructureModelsUnavailable = false;
        infrastructureModels = new Dictionary<ModelLookup, IReadOnlyList<AvailableModelResponse>>();
    }

    private void ResetInfrastructure()
    {
        infrastructureVariant = null;
        infrastructureSelections.Clear();
        InvalidateInfrastructureModels();
    }

    private IReadOnlyList<BootstrapConfigurationInput> OtherConfigurationInputs
    {
        get
        {
            if (preview is null) return [];
            if (ActiveInfrastructureVariant is not { } variant || InfrastructureGroups(variant) is not { } groups)
                return preview.Inputs;
            var roleInputs = groups.Select(group => (ApplicationProfileName(group.Key.Profile), group.Configuration)).ToHashSet();
            return preview.Inputs.Where(input => !roleInputs.Contains((input.Profile, input.Configuration))).ToArray();
        }
    }

    private void PreparationStepChanging(CreationWizardStepChange change)
    {
        if (change.To != "destination" && (!TargetsReady || change.To == "bindings" && !InfrastructureReady))
            change.Cancel = true;
    }

    private async Task FinishPreparationAsync(CreationWizardFinish finish)
    {
        await PreviewAsync();
        if (screen == BootstrapScreen.Prepare && !InfrastructureReady && InfrastructureProfiles.Count > 0)
            finish.ReturnToStepId = "infrastructure";
    }

    private BootstrapProfileSelection WithInfrastructure(BootstrapProfileSelection selection)
    {
        if (ActiveInfrastructureVariant is not { } variant || InfrastructureGroups(variant) is not { } groups) return selection;
        var inputs = groups.Where(group => group.Configuration is not null)
            .Select(group => new BootstrapInputSelection(ApplicationProfileName(group.Key.Profile), group.Configuration!, "literal",
                JsonSerializer.SerializeToElement(SelectedModel(group)))).ToArray();
        var keys = inputs.Select(input => (input.Profile, input.Configuration)).ToHashSet();
        return selection with
        {
            Variant = variant,
            Inputs = [.. (selection.Inputs ?? []).Where(input => !keys.Contains((input.Profile, input.Configuration))), .. inputs]
        };
    }

    private string ApplicationProfileName(string name) => Profile(name).BundledPackProfile ?? name;

    private sealed record ModelLookup(ResourceNamespace Namespace, string Name, ResourceScopeRef Scope);
    private sealed record ModelSelectionKey(string Profile, string Digest, string Variant, string? Configuration,
        BootstrapModelRole? FixedRole, ModelLookup Lookup, string? PlannedWorkspace);
    private sealed record ModelGroup(ModelSelectionKey Key, string? Configuration, string? FixedModel, IReadOnlyList<BootstrapInfrastructureModelInput> Roles);
}
