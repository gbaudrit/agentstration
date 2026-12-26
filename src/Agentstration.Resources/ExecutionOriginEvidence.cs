using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Agentstration.Resources;

public sealed record ExecutionDelegationEvidence(Guid TokenUid, Guid WorkspaceUid, IReadOnlyList<string> PermissionCeiling);

public sealed record ExecutionOriginEvidence(InitiatorIdentity Identity, InitiatorRun Occurrence,
    IReadOnlyList<LogicalContextIdentity> Contexts, ExecutionDelegationEvidence? Delegation = null)
{
    public static ExecutionOriginEvidence User(Guid principal, string root, LogicalContextKind scope) =>
        new(new(InitiatorKind.User, principal), new(InitiatorKind.User, Coordinates(root)), [new(scope, Coordinates(root))]);

    public static Guid Coordinates(string value) => Guid.TryParse(value, out var guid) && guid != Guid.Empty
        ? guid : new(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));

    public bool IsValid => Identity.Uid != Guid.Empty && Occurrence.Uid != Guid.Empty && Enum.IsDefined(Identity.Kind)
        && Identity.Kind == Occurrence.Kind && Contexts is { Count: <= 16 }
        && Contexts.All(context => context.Uid != Guid.Empty && Enum.IsDefined(context.Kind));

    public static bool SameInvocation(ExecutionOriginEvidence? admitted, ExecutionOriginEvidence? caller) =>
        admitted is null ? caller is null : caller is not null
            && admitted.Identity == caller.Identity && admitted.Occurrence == caller.Occurrence
            && admitted.Contexts.SequenceEqual(caller.Contexts)
            && (admitted.Delegation is null ? caller.Delegation is null : caller.Delegation is { } current
                && current.TokenUid == admitted.Delegation.TokenUid && current.WorkspaceUid == admitted.Delegation.WorkspaceUid
                && current.PermissionCeiling.SequenceEqual(admitted.Delegation.PermissionCeiling, StringComparer.Ordinal));

    public ExecutionOriginEvidence WithContext(LogicalContextKind kind, string? coordinate)
    {
        if (string.IsNullOrWhiteSpace(coordinate)) return this;
        var selected = new LogicalContextIdentity(kind, Coordinates(coordinate));
        return Contexts.Contains(selected) ? this : this with { Contexts = [.. Contexts, selected] };
    }

    public ExecutionOriginEvidence WithCurrentContext(LogicalContextKind kind, string coordinate) =>
        this with { Contexts = [.. Contexts.Where(context => context.Kind != kind), new(kind, Coordinates(coordinate))] };
}

public interface IExecutionOriginRecord
{
    ExecutionOriginEvidence? VerifiedOrigin { get; set; }
}

/// <summary>Includes the internal origin evidence only when persisting an execution record.</summary>
public static class ExecutionOriginPersistence
{
    public static JsonSerializerOptions Options()
    {
        var resolver = new DefaultJsonTypeInfoResolver();
        resolver.Modifiers.Add(type =>
        {
            if (type.Kind != JsonTypeInfoKind.Object || !typeof(IExecutionOriginRecord).IsAssignableFrom(type.Type)) return;
            var omitted = type.Properties.SingleOrDefault(property => property.Name == "verifiedOrigin");
            if (omitted is not null) type.Properties.Remove(omitted);
            var property = type.CreateJsonPropertyInfo(typeof(ExecutionOriginEvidence), "verifiedOrigin");
            property.Get = value => ((IExecutionOriginRecord)value).VerifiedOrigin;
            property.Set = (value, evidence) => ((IExecutionOriginRecord)value).VerifiedOrigin = (ExecutionOriginEvidence?)evidence;
            property.ShouldSerialize = (_, value) => value is not null;
            type.Properties.Add(property);
        });
        resolver.Modifiers.Add(type =>
        {
            if (type.Kind != JsonTypeInfoKind.Object || !typeof(IExecutionCausalEvidenceRecord).IsAssignableFrom(type.Type)) return;
            var omitted = type.Properties.SingleOrDefault(property => property.Name == "causalEvidence");
            if (omitted is not null) type.Properties.Remove(omitted);
            var property = type.CreateJsonPropertyInfo(typeof(ExecutionCausalEvidence), "causalEvidence");
            property.Get = value => ((IExecutionCausalEvidenceRecord)value).CausalEvidence;
            property.Set = (value, evidence) => ((IExecutionCausalEvidenceRecord)value).CausalEvidence = (ExecutionCausalEvidence?)evidence;
            property.ShouldSerialize = (_, value) => value is not null;
            type.Properties.Add(property);
        });
        return new(JsonSerializerDefaults.Web) { TypeInfoResolver = resolver };
    }
}
