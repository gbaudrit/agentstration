using System.Text.Json;
using Agentstration.SystemGraph;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Management.Tests;

public sealed partial class SystemGraphStreamTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExternalDeclarationsRequireBindingInspectionInBothStrictAndProgressiveReads(bool bindings)
    {
        var parent = Node("service");
        var endpoint = parent with { Id = "external-service:binding", State = "declared-external-service", ExternalService = new("https://public.invalid", "baseUrl") };
        var source = new Source([new([parent, endpoint], [new(parent.Id, endpoint.Id, "declared-external-service")])]);
        var access = new Access { Allowed = new(true, bindings) };
        var service = new SystemGraphQueryService([source], access, TimeProvider.System);
        var strict = await service.QueryAsync(new(), default);
        var frames = await Collect(service, new());
        Assert.AreEqual(bindings, strict.Nodes.Any(node => node.ExternalService is not null));
        Assert.AreEqual(bindings, frames.SelectMany(frame => frame.Nodes).Any(node => node.ExternalService is not null));
        if (!bindings)
        {
            Assert.DoesNotContain("public.invalid", JsonSerializer.Serialize(strict), StringComparison.Ordinal);
            Assert.DoesNotContain("public.invalid", JsonSerializer.Serialize(frames), StringComparison.Ordinal);
        }
    }
}
