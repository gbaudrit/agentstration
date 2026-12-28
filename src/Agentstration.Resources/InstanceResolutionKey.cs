namespace Agentstration.Resources;

public enum InitiatorKind { User, Trigger, Service, System }
public enum InitiatorIsolationMode { None, PerInitiatorIdentity, PerInitiatorRun }
public enum LogicalContextKind { Interaction, Work, FlowRun, RuntimeRun }

public readonly record struct InitiatorIdentity(InitiatorKind Kind, Guid Uid);
public readonly record struct InitiatorRun(InitiatorKind Kind, Guid Uid);
public readonly record struct LogicalContextIdentity(LogicalContextKind Kind, Guid Uid);
public readonly record struct InstanceOwner(string Kind, Guid Uid);

public sealed record InstanceResolutionKey(InstallationUid Installation, ResourceScopeRef OwningScope, ResourceNamespace OwningNamespace,
    InstanceOwner FunctionalOwner, Guid BindingUid, LogicalContextIdentity? Context,
    InitiatorIdentity? InitiatorIdentity, InitiatorRun? InitiatorRun);
