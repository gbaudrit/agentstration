using Agentstration.DataSources.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;

namespace Agentstration.Infrastructure.Flows;

/// <summary>Time and binding policies for selecting a Knowledge acquisition.</summary>
internal static class KnowledgeInputFreshness
{
    internal static bool RequiresRefresh(string? acquisitionId, KnowledgeDataSourceBinding binding,
        DataSourceAcquisitionPolicy? policy, bool directOnly, DateTimeOffset? completedAt, TimeProvider clock)
    {
        if (!string.IsNullOrWhiteSpace(acquisitionId)) return false;
        if (directOnly) return true;
        if (policy is null) return KnowledgeFreshness.RequiresRefresh(binding, completedAt, clock);
        return completedAt is null || HasExpired(policy, completedAt.Value, clock);
    }

    internal static bool IsStale(KnowledgeDataSourceBinding binding, DataSourceAcquisitionPolicy? policy,
        bool directOnly, DateTimeOffset completedAt, TimeProvider clock)
    {
        if (directOnly) return false;
        return policy is null
            ? !KnowledgeFreshness.IsFresh(binding, completedAt, clock)
            : HasExpired(policy, completedAt, clock);
    }

    internal static bool AllowsFallback(bool directOnly, KnowledgeDataSourceBinding binding,
        DataSourceAcquisitionResource previous, TimeProvider clock) =>
        !directOnly && binding.AllowStaleOnRefreshFailure && previous.DirectResult is null
        && previous.CompletedAt is { } completed && binding.MaximumFallbackAge is { } maximum
        && clock.GetUtcNow() - completed <= maximum;

    internal static void ValidateFallback(KnowledgeDataSourceBinding binding, DataSourceDatasetProperties? dataset)
    {
        if (!binding.AllowStaleOnRefreshFailure && binding.MaximumFallbackAge is null) return;
        if (!binding.AllowStaleOnRefreshFailure || binding.MaximumFallbackAge is not { } maximum || maximum <= TimeSpan.Zero
            || maximum > TimeSpan.FromDays(3650) || dataset is { Retained: false }
            || dataset?.Lifecycle?.TimeToLive is { } ttl && maximum < ttl)
            throw new KnowledgeSourceValidationException("knowledge_source_fallback_invalid", "Stale fallback requires a retained input and a positive age ceiling at least as long as the Data Source TTL.");
    }

    private static bool HasExpired(DataSourceAcquisitionPolicy policy, DateTimeOffset completedAt, TimeProvider clock) =>
        policy.TimeToLive is { } ttl && clock.GetUtcNow() >= completedAt + ttl;
}
