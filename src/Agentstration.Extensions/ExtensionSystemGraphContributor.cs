using System.Runtime.CompilerServices;
using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Extensions;

public sealed class ExtensionSystemGraphContributor(IResourceStore resources) : ISystemGraphContributor
{
    public string Family => "extensions";
    public SystemGraphContributorCoverage Coverage => new(Family, ["registration-display-names"], ["provider-execution-availability"]);

    public async IAsyncEnumerable<SystemGraphContribution> ReadAsync(ResourceScopeRef scope, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var registration in ResourceSystemGraph.ReadAsync<ExtensionRegistrationResource>(resources, scope, ExtensionKinds.ExtensionRegistration, ct))
            yield return new([ResourceSystemGraph.Node(registration.Value) with { DisplayName = registration.Value.Definition.DisplayName }], []);
    }
}
