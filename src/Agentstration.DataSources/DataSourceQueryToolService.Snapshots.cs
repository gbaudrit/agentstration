using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.DataSources;

public sealed partial class DataSourceQueryToolService
{
    private static string SnapshotDescription(DataSourceSnapshotTool offer, string displayName)
    {
        if (offer.Discovery)
            return "List authorized Snapshot metadata for " + displayName
                + " by publication date. Use request.cursor alone for the next page. Discovery never reads content.";
        var selection = offer.FixedSnapshotId is not null ? "The reviewed Snapshot and member are fixed."
            : offer.Current && offer.Exact ? "Omit request.snapshotId for Current, or select an exact Snapshot."
            : offer.Current ? "Uses Current for the admitted invocation." : "Choose request.snapshotId.";
        return $"Read {displayName} from a retained Knowledge Snapshot. {selection} Continue with request.cursor only.";
    }

    public async Task<(DataSourceSnapshotPolicy Policy, DataSourceSnapshotTool Offer, SnapshotAdmission Admission)?>
        SnapshotAdmissionAsync(ToolResource tool, string? admitted, CancellationToken ct)
    {
        ToolDefinitionVersionResource? publication;
        using (scopes.PushSystem()) publication = await ReadToolPublicationAsync(tool, ct);
        if (publication?.Definition is not RelayToolDefinitionProperties relay) return null;
        var values = relay.Bindings.OfType<LiteralToolArgumentBinding>().ToArray();
        if (values.SingleOrDefault(b => b.Path == "/offer") is not { } literal) return null;
        var offer = literal.Value.Deserialize<DataSourceSnapshotTool>(Json);
        var reference = values.SingleOrDefault(b => b.Path == "/query")?.Value.Deserialize<DataSourceQueryReference>(Json);
        if (offer is null || reference?.Version is null || offer.Name != publication.DefinitionName || offer.Version != relay.Version)
            throw DataSourceQueryService.Error("data_source_query_snapshot_tool");
        var version = await queries.ResolveAsync(reference, ct);
        if (version.Definition.Snapshot is not { } policy
            || version.ContractDigest != values.SingleOrDefault(b => b.Path == "/contract")?.Value.GetString())
            throw DataSourceQueryService.Error("data_source_query_snapshot_tool");
        DataSourceQueryService.ValidateSnapshotTool(policy, offer);
        var grant = await queries.AdmitSnapshotAsync(version, offer, admitted, ct);
        return (policy, offer, grant);
    }
}
