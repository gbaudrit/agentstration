using Agentstration.DataSources.Contracts;

namespace Agentstration.DataSources;

internal static class DataSourceTargetFreshness
{
    public static DataSourceDiscoveryResource? LatestSuccessful(Guid sourceUid, IEnumerable<DataSourceDiscoveryResource> discoveries) =>
        discoveries.Where(item => item.DataSourceUid == sourceUid && item.State == DataSourceDiscoveryState.Succeeded)
            .OrderByDescending(item => item.CompletedAt).FirstOrDefault();

    public static DataSourceAcquisitionTargetView Evaluate(DataSourceAcquisitionTargetResource target,
        DataSourceResource source, ResolvedDataSourceProfile profile, DataSourceDiscoveryResource? latest)
    {
        var reasons = new List<string>();
        if (target.DataSourceGeneration != source.Generation) reasons.Add("The Data Source changed after this target was promoted.");
        if (target.Profile.Uid != profile.Uid || target.Profile.Generation != profile.Generation
            || !string.Equals(target.Profile.Version, profile.Version, StringComparison.Ordinal)
            || !string.Equals(target.Profile.DefinitionHash, profile.DefinitionHash, StringComparison.Ordinal))
            reasons.Add("The active Data Source Profile revision changed after this target was promoted.");
        if (latest is not null && latest.Uid != target.DiscoveryUid)
            reasons.Add("A newer successful discovery exists; explicitly reconcile or promote a new target.");
        return new(target, reasons.Count != 0, reasons);
    }

    public static void EnsureCurrent(DataSourceAcquisitionTargetView view)
    {
        if (view.Stale)
            throw new DataSourceAcquisitionException("data_source_acquisition_target_stale", string.Join(' ', view.StalenessReasons));
    }
}
