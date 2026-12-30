using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

/// <summary>No dependency on the registry, any model client or execution storage.</summary>
public sealed class ReferenceSimulator(ReferencePolicyEvaluator evaluator)
{
    public ReferenceSimulationResult Simulate(ReferencePolicySnapshot effective, ReferenceSimulationRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(effective);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        if (effective.Scope != request.Scope || !Enum.IsDefined(request.Origin) ||
            !Enum.IsDefined(request.Field) || !Enum.IsDefined(request.Binding))
            throw new ReferencePolicyException("invalid_context");
        if (string.IsNullOrWhiteSpace(request.Input)) throw new ReferencePolicyException("empty_input");
        var limits = effective.Limits;
        if (request.Input.Length > limits.MaximumInputLength) throw new ReferencePolicyException("input_limit");

        var explanations = new HashSet<ReferenceExplanation>();
        var matches = new List<SimulatedReference>();
        var isolated = request.Draft != null || request.RuleId != null;
        var policy = effective;
        if (request.SelectedRuleIds is { } selection)
        {
            if (isolated || selection.Count == 0 || selection.Count > effective.Rules.Count)
                throw new ReferencePolicyException("invalid_rule_target");
            var ids = selection.ToHashSet(StringComparer.Ordinal);
            var rules = effective.Rules.Where(rule => ids.Contains(rule.Rule.Id)).ToArray();
            if (rules.Length != selection.Count)
                throw new ReferencePolicyException("invalid_rule_target");
            policy = effective with { Rules = rules };
        }
        if (isolated)
        {
            var ruleId = request.Draft?.Id ?? request.RuleId;
            var saved = effective.Rules.SingleOrDefault(r => r.Rule.Id == ruleId);
            if (request.Draft is { } draft)
            {
                if (request.RuleId != null && request.RuleId != draft.Id) throw new ReferencePolicyException("immutable_id");
                _ = evaluator.Resolve(ResourceScopeRef.Instance, "preview", new() { Rules = [draft] }, []);
            }
            var rule = request.Draft ?? saved?.Rule ?? throw new ReferencePolicyException("invalid_rule_target");
            var hypothetical = evaluator.Resolve(ResourceScopeRef.Instance, "preview", new(), []);
            var enabled = new ReferenceDecision(true, null, "isolated");
            policy = hypothetical with
            {
                Rules = [new(rule, request.Scope, enabled, Enum.GetValues<ReferenceOrigin>().ToDictionary(o => o, _ => enabled))],
                Limits = limits
            };
            explanations.Add(new(rule.Id, saved?.Activation.Reason ?? "draft"));
            if (saved != null) explanations.Add(new(rule.Id, saved.Contexts[request.Origin].Reason));
            if (!effective.IssuanceEnabled) explanations.Add(new(ReferencePolicyEvaluator.References, "suspended"));
        }

        var elapsed = Stopwatch.StartNew();
        var leaves = 0;
        string Rewrite(string input, string path)
        {
            ct.ThrowIfCancellationRequested();
            if (++leaves > limits.MaximumSimulationLeaves) throw new ReferencePolicyException("input_limit");
            if (elapsed.ElapsedMilliseconds >= limits.SimulationTimeoutMilliseconds) throw new ReferencePolicyException("match_timeout");
            var selected = ReferenceMatcher.Analyze(input, policy, request.Origin,
                isolated ? ReferencePresentation.Auto : request.Field,
                isolated ? ReferencePresentation.Auto : request.Binding, request.Format,
                (rule, reason) => explanations.Add(new(rule, reason)), ct);
            if (selected.Count == 0) return input;
            var buffer = new StringBuilder();
            var offset = 0;
            foreach (var span in selected)
            {
                if (matches.Count >= limits.MaximumMatches) throw new ReferencePolicyException("match_limit");
                var handle = $"[[v:{(matches.Count + 1).ToString(CultureInfo.InvariantCulture)}]]";
                matches.Add(new(path, span.Start, span.Length, span.RuleId, handle));
                buffer.Append(input.AsSpan(offset, span.Start - offset)).Append(handle);
                offset = span.Start + span.Length;
            }
            return buffer.Append(input.AsSpan(offset)).ToString();
        }

        void Visit(Utf8JsonWriter writer, JsonElement value, string path)
        {
            ct.ThrowIfCancellationRequested();
            switch (value.ValueKind)
            {
                case JsonValueKind.String:
                    writer.WriteStringValue(Rewrite(value.GetString()!, path));
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    var index = 0;
                    foreach (var item in value.EnumerateArray())
                        Visit(writer, item, path + "/" + (index++).ToString(CultureInfo.InvariantCulture));
                    writer.WriteEndArray();
                    break;
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var prop in value.EnumerateObject())
                    {
                        writer.WritePropertyName(prop.Name);
                        Visit(writer, prop.Value, path + "/" + prop.Name.Replace("~", "~0", StringComparison.Ordinal)
                            .Replace("/", "~1", StringComparison.Ordinal));
                    }
                    writer.WriteEndObject();
                    break;
                default:
                    value.WriteTo(writer);
                    break;
            }
        }

        string output;
        if (request.Json)
        {
            try
            {
                using var document = JsonDocument.Parse(request.Input, new() { MaxDepth = 32, AllowDuplicateProperties = false });
                using var bytes = new MemoryStream();
                using (var writer = new Utf8JsonWriter(bytes, new() { Indented = true }))
                    Visit(writer, document.RootElement, "");
                output = Encoding.UTF8.GetString(bytes.ToArray());
            }
            catch (JsonException) { throw new ReferencePolicyException("invalid_json"); }
        }
        else output = Rewrite(request.Input, "");
        if (elapsed.ElapsedMilliseconds >= limits.SimulationTimeoutMilliseconds) throw new ReferencePolicyException("match_timeout");
        if (matches.Count == 0) explanations.Add(new(ReferencePolicyEvaluator.References, "no_match"));
        return new(effective.Revision, output, isolated, effective.IssuanceEnabled, matches,
            explanations.Where(x => x.Reason != "no_match" || !matches.Any(m => m.RuleId == x.RuleId)).ToArray());
    }
}
