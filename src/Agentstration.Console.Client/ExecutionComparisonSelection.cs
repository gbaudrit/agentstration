using Agentstration.Api.Contracts;
using Agentstration.Web.Components.State;

namespace Agentstration.Web.Console;

public sealed record ComparisonRunOption(ExecutionComparisonReference Reference, string Name, string? Version, DateTimeOffset CreatedAt, long? TotalTokens = null, bool TokensPartial = false)
{
    public string? Label { get; init; }
}

public sealed class ExecutionComparisonSelection
{
    public const int MaxLabelLength = 100;
    private readonly List<ComparisonRunOption> runs = [];
    private (Guid User, string Scope)? context;
    public IReadOnlyList<ComparisonRunOption> Runs => runs;
    public ExecutionComparisonReference? Baseline { get; private set; }

    public void SetContext(ConsoleContextSnapshot? snapshot)
    {
        (Guid User, string Scope)? next = snapshot is null ? null : (snapshot.UserId, snapshot.SelectedScopeRef);
        if (context == next) return;
        context = next;
        Clear();
    }

    public bool Add(ComparisonRunOption option)
    {
        if (option.Reference.ScopeRef != context?.Scope || runs.Count >= ExecutionComparisonRequest.MaxRuns
            || runs.Any(run => run.Reference == option.Reference)) return false;
        runs.Add(option);
        Baseline ??= option.Reference;
        return true;
    }

    public void Remove(ExecutionComparisonReference reference)
    {
        runs.RemoveAll(run => run.Reference == reference);
        if (Baseline == reference) Baseline = runs.FirstOrDefault()?.Reference;
    }

    public void SetLabel(ExecutionComparisonReference reference, string? value)
    {
        var index = runs.FindIndex(run => run.Reference == reference);
        var label = value?.Trim() ?? "";
        if (index >= 0 && label.Length <= MaxLabelLength)
            runs[index] = runs[index] with { Label = label.Length > 0 ? label : null };
    }

    public void SetBaseline(int index)
    {
        if (index >= 0 && index < runs.Count) Baseline = runs[index].Reference;
    }

    public void Clear()
    {
        runs.Clear();
        Baseline = null;
    }
}
