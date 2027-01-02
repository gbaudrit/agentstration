using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.Infrastructure.Bootstrap;

internal sealed class BootstrapDerivedEffectFailedException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

internal interface IBootstrapDerivedEffect
{
    Task<BootstrapDerivedEffectReceipt?> ObserveAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, string actionKey, bool retained, CancellationToken cancellationToken);

    Task<bool> CanContinueAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation,
        string actionKey, CancellationToken cancellationToken);
}
