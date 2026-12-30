using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed record ReferenceMatch(int Start, int Length, string RuleId);

/// <summary>Works on one authorized string leaf. Positions are UTF-16 offsets into the original value.</summary>
public static partial class ReferenceMatcher
{
    private const RegexOptions Options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
    private static readonly DetectorCache Handles = new(@"\\?\[\[(?:d|p|s|v):[^\]\r\n]*\]\]");
    private static readonly ConditionalWeakTable<ReferenceRuleDefinition, DetectorCache> Detectors = new();

    internal static Regex Detector(ReferenceRuleDefinition rule, int timeoutMilliseconds)
    {
        if (string.IsNullOrWhiteSpace(rule.Pattern) || rule.Pattern.Length > 256)
            throw new ReferencePolicyException("invalid_pattern", rule.Id);
        var cache = Detectors.GetValue(rule, static definition => new(definition.Pattern));
        try { return cache.Get(timeoutMilliseconds, rule.Id); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or RegexMatchTimeoutException)
        {
            throw new ReferencePolicyException("invalid_pattern", rule.Id);
        }
    }

    private sealed class DetectorCache(string pattern)
    {
        private readonly object gate = new();
        private Regex? detector;

        internal Regex Get(int timeoutMilliseconds, string? ruleId = null)
        {
            var timeout = TimeSpan.FromMilliseconds(timeoutMilliseconds);
            lock (gate)
            {
                if (detector?.MatchTimeout == timeout) return detector;
                var next = new Regex(pattern, Options, timeout);
                if (ruleId is not null && next.IsMatch(string.Empty)) throw new ReferencePolicyException("empty_match", ruleId);
                return detector = next;
            }
        }
    }

    public static IReadOnlyList<ReferenceMatch> Match(string text, ReferencePolicySnapshot policy, ReferenceOrigin origin,
        ReferencePresentation field = ReferencePresentation.Auto, ReferencePresentation binding = ReferencePresentation.Auto,
        string? format = null, CancellationToken cancellationToken = default) =>
        Analyze(text, policy, origin, field, binding, format, null, cancellationToken);

    public static IReadOnlyList<ReferenceMatch> Analyze(string text, ReferencePolicySnapshot policy, ReferenceOrigin origin,
        ReferencePresentation field, ReferencePresentation binding, string? format,
        Action<string, string>? explain, CancellationToken cancellationToken) =>
        Analyze(text, policy, origin, field, binding, format, explain, null, cancellationToken);

    internal static IReadOnlyList<ReferenceMatch> Analyze(string text, ReferencePolicySnapshot policy, ReferenceOrigin origin,
        ReferencePresentation field, ReferencePresentation binding, string? format,
        Action<string, string>? explain, ReferenceMatchBudget? budget, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(policy);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(origin) || !Enum.IsDefined(field) || !Enum.IsDefined(binding))
            throw new ReferencePolicyException("invalid_context");
        var limits = policy.Limits;
        if (text.Length > limits.MaximumInputLength) throw new ReferencePolicyException("input_limit");
        if (!policy.IssuanceEnabled) return Skip("suspended");
        var processor = policy.Processors.Single(x => x.Id == ReferencePolicyEvaluator.References);
        if (!processor.Activation.Enabled || !processor.Contexts[origin].Enabled) return Skip("processor_disabled");
        if (text.Length == 0) return Skip("empty_input");

        var preference = binding == ReferencePresentation.Auto ? field : binding;
        var candidates = new List<Candidate>();
        using var work = (budget ?? new ReferenceMatchBudget(limits.MatchTimeoutMilliseconds, cancellationToken)).Begin();
        (int Index, int End)[] protectedSpans;
        try
        {
            var spans = new List<(int Index, int End)>();
            foreach (var span in Handles.Get(work.RegexTimeout(limits.RegexTimeoutMilliseconds)).EnumerateMatches(text.AsSpan()))
            {
                work.Check();
                if (spans.Count >= limits.MaximumMatches) throw new ReferencePolicyException("match_limit");
                spans.Add((span.Index, span.Index + span.Length));
            }
            protectedSpans = spans.ToArray();
        }
        catch (RegexMatchTimeoutException) { throw new ReferencePolicyException("match_timeout"); }
        if (preference == ReferencePresentation.Reference && protectedSpans.Length == 0)
            candidates.Add(new(new(0, text.Length, "presentation"), false, int.MinValue));

        foreach (var item in policy.Rules)
        {
            work.Check();
            var rule = item.Rule;
            var context = item.Contexts[origin];
            if (!item.Activation.Enabled || !context.Enabled)
            {
                explain?.Invoke(rule.Id, !item.Activation.Enabled ? item.Activation.Reason : context.Reason);
                continue;
            }
            bool required = item.Activation.Locked || context.Locked;
            if (preference == ReferencePresentation.Value && !required)
            {
                explain?.Invoke(rule.Id, "inline_preference");
                continue;
            }
            try
            {
                if (rule.Id == "builtin.uuid" && format is "guid" or "uuid" &&
                    Guid.TryParse(text, out _) && protectedSpans.Length == 0)
                {
                    if (candidates.Count >= limits.MaximumMatches) throw new ReferencePolicyException("match_limit");
                    candidates.Add(new(new(0, text.Length, rule.Id), required, rule.Priority));
                    continue;
                }
                var detector = Detector(rule, work.RegexTimeout(limits.RegexTimeoutMilliseconds));
                var matched = false;
                foreach (var match in detector.EnumerateMatches(text.AsSpan()))
                {
                    work.Check();
                    if (candidates.Count >= limits.MaximumMatches) throw new ReferencePolicyException("match_limit");
                    var start = match.Index;
                    var length = match.Length;
                    if (length == 0) throw new ReferencePolicyException("empty_match", rule.Id);
                    if (rule.Id == "builtin.url") length = UrlLength(text.AsSpan(start, length));
                    if (length == 0 || protectedSpans.Any(span => start < span.End && start + length > span.Index))
                        continue;
                    candidates.Add(new(new(start, length, rule.Id), required, rule.Priority));
                    matched = true;
                }
                if (!matched) explain?.Invoke(rule.Id, "no_match");
            }
            catch (RegexMatchTimeoutException)
            {
                // Optional matches cannot fall back to plaintext without an independent disclosure decision.
                throw new ReferencePolicyException("match_timeout", rule.Id);
            }
        }
        var selected = Select(candidates, explain, work);
        work.Check();
        return selected;

        ReferenceMatch[] Skip(string reason)
        {
            explain?.Invoke(ReferencePolicyEvaluator.References, reason);
            return [];
        }
    }

    private static int UrlLength(ReadOnlySpan<char> url)
    {
        // Preserve balanced parentheses in URLs while leaving prose punctuation outside the handle.
        var end = url.Length;
        var excess = url.Count(')') - url.Count('(');
        while (end > 0 && (url[end - 1] is '.' or ',' or '!' or '?' or ';' or ':' or '…'
            || (url[end - 1] == ')' && excess-- > 0))) end--;
        return end > 0 && Uri.TryCreate(url[..end].ToString(), UriKind.Absolute, out var uri)
            && !string.IsNullOrEmpty(uri.Host) ? end : 0;
    }

    private static IReadOnlyList<ReferenceMatch> Select(List<Candidate> candidates,
        Action<string, string>? explain, ReferenceMatchBudget.Measurement work)
    {
        var selected = new List<ReferenceMatch>();
        var required = candidates.Where(c => c.Mandatory).Select(c => c.Match).ToArray();
        static bool Covers(ReferenceMatch a, ReferenceMatch b) =>
            a.Start <= b.Start && a.Start + a.Length >= b.Start + b.Length;
        static bool Overlaps(ReferenceMatch a, ReferenceMatch b) =>
            a.Start < b.Start + b.Length && b.Start < a.Start + a.Length;
        bool CoversRequirement(Candidate candidate)
        {
            work.Check();
            return required.Any(match => Covers(candidate.Match, match));
        }
        foreach (var c in candidates.OrderByDescending(CoversRequirement)
            .ThenByDescending(c => c.Match.Length).ThenBy(c => c.Priority)
            .ThenBy(c => c.Match.RuleId, StringComparer.Ordinal).ThenBy(c => c.Match.Start))
        {
            work.Check();
            if (selected.Any(m => Overlaps(m, c.Match)) ||
                required.Any(r => Overlaps(c.Match, r) && !Covers(c.Match, r)))
            {
                explain?.Invoke(c.Match.RuleId, "overlap");
                continue;
            }
            selected.Add(c.Match);
        }
        foreach (var requirement in required)
        {
            work.Check();
            if (!selected.Any(match => Covers(match, requirement)))
                throw new ReferencePolicyException("incompatible_requirements");
        }
        return selected.OrderBy(m => m.Start).ToArray();
    }

    private sealed record Candidate(ReferenceMatch Match, bool Mandatory, int Priority);
}
