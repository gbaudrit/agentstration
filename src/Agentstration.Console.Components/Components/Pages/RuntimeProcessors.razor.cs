using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Web.Console;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Agentstration.Web.Components.Pages;

public sealed class RuntimeProcessorsStrings;

public partial class RuntimeProcessors
{
    private const string DraftKey = "_draft";
    private const string SelectionKey = "_selection";
    private const string EffectiveRuleKey = "_effective";
    private const string ListUrl = "/settings/runtime-processors";
    private readonly ResourceSectionState sectionState = new();
    private readonly HashSet<string> testSelection = new(StringComparer.Ordinal);

    [Parameter] public string? RuleId { get; set; }
    private string? loadedRuleId;
    private CancellationTokenSource lifetime = new();
    private ReferencePolicySnapshot? snapshot;
    private ReferencePolicyLayer local = new();
    private ResourceLoadState load = new(ResourceLoadStatus.Loading);
    private CollectionQuery query = new();
    private string? scopeKey, notice, simulationNotice;
    private bool creating, showSettings, testing, busy, dirty, json;
    private string id = "", name = "", pattern = "", testId = "";
    private ClearableText? sampleInput;
    private int sampleVersion;
    private int resultVersion;
    private DotNetObjectReference<RuntimeProcessors>? sampleObserver;
    private int priority;
    private ReferenceOrigin origin = ReferenceOrigin.ToolResults;
    private ReferencePresentation fieldPresentation, binding;
    private EffectiveReferenceRule? selected;
    private ReferenceRuleDefinition? draftTest;
    private ReferenceSimulationResult? result;

    private string T(string key) => Localizer[key];
    private bool MayWrite => Context.HasPermission(AuthorizationPermissions.ResourcesWrite)
        && snapshot?.Scope.Value == Context.Current?.SelectedScopeRef;
    private static readonly ReferenceProcessingLimit[] ProcessingLimits = Enum.GetValues<ReferenceProcessingLimit>();
    private bool HasDraft => selected is not null && dirty;
    private bool CanChangeDefinition => MayWrite && (creating || selected is { Rule.Retired: false } rule
        && local.Rules.Any(definition => definition.Id == rule.Rule.Id));
    private ResourceReadOnlyReason? ReadOnlyReason => !MayWrite ? ResourceReadOnlyReason.InsufficientPermissions
        : selected?.Rule.Retired == true ? ResourceReadOnlyReason.Managed : null;
    private ResourceLoadState DetailLoad => load.Status == ResourceLoadStatus.Ready && selected is null
        ? new(ResourceLoadStatus.NotFound) : load;
    private IReadOnlyList<ResourceNavigationItem> RuleSections => [new("execution", T("Execution"), "player-play")];
    private string SavedYaml => selected is null ? "" : ResourceManifestSerializer.ToYaml(new
    {
        Rule = selected.Rule,
        Policy = snapshot!.Local.Policies.SingleOrDefault(policy => policy.RuleId == selected.Rule.Id)
    });

    private string CollectionUrl => ResourceOwnershipContext.PreserveNavigation(ListUrl, Services);
    private string DetailUrl(string ruleId, string section = "overview") =>
        ResourceOwnershipContext.PreserveNavigation($"{ListUrl}/{Uri.EscapeDataString(ruleId)}", Services) + "#" + section;

    private IReadOnlyList<EffectiveReferenceRule> VisibleRules => snapshot is null ? [] : string.IsNullOrWhiteSpace(query.Search)
        ? snapshot.Rules
        : snapshot.Rules.Where(rule => rule.Rule.Id.Contains(query.Search.Trim(), StringComparison.OrdinalIgnoreCase)
            || rule.Rule.DisplayName.Contains(query.Search.Trim(), StringComparison.CurrentCultureIgnoreCase)).ToArray();

    private void ChangeQuery(CollectionQuery value) => query = value;

    private sealed record RuleSetting(string Label, string Value);

    private IReadOnlyList<RuleSetting> SavedSettings => selected is not { } rule ? [] :
    [
        new(T("Priority"), rule.Rule.Priority.ToString(System.Globalization.CultureInfo.CurrentCulture)),
        new(T("Pattern"), rule.Rule.Pattern),
        new(T("Activation"), Decision(rule.Activation)),
        .. rule.Contexts.Select(pair => new RuleSetting(T(pair.Key.ToString()), Decision(pair.Value)))
    ];
    private bool Locked(ResourceScopeRef? owner) => owner.HasValue && owner != snapshot?.Scope;
    private string ProcessorName(string key) => key == "references" ? T("References") : key;
    private string ScopeName(ResourceScopeRef owner) => owner.Kind switch
    {
        ResourceScopeKind.Workspace => Context.Current?.WorkspaceDisplayName ?? T("Workspace"),
        ResourceScopeKind.Tenant => Context.Current?.TenantDisplayName ?? T("Tenant"),
        _ => T("Instance")
    };

    private string Decision(ReferenceDecision status) => status.Owner is { } owner
        ? $"{T(status.Enabled ? "On" : "Off")} · {T(status.Reason)} · {ScopeName(owner)}{(Locked(owner) ? " · " + T("Locked") : "")}"
        : T(status.Reason);

    protected override async Task OnInitializedAsync()
    {
        await Context.EnsureLoadedAsync(lifetime.Token);
        Context.Changed += Changed;
        await LoadAsync();
    }

    protected override void OnParametersSet()
    {
        if (loadedRuleId == RuleId) return;
        loadedRuleId = RuleId;
        CloseDialog();
        UseRule();
    }

    private string ScopeKey => $"{Context.Current?.UserId:D}|{Context.Current?.SelectedScopeRef}";
    private void Changed() => _ = InvokeAsync(async () =>
    {
        if (scopeKey == ScopeKey && Context.Error == null && Context.HasPermission(AuthorizationPermissions.ResourcesRead)) return;
        lifetime.Cancel();
        lifetime.Dispose();
        lifetime = new();
        snapshot = null;
        query = new();
        local = new();
        selected = null;
        busy = dirty = creating = showSettings = false;
        id = name = pattern = "";
        ClearTest();
        StateHasChanged();
        await LoadAsync();
        StateHasChanged();
    });

    private async Task LoadAsync()
    {
        if (busy) return;
        if (dirty || creating) { notice = "Pending"; return; }
        scopeKey = ScopeKey;
        if (Context.Error != null || !Context.HasPermission(AuthorizationPermissions.ResourcesRead))
        {
            load = new(ResourceLoadStatus.Forbidden);
            snapshot = null;
            return;
        }
        load = new(snapshot == null ? ResourceLoadStatus.Loading : ResourceLoadStatus.Refreshing) { HasContent = snapshot != null };
        await ExecuteAsync(async ct =>
        {
            var next = await Client.ReadAsync(ct);
            ct.ThrowIfCancellationRequested();
            Use(next);
        });
        if (notice != null) load = new(ResourceLoadStatus.Failed) { HasContent = snapshot != null };
    }

    private void Use(ReferencePolicySnapshot next)
    {
        if (next.Scope.Value != Context.Current?.SelectedScopeRef) throw new HttpRequestException();
        snapshot = next;
        local = next.Local;
        dirty = false;
        UseRule(resetMode: false);
        ClearResult();
        load = new(ResourceLoadStatus.Ready) { HasContent = true };
    }

    private async Task ExecuteAsync(Func<CancellationToken, Task> work, Action<string>? reportError = null)
    {
        if (busy) return;
        var token = lifetime.Token;
        notice = null;
        busy = true;
        try { await work(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (JSDisconnectedException) { }
        catch (Exception ex) when (ex is AgentstrationApiException or HttpRequestException or OperationCanceledException or JSException)
        {
            if (!token.IsCancellationRequested)
            {
                var error = (ex as AgentstrationApiException)?.ProblemCode switch
                {
                    "revision_conflict" => "Conflict",
                    "invalid_pattern" or "empty_match" => "InvalidPattern",
                    "invalid_definition" or "immutable_id" or "duplicate_id" or "invalid_rule_target" => "InvalidDefinition",
                    "locked_policy" or "required_context" or "locked_order" => "Blocked",
                    "invalid_json" => "InvalidJson",
                    "empty_input" => "EmptyInput",
                    "match_limit" or "input_limit" or "match_timeout" => "Limit",
                    "invalid_limits" => "InvalidLimits",
                    _ when ex is AgentstrationApiException { StatusCode: System.Net.HttpStatusCode.RequestEntityTooLarge } => "Limit",
                    _ => "Error"
                };
                if (reportError is null) notice = error;
                else reportError(error);
            }
        }
        finally { if (!token.IsCancellationRequested) busy = false; }
    }

    private void Discard()
    {
        local = snapshot!.Local;
        dirty = false;
        draftTest = null;
        if (testId == DraftKey) testId = selected?.Rule.Id ?? "";
        ApplyDefinition(selected);
        ClearResult();
        notice = null;
    }

    private void ApplyDefinition(EffectiveReferenceRule? rule)
    {
        id = rule?.Rule.Id ?? "";
        name = rule?.Rule.DisplayName ?? "";
        pattern = rule?.Rule.Pattern ?? "";
        priority = rule?.Rule.Priority ?? 100;
    }

    private void UseRule(bool resetMode = true)
    {
        var next = snapshot?.Rules.SingleOrDefault(rule => rule.Rule.Id == RuleId);
        if (resetMode || selected?.Rule.Id != next?.Rule.Id) testId = next?.Rule.Id ?? "";
        selected = next;
        ApplyDefinition(selected);
    }

    private void OpenSettings()
    {
        notice = null;
        showSettings = true;
    }

    private void CreateRule()
    {
        notice = null;
        ApplyDefinition(null);
        creating = true;
    }

    private void CloseDialog()
    {
        creating = showSettings = false;
        if (snapshot != null) Discard();
        ClearTest();
        notice = null;
    }

    private void DefinitionChanged()
    {
        if (selected is not null) dirty = true;
        draftTest = null;
        if (testId == DraftKey) testId = selected?.Rule.Id ?? "";
        ClearResult();
    }

    private ReferenceProcessorPolicy LocalProcessor(string key) =>
        local.Processors.SingleOrDefault(p => p.Id == key) ?? new(key);
    private ReferenceRulePolicy LocalRule(string key) => local.Policies.SingleOrDefault(p => p.RuleId == key) ?? new(key);

    private string LocalChoice(string target, ReferenceOrigin? source, bool processor)
    {
        var policy = LocalRule(target);
        var config = LocalProcessor(target);
        var contexts = processor ? config.Contexts : policy.Contexts;
        bool? choice = source is { } key ? contexts?.TryGetValue(key, out var included) == true ? included : null
            : processor ? config.Enabled : policy.Enabled;
        return choice == null ? "" : choice == true ? "true" : "false";
    }

    private void SetOrder(string key, int? order)
    {
        var edit = LocalProcessor(key) with { Order = order };
        local = local with { Processors = [.. local.Processors.Where(p => p.Id != key), edit] };
        dirty = true;
    }

    private void ChangeChoice(string key, ReferenceOrigin? originKey, bool processor, string? raw)
    {
        bool? choice = bool.TryParse(raw, out var value) ? value : null;
        var config = LocalProcessor(key);
        var policy = LocalRule(key);
        var enabled = processor ? config.Enabled : policy.Enabled;
        var contexts = (processor ? config.Contexts : policy.Contexts)?.ToDictionary() ?? [];
        if (originKey is { } source)
        {
            if (choice.HasValue) contexts[source] = choice.Value;
            else contexts.Remove(source);
        }
        else enabled = choice;
        if (processor)
            local = local with { Processors = [.. local.Processors.Where(p => p.Id != key), config with { Enabled = enabled, Contexts = contexts }] };
        else
            local = local with { Policies = [.. local.Policies.Where(p => p.RuleId != key), new(key, enabled, contexts)] };
        dirty = true;
    }

    private ReferenceRuleDefinition Draft() => new(id, name, pattern, priority);
    private async Task SaveRuleAsync()
    {
        if (!MayWrite || selected?.Rule.Retired == true) return;
        if (!CanChangeDefinition) { await SaveAsync(); return; }
        if (creating && snapshot!.Rules.Any(rule => rule.Rule.Id == id))
        {
            notice = "InvalidDefinition";
            return;
        }
        var newId = creating ? id : null;
        await SubmitAsync(local with { Rules = [.. local.Rules.Where(rule => rule.Id != id), Draft()] });
        if (notice != "Saved") return;
        draftTest = null;
        if (testId == DraftKey) testId = selected?.Rule.Id ?? "";
        if (newId is not null)
        {
            creating = false;
            Navigation.NavigateTo(DetailUrl(newId));
        }
    }

    private int? GetLocalLimit(ReferenceProcessingLimit key) =>
        local.LimitOverrides.TryGetValue(key, out var value) ? value : null;

    private void SetLocalLimit(ReferenceProcessingLimit key, int? value)
    {
        var overrides = new Dictionary<ReferenceProcessingLimit, int>(local.LimitOverrides);
        if (value is { } number) overrides[key] = number;
        else overrides.Remove(key);
        local = local with { LimitOverrides = overrides };
        dirty = true;
    }

    private bool LimitsValid => snapshot is { } policy && local.LimitOverrides.All(pair =>
        ReferenceProcessingLimits.IsValid(pair.Key, pair.Value) && pair.Value <= policy.MaximumLimits.Get(pair.Key));

    private Task SaveAsync() => SubmitAsync(local);

    // Issuance takes effect immediately, independently of unsaved settings in the dialog.
    private async Task ToggleAsync(bool enabled)
    {
        if (snapshot is not { Scope.Kind: ResourceScopeKind.Instance } current || !MayWrite || busy) return;
        var pending = local;
        var hadDraft = dirty;
        await SubmitAsync(current.Local with { IssuanceEnabled = enabled });
        if (notice == "Saved" && hadDraft)
        {
            local = pending with { IssuanceEnabled = enabled };
            dirty = true;
        }
    }

    private Task SubmitAsync(ReferencePolicyLayer proposed) => ExecuteAsync(async ct =>
    {
        if (!MayWrite || snapshot == null) return;
        var next = await Client.WriteAsync(new(snapshot.Scope, snapshot.Revision, proposed), ct);
        ct.ThrowIfCancellationRequested();
        Use(next);
        notice = "Saved";
    });

    private bool IsEffectiveTest => testId is "" or SelectionKey or EffectiveRuleKey;

    private void ClearResult()
    {
        resultVersion++;
        result = null;
        simulationNotice = null;
    }

    [JSInvokable]
    public Task InvalidateSimulationAsync(int version) => InvokeAsync(() =>
    {
        if (version != resultVersion) return;
        ClearResult();
        StateHasChanged();
    });

    private void OpenTest()
    {
        ClearTest();
        notice = null;
        testing = true;
    }

    private void TestDraft()
    {
        draftTest = Draft();
        testId = DraftKey;
        notice = null;
        ClearResult();
    }

    private void SelectTestRule(string ruleId, bool included)
    {
        if (included) testSelection.Add(ruleId);
        else testSelection.Remove(ruleId);
        ClearResult();
    }

    private Task SimulateAsync()
    {
        if (busy) return Task.CompletedTask;
        ClearResult();
        var route = RuleId;
        var version = resultVersion;

        bool IsCurrent() => RuleId == route && version == resultVersion;

        return ExecuteAsync(async ct =>
        {
            var sample = await ReadSampleAsync(version, ct);
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent()) return;
            if (sample is null) { simulationNotice = "Limit"; return; }
            if (string.IsNullOrWhiteSpace(sample)) { simulationNotice = "EmptyInput"; return; }
            var request = new ReferenceSimulationRequest(snapshot!.Scope, sample, origin, json,
                IsEffectiveTest || testId == DraftKey ? null : testId, testId == DraftKey ? draftTest : null, fieldPresentation, binding)
            {
                SelectedRuleIds = testId switch
                {
                    SelectionKey => testSelection.Order(StringComparer.Ordinal).ToArray(),
                    EffectiveRuleKey when selected is not null => [selected.Rule.Id],
                    _ => null
                }
            };
            var report = await Client.SimulateAsync(request, ct);
            ct.ThrowIfCancellationRequested();
            if (!IsCurrent()) return;
            if (report.Revision != snapshot.Revision) { simulationNotice = "Conflict"; return; }
            result = report;
        }, error =>
        {
            if (IsCurrent()) simulationNotice = error;
        });
    }

    internal sealed record SampleTransfer(IJSStreamReference? Content);

    private async Task<string?> ReadSampleAsync(int version, CancellationToken ct)
    {
        var maximumLength = snapshot!.Limits.MaximumInputLength;
        var maxBytes = maximumLength * 3L;
        await using var module = await JS.InvokeAsync<IJSObjectReference>("import", ct,
            "./_content/Agentstration.Console.Components/reference-simulation.js");
        var transfer = await module.InvokeAsync<SampleTransfer?>("readReferenceSample", ct,
            sampleInput!.Element, maximumLength, sampleObserver ??= DotNetObjectReference.Create(this), version);
        if (transfer is null) return null;
        await using var sample = transfer.Content;
        if (sample is null || sample.Length == 0) return string.Empty;
        if (sample.Length > maxBytes) return null;
        using var reader = new StreamReader(await sample.OpenReadStreamAsync(maxBytes, ct), detectEncodingFromByteOrderMarks: false);
        return await reader.ReadToEndAsync(ct);
    }

    private void ResetSample()
    {
        sampleVersion++;
        json = false;
        origin = ReferenceOrigin.ToolResults;
        fieldPresentation = binding = ReferencePresentation.Auto;
        notice = null;
        ClearResult();
    }

    private void ClearTest()
    {
        ResetSample();
        testId = selected?.Rule.Id ?? "";
        testing = false;
        draftTest = null;
        testSelection.Clear();
    }

    public void Dispose()
    {
        Context.Changed -= Changed;
        sampleObserver?.Dispose();
        GC.SuppressFinalize(this);
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
