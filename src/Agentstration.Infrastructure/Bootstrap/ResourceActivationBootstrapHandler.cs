using System.Text.Json;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed class ResourceActivationBootstrapHandler(BootstrapAdministrationResources resources,
    ResourceCollectionAdministrationService administration, ResourceRelatedAccessService related,
    IResourceOperationalStateStore states, IResourceCollectionRuleStore rules,
    IResourceGovernanceContext governance, IResourceIdentityCatalog identities) : IBootstrapResourceHandler
{
    public string Kind => "ResourceActivation";
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;
    public bool IsAdministration(BootstrapResourceDocument resource) => true;

    public async Task<string?> GetFingerprintAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation, CancellationToken cancellationToken)
    {
        RequireAdministrativeInput();
        var definition = Read(resource);
        var identity = await resources.ResolveAsync(definition.Resource, BootstrapExtensionReferencePreparation.ConsumerScope(operation), cancellationToken);
        return await resources.FingerprintAsync(identity, definition.Selection is not null, cancellationToken);
    }

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken cancellationToken)
    {
        RequireAdministrativeInput();
        var definition = Read(resource);
        var identity = await resources.ResolveAsync(definition.Resource, BootstrapExtensionReferencePreparation.ConsumerScope(operation), cancellationToken);
        var key = identity.Uid + (definition.Selection is null ? ":self" : ":related");
        if (planning.Contains(Kind, key)) throw BootstrapAdministrationResources.Invalid("Several activation declarations select the same exact target.");
        planning.Register(Kind, key);
        IReadOnlyList<ResourceRelatedAccessItem> members;
        bool exists;
        if (definition.Selection is not null)
        {
            var snapshot = await related.GetAsync(identity.Uid, cancellationToken);
            members = snapshot.Resources.Where(value => value.CanActivate).ToArray();
            exists = (await rules.GetAsync(identity, cancellationToken))?.Rule.Enabled is not null;
        }
        else
        {
            if (identities is not IResourceAccessGraphReader reader || await reader.GetAccessGraphAsync(identity.Uid, cancellationToken) is not { } graph
                || graph.Describe(identity.Uid).Enabled is null)
                throw BootstrapAdministrationResources.Invalid("The selected resource is not administratively activatable; composition-only ToolSets select their members.");
            members = [];
            exists = await states.GetAsync(identity, cancellationToken) is not null;
        }
        var disposition = exists ? BootstrapResourceDisposition.Skip : BootstrapResourceDisposition.Create;
        return new(disposition, members.Select(value => new BootstrapResourcePlanDetail(value.Resource.Kind, value.Name,
            value.OperationalETag is not null ? BootstrapResourceDisposition.Skip : disposition,
            definition.Enabled == true ? "bootstrap_feature_enabled" : "bootstrap_feature_disabled")
        { Reference = new(value.Name, value.Resource.OwnerScopeRef, value.Resource.Namespace) }).ToArray());
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken cancellationToken)
    {
        RequireAdministrativeInput();
        var definition = Read(resource);
        var identity = await resources.ResolveAsync(definition.Resource, BootstrapExtensionReferencePreparation.ConsumerScope(operation), cancellationToken);
        var current = await resources.ReviewAsync(identity, definition.Selection is not null, cancellationToken);
        if (operation.ReviewedFingerprint is { } reviewed && reviewed != current.Fingerprint)
            throw new ResourceConcurrencyException("The reviewed activation inventory changed.");
        return await administration.InitializeActivationAsync(identity, definition.Selection is not null, definition.IncludeFuture, definition.Enabled!.Value, current.Snapshot?.MembershipToken, cancellationToken)
            ? BootstrapResourceApplyResult.Created : BootstrapResourceApplyResult.Skipped;
    }

    internal static BootstrapActivationDefinition Read(BootstrapResourceDocument resource)
    {
        var definition = resource.Definition.Deserialize<BootstrapActivationDefinition>(BootstrapAdministrationResources.JsonOptions)
            ?? throw BootstrapAdministrationResources.Invalid("An activation definition is required.");
        if (definition.Resource is null || definition.Enabled is null || definition.Selection is { Related: not "all" }
            || definition.IncludeFuture && definition.Selection is null)
            throw BootstrapAdministrationResources.Invalid("Activation requires a resource, an explicit enabled value and either self selection or related: all.");
        return definition;
    }
    private void RequireAdministrativeInput()
    {
        if (governance.Current is { } authority && (authority.IsManaged || authority.Origin.Kind != ResourceOriginKind.User))
            throw BootstrapAdministrationResources.Invalid("Activation requires local administrative Bootstrap input; managed bundles cannot declare it.");
    }
}
