namespace Agentstration.Resources;

public readonly record struct InstallationUid(Guid Value);

public interface IInstallationIdentity
{
    Task<InstallationUid> ReadAsync(CancellationToken cancellationToken);
}
