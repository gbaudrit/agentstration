using System.Text.Json.Serialization;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;

namespace Agentstration.Bootstrap.Contracts;

public interface IBootstrapVersionHistory
{
    Task<IReadOnlyList<AppliedBootstrapProfile>> ListProfilesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<AppliedBootstrapVersion>> ListVersionsAsync(string profileId, CancellationToken cancellationToken);
    Task<IReadOnlyList<ScopedBootstrapApplication>> ListHistoryAsync(ResourceScopeRef scope, string profileId, string version,
        CancellationToken cancellationToken);
    Task<ScopedBootstrapApplication?> GetAsync(ResourceScopeRef scope, Guid id, CancellationToken cancellationToken);
    Task<IReadOnlyList<ScopedBootstrapApplication>> FindDeclarationsAsync(ResourceScopeRef scope,
        BootstrapHistoryLink link, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ScopedBootstrapApplication>>([]);
}

public sealed record AppliedBootstrapProfile(string Id, string Name, string DisplayName, BootstrapProfileScope Scope);

public sealed record AppliedBootstrapVersion(string ProfileId, string Version, BootstrapProfileScope Scope, string Digest,
    DateTimeOffset RegisteredAt, BootstrapSourceProvenance? Source)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapProfileRevisionEvidence? Composition { get; init; }
}

public sealed record ScopedBootstrapApplication(
    Guid Id, Guid CorrelationId, ResourceScopeRef Scope, BootstrapApplicationSource Source,
    DateTimeOffset StartedAt, DateTimeOffset? CompletedAt, BootstrapApplicationStatus Status,
    IReadOnlyList<AppliedBootstrapVersion> Versions, IReadOnlyList<BootstrapBindingSelection> Bindings,
    IReadOnlyList<BootstrapAppliedResource> Resources)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BootstrapDeclarationHistory? Declaration { get; init; }
}

public sealed record BootstrapHistoryLink(Guid? ResourceUid = null, Guid? ExtensionRegistrationUid = null);

public sealed record BootstrapDeclarationHistory(string Fingerprint, Guid Actor, BootstrapDeclarativeSelectionMode Mode,
    BootstrapDeclarativePlanTarget Target, string? Variant, IReadOnlyList<BootstrapDeclarationEffect> Effects,
    Guid? SupersedesApplicationId = null);

public sealed record BootstrapDeclarationEffect(BootstrapDeclarativePlanAction Action, BootstrapDeclarativeStepState State,
    BootstrapDeclarativeEffectReceipt? Receipt, int Attempts, string? Code, DateTimeOffset? CompletedAt);
