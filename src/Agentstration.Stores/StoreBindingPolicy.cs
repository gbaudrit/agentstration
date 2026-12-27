using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.Stores;

public enum StoreVisibility { Private, Shared }
public enum StoreLifetime { Durable, Contextual }

public sealed record StoreBindingPolicy(StoreVisibility Visibility, StoreLifetime Lifetime,
    [property: JsonRequired] InitiatorIsolationMode Isolation,
    LogicalContextKind? ContextScope = null, StoreDeletionGuarantee MinimumRemoval = StoreDeletionGuarantee.None,
    DateTimeOffset? RetainUntil = null, bool RetireOnExpiry = false)
{
    internal bool IsExpired(DateTimeOffset now) => RetireOnExpiry && RetainUntil <= now;

    internal static StoreException Expired() =>
        new("store_retention_expired", "The Store retention period has ended. New uses are unavailable.", 409);
}

public sealed record StoreBindingResolutionContext(InstanceOwner Owner, Guid BindingUid,
    IReadOnlyList<LogicalContextIdentity> Contexts, InitiatorIdentity? Initiator, InitiatorRun? Occurrence);

public static class StoreBindingIdentity
{
    public static InstanceResolutionKey Resolve(InstallationUid installation, ResourceScopeRef scope, StoreBindingPolicy policy,
        StoreBindingResolutionContext admitted, ResourceNamespace owningNamespace = default)
    {
        if (installation.Value == Guid.Empty || admitted.Owner.Uid == Guid.Empty || string.IsNullOrWhiteSpace(admitted.Owner.Kind)
            || admitted.BindingUid == Guid.Empty || !Enum.IsDefined(policy.Visibility) || !Enum.IsDefined(policy.Lifetime)
            || !Enum.IsDefined(policy.Isolation) || !Enum.IsDefined(policy.MinimumRemoval)
            || policy.RetireOnExpiry && (policy.RetainUntil is null || policy.MinimumRemoval == StoreDeletionGuarantee.None)
            || (policy.Lifetime == StoreLifetime.Contextual) != (policy.ContextScope is not null))
            throw Invalid();
        LogicalContextIdentity? context = null;
        if (policy.ContextScope is { } kind)
        {
            var matches = admitted.Contexts.Where(candidate => candidate.Kind == kind).Distinct().Take(2).ToArray();
            if (!Enum.IsDefined(kind) || matches is not [{ Uid: var uid }] || uid == Guid.Empty)
                throw Invalid();
            context = matches[0];
        }

        var initiator = policy.Isolation == InitiatorIsolationMode.PerInitiatorIdentity ? admitted.Initiator : null;
        var occurrence = policy.Isolation == InitiatorIsolationMode.PerInitiatorRun ? admitted.Occurrence : null;
        if (policy.Isolation == InitiatorIsolationMode.PerInitiatorIdentity && (initiator is not { Uid: var identity }
                || identity == Guid.Empty || !Enum.IsDefined(initiator.Value.Kind))
            || policy.Isolation == InitiatorIsolationMode.PerInitiatorRun && (occurrence is not { Uid: var run }
                || run == Guid.Empty || !Enum.IsDefined(occurrence.Value.Kind)))
            throw Invalid();
        return new(installation, scope, owningNamespace, admitted.Owner, admitted.BindingUid, context, initiator, occurrence);
    }

    public static string AddressName(InstanceResolutionKey key) => "binding-" + Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(key, JsonSerializerOptions.Web)));

    private static StoreException Invalid() =>
        new("store_binding_identity_invalid", "The binding policy requires one verified owner, context and origin.");
}
