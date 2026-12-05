using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Secrets.Abstractions;

public enum SecretValueStatus { Configured, Missing, Unavailable, VaultUnavailable }

public sealed class SecretValue : IDisposable
{
    private byte[]? value;
    public SecretValue(ReadOnlySpan<byte> value) => this.value = value.ToArray();
    public ReadOnlyMemory<byte> AccessValue() => value ?? throw new ObjectDisposedException(nameof(SecretValue));
    public override string ToString() => "[REDACTED]";
    public void Dispose()
    {
        if (value is null) return;
        CryptographicOperations.ZeroMemory(value);
        value = null;
    }
}

public sealed class ResolvedSecret(ResourceAddress secret, ResourceAddress vault, SecretValue value) : IDisposable
{
    public ResourceAddress Secret { get; } = secret;
    public ResourceAddress Vault { get; } = vault;
    public SecretValue Value { get; } = value;
    public override string ToString() => "[REDACTED]";
    public void Dispose() => Value.Dispose();
}

public sealed record SecretReference(ResourceAddress Address, ResourceScopeRef? ScopeRef = null);
public sealed record SecretBinding(string RequirementId, SecretReference Secret);
public sealed record SecretResolutionContext(ResourceScopeRef ConsumerScopeRef, ResourceAddress Consumer)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string? DestinationOrigin { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RequireDestinationBinding { get; init; }
}
public sealed record SecretVaultContext(ResourceScopeRef ScopeRef, ResourceAddress Vault, IReadOnlyDictionary<string, JsonElement> Options);

public interface ISecretResolver
{
    Task<ResolvedSecret?> ResolveAsync(SecretReference secret, SecretResolutionContext context, CancellationToken cancellationToken = default);
}

public interface ISecretAccessAuthorizer
{
    Task<SecretValueStatus> GetAuthorizedStatusAsync(SecretReference secret, SecretResolutionContext context, CancellationToken cancellationToken = default);
}

public sealed record SecretCapabilityContext(
    ScopedResourceAddress ExtensionRegistration,
    string ExtensionId,
    ScopedResourceAddress Consumer,
    string RequirementId,
    string ExecutionId)
{
    public string? DestinationOrigin { get; init; }
}

public sealed class SecretCapabilityHandle(string value)
{
    public string RevealForTransport() => value;
    public override string ToString() => "[REDACTED]";
}

public interface ISecretCapabilityService
{
    Task<SecretCapabilityHandle> IssueAsync(
        SecretCapabilityContext context,
        SecretBinding binding,
        IReadOnlyCollection<string> declaredRequirements,
        CancellationToken lifetimeToken,
        CancellationToken cancellationToken = default);

    Task<ResolvedSecret> RedeemAsync(
        string token,
        SecretCapabilityContext context,
        CancellationToken cancellationToken = default);

    Task<ResolvedSecret> RedeemAsync(
        string token,
        string extensionId,
        string requirementId,
        string executionId,
        CancellationToken cancellationToken = default);

    void Revoke(SecretCapabilityHandle handle);
    void RevokeExecution(SecretCapabilityContext context);
    int PruneExpired();
}

public sealed class SecretCapabilityException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public interface ISecretVaultProvider
{
    string ProviderType { get; }
    Task<string> GetHealthAsync(SecretVaultContext context, CancellationToken cancellationToken = default) => Task.FromResult("available");
    Task<SecretValueStatus> GetStatusAsync(SecretVaultContext context, string key, CancellationToken cancellationToken = default);
    Task<SecretValue?> GetAsync(SecretVaultContext context, string key, CancellationToken cancellationToken = default);
    Task SetAsync(SecretVaultContext context, string key, SecretValue value, CancellationToken cancellationToken = default);
    Task DeleteAsync(SecretVaultContext context, string key, CancellationToken cancellationToken = default);
}

public interface IMasterKeyProvider
{
    ValueTask<byte[]> GetKeyAsync(CancellationToken cancellationToken = default);
}

public sealed record SecretVaultInitializationResult(bool Created, string KeyFilePath);

public interface ISecretVaultInitializer
{
    string ProviderType { get; }
    Task<SecretVaultInitializationResult> InitializeAsync(SecretVaultContext context, CancellationToken cancellationToken = default);
}

public interface IMasterKeyInitializer
{
    Task<SecretVaultInitializationResult> InitializeAsync(CancellationToken cancellationToken = default);
}

public class SecretResolutionException(string message) : Exception(message);
public sealed class SecretVaultUnavailableException(string providerType) : SecretResolutionException($"Secret vault provider '{providerType}' is unavailable.");
public sealed class SecretAccessDeniedException(ResourceAddress secret) : SecretResolutionException($"Secret '{secret}' is outside the execution context.");
