using Agentstration.Aep.Abstractions;
using Agentstration.Extensions.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.ConnectedServices;
using Agentstration.Infrastructure.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

internal static class LegacyOpenApiStoreFixture
{
    public static async Task SeedAsync(IServiceProvider services, ExtensionRegistrationResource registration,
        AepManifest manifest, IReadOnlyList<string> connectedServiceFlows, CancellationToken cancellationToken)
    {
        var bundle = HistoricalOpenApiBundle.Create();
        await ActivatorUtilities.CreateInstance<AepEnrollmentToolProvisioner>(services)
            .ProvisionAsync(registration, manifest, cancellationToken, bundle.RequiredTools);
        var bundleSeed = ActivatorUtilities.CreateInstance<AepEnrollmentBundleProvisioner>(services);
        await bundleSeed.ProvisionAsync(registration, manifest, bundle, cancellationToken);
        await bundleSeed.ProvisionAsync(registration, manifest, new("openapi-connected-services",
            "OpenAPI Connected Service operations", "1.0.0", connectedServiceFlows, RequiredTools: []), cancellationToken);
        await ActivatorUtilities.CreateInstance<AepEnrollmentConnectedServiceOperationTypeProvisioner>(services)
            .ProvisionAsync(registration, manifest, cancellationToken);
        await ActivatorUtilities.CreateInstance<AepEnrollmentConnectedServiceTypeProvisioner>(services)
            .ProvisionAsync(registration, manifest, cancellationToken);
    }
}
