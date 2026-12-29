using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Web.Console;

namespace Agentstration.Web.Components.Pages;

public sealed class RuntimeProcessorsStrings;

public partial class RuntimeProcessors
{
    private const string DraftKey = "_draft";
    private CancellationTokenSource lifetime = new();
    private ReferencePolicySnapshot? snapshot;
    private ReferencePolicyLayer local = new();
    private ResourceLoadState load = new(ResourceLoadStatus.Loading);
    private string? scopeKey, notice;
    private bool editing, testing, busy, dirty, json;
    private string id = "", name = "", pattern = "", testId = "", sample = "";
    private int priority;
    private ReferenceOrigin origin = ReferenceOrigin.ToolResults;
    private ReferencePresentation field, binding;
    private EffectiveReferenceRule? selected;
    private ReferenceRuleDefinition? draftTest;
    private ReferenceSimulationResult? result;

    private string T(string key) => Localizer[key];
    private bool MayWrite => Context.HasPermission(AuthorizationPermissions.ResourcesWrite)
        && snapshot?.Scope.Value == Context.Current?.SelectedScopeRef;
    private bool CanChangeDefinition => selected == null || local.Rules.Any(r => r.Id == selected.Rule.Id);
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

    private string ScopeKey => $"{Context.Current?.UserId:D}|{Context.Current?.SelectedScopeRef}";
    private void Changed() => _ = InvokeAsync(async () =>
    {
        if (scopeKey == ScopeKey && Context.Error == null && Context.HasPermission(AuthorizationPermissions.ResourcesRead)) return;
        lifetime.Cancel();
        lifetime.Dispose();
        lifetime = new();
        snapshot = null;
        local = new();
        selected = null;
        busy = dirty = editing = false;
        id = name = pattern = "";
        ResetTest();
        StateHasChanged();
        await LoadAsync();
        StateHasChanged();
    });

    private async Task LoadAsync()
    {
        if (busy) return;
        if (dirty || editing) { notice = "Pending"; return; }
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
        editing = dirty = false;
        ClearResult();
        load = new(ResourceLoadStatus.Ready) { HasContent = true };
    }

    private async Task ExecuteAsync(Func<CancellationToken, Task> work)
    {
        if (busy) return;
        var token = lifetime.Token;
        notice = null;
        busy = true;
        try { await work(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is AgentstrationApiException or HttpRequestException or OperationCanceledException)
        {
            if (!token.IsCancellationRequested)
                notice = (ex as AgentstrationApiException)?.ProblemCode switch
                {
                    "revision_conflict" => "Conflict",
                    "invalid_pattern" or "empty_match" => "InvalidPattern",
                    "invalid_definition" or "immutable_id" or "duplicate_id" => "InvalidDefinition",
                    "locked_policy" or "required_context" or "locked_order" => "Blocked",
                    "invalid_json" => "InvalidJson",
                    "empty_input" => "EmptyInput",
                    "match_limit" or "input_limit" or "match_timeout" => "Limit",
                    _ => "Error"
                };
        }
        finally { if (!token.IsCancellationRequested) busy = false; }
    }

    private void Discard()
    {
        local = snapshot!.Local;
        dirty = editing = false;
        notice = null;
    }

    private void Edit(EffectiveReferenceRule? rule)
    {
        selected = rule;
        id = rule?.Rule.Id ?? "";
        name = rule?.Rule.DisplayName ?? "";
        pattern = rule?.Rule.Pattern ?? "";
        priority = rule?.Rule.Priority ?? 100;
        editing = true;
        notice = null;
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

    private void SetOrder(string key, string? value)
    {
        var edit = LocalProcessor(key) with { Order = int.TryParse(value, out var order) ? order : null };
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
    private Task SaveRuleAsync()
    {
        if (CanChangeDefinition)
        {
            if (selected == null && snapshot!.Rules.Any(r => r.Rule.Id == id))
            {
                notice = "InvalidDefinition";
                return Task.CompletedTask;
            }
            return SubmitAsync(local with { Rules = [.. local.Rules.Where(r => r.Id != id), Draft()] });
        }
        return SaveAsync();
    }

    private Task SaveAsync() => SubmitAsync(local);

    private Task ToggleAsync()
    {
        if (editing || dirty) { notice = "Pending"; return Task.CompletedTask; }
        return SubmitAsync(local with { IssuanceEnabled = !snapshot!.IssuanceEnabled });
    }

    private Task SubmitAsync(ReferencePolicyLayer proposed) => ExecuteAsync(async ct =>
    {
        if (!MayWrite || snapshot == null) return;
        var next = await Client.WriteAsync(new(snapshot.Scope, snapshot.Revision, proposed), ct);
        ct.ThrowIfCancellationRequested();
        Use(next);
        notice = "Saved";
    });

    private void ClearResult() => result = null;
    private void OpenTest(string? ruleId)
    {
        testing = true;
        result = null;
        testId = ruleId ?? "";
        notice = null;
    }

    private void TestDraft()
    {
        draftTest = Draft();
        OpenTest(DraftKey);
    }

    private Task SimulateAsync() => ExecuteAsync(async ct =>
    {
        ClearResult();
        var request = new ReferenceSimulationRequest(snapshot!.Scope, sample, origin, json,
            testId is "" or DraftKey ? null : testId, testId == DraftKey ? draftTest : null, field, binding);
        var report = await Client.SimulateAsync(request, ct);
        ct.ThrowIfCancellationRequested();
        if (report.Revision != snapshot.Revision) { notice = "Conflict"; return; }
        result = report;
    });

    private void ResetTest()
    {
        sample = testId = "";
        testing = json = false;
        field = binding = ReferencePresentation.Auto;
        draftTest = null;
        notice = null;
        ClearResult();
    }

    public void Dispose()
    {
        Context.Changed -= Changed;
        GC.SuppressFinalize(this);
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
