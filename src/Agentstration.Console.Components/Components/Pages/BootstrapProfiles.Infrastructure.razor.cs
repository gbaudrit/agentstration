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
    private readonly Dictionary<string, IReadOnlyList<BootstrapBindingTargetOption>> infrastructureProviders = new(StringComparer.Ordinal);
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

    private IReadOnlyList<(string Profile, BootstrapProfileBinding Binding)> OtherBindings => SelectedBindings
        .Where(item => Profile(item.Profile).InfrastructureModelInputs?.Any(input => input.ProviderBinding == item.Binding.Name) != true).ToArray();

    private IReadOnlyList<(string Profile, BootstrapProfileBinding Binding)> ProviderBindings(string variant) => SelectedBindings
        .Where(item => Profile(item.Profile).InfrastructureModelInputs?.Any(input => input.Variant == variant && input.ProviderBinding == item.Binding.Name) == true).ToArray();

    private bool ProviderBindingsReady(string variant) => ProviderBindings(variant).All(item =>
        bindingTargets[BindingKey(item.Profile, item.Binding.Name)].ScopeRef == ResourceScopeRef.Instance);

    private IReadOnlyList<CreationWizardStep> PreparationSteps =>
    [
        new("destination", T("PlanTargets"), PreparationTargets) { IsComplete = TargetsReady },
        new("infrastructure", T("InfrastructureStep"), PreparationInfrastructure)
            { Visible = InfrastructureProfiles.Count > 0, IsComplete = InfrastructureReady },
        new("bindings", T("ResolveBindings"), PreparationBindings) { Visible = OtherBindings.Count > 0, IsComplete = BindingsReady }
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
                var provider = input.Provider;
                if (input.ProviderBinding is { } binding && bindingTargets.TryGetValue(BindingKey(profile.Name, binding), out var selected)
                    && selected.ScopeRef == ResourceScopeRef.Instance && !string.IsNullOrWhiteSpace(selected.Name))
                    provider = new(selected.Name, selected.ScopeRef, new(selected.Namespace));
                if (group.Any(candidate => candidate.Provider != input.Provider || candidate.ProviderBinding != input.ProviderBinding || candidate.FixedModel != input.FixedModel)
                    || provider is not { ScopeRef: { } providerScope, Namespace: { } providerNamespace } || providerScope != ResourceScopeRef.Instance)
                    return null;
                var lookup = new ModelLookup(providerNamespace, provider.Name, scope.Value);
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
        await ReadInfrastructureModelsAsync(refreshProviders: true);
        if (ActiveInfrastructureVariant is not null) await LoadBindingOptionsAsync();
    }

    private async Task UpdateInfrastructureProviderAsync(string key, string value)
    {
        UpdateBindingTarget(key, new ChangeEventArgs { Value = value });
        previewSelection = null;
        await ReadInfrastructureModelsAsync();
    }

    private async Task ReadInfrastructureModelsAsync(bool refreshProviders = false)
    {
        InvalidateInfrastructureModels();
        var request = infrastructureRequest;
        if (ActiveInfrastructureVariant is not { } variant) return;

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        activeModelRead = cancellation;
        loadingInfrastructureModels = true;
        try
        {
            var client = Services.GetRequiredService<IModelProvidersClient>();
            if (refreshProviders)
            {
                infrastructureProviders.Clear();
                foreach (var group in ProviderBindings(variant).GroupBy(item => item.Profile))
                {
                    if (InfrastructureScope(group.Key) is not { } scope) continue;
                    var contribution = Profile(group.Key).Infrastructure!.Variants.Single(candidate => candidate.Name == variant).ProviderContributionId;
                    var providers = await client.GetModelProvidersAsync(scope, cancellation.Token);
                    if (request != infrastructureRequest || ActiveInfrastructureVariant != variant) return;
                    var options = providers.Where(provider => provider.ScopeRef == ResourceScopeRef.Instance
                            && (contribution is null || provider.Properties.ContributionId == contribution))
                        .Select(provider => new BootstrapBindingTargetOption(provider.Name, provider.Namespace,
                            provider.Properties.DisplayName, ScopeRef: provider.ScopeRef)).ToArray();
                    foreach (var item in group)
                    {
                        var key = BindingKey(item.Profile, item.Binding.Name);
                        infrastructureProviders[key] = options;
                        if (!options.Any(option => BindingTargetValue(option) == BindingTargetValue(bindingTargets[key])))
                            UpdateBindingTarget(key, new ChangeEventArgs { Value = string.Empty });
                    }
                }
            }
            if (InfrastructureGroups(variant) is not { Count: > 0 } groups) return;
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
        step == "infrastructure" && ActiveInfrastructureVariant is not null ? ReadInfrastructureModelsAsync(refreshProviders: true) : Task.CompletedTask;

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
        infrastructureProviders.Clear();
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
