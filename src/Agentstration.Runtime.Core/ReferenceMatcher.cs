using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed record ReferenceMatch(int Start, int Length, string RuleId);

/// <summary>Works on one authorized string leaf. Positions are UTF-16 offsets into the original value.</summary>
public static partial class ReferenceMatcher
{
    public const int MaximumLength = ReferencePolicyLimits.MaximumInputLength;
    public const int MaximumMatches = 512;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);

    [GeneratedRegex(@"\\?\[\[(?:d|p|s|v):[^\]\r\n]*\]\]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 100)]
    private static partial Regex Handles();

    private static readonly ConditionalWeakTable<ReferenceRuleDefinition, Regex> Detectors = new();

    internal static Regex Detector(ReferenceRuleDefinition rule) => Detectors.GetValue(rule, CreateDetector);

    private static Regex CreateDetector(ReferenceRuleDefinition rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Pattern) || rule.Pattern.Length > 256)
            throw new ReferencePolicyException("invalid_pattern", rule.Id);
        try
        {
            var regex = new Regex(rule.Pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, Timeout);
            if (regex.IsMatch(string.Empty)) throw new ReferencePolicyException("empty_match", rule.Id);
            return regex;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or RegexMatchTimeoutException)
        {
            throw new ReferencePolicyException("invalid_pattern", rule.Id);
        }
    }

    public static IReadOnlyList<ReferenceMatch> Match(string text, ReferencePolicySnapshot policy, ReferenceOrigin origin,
        ReferencePresentation field = ReferencePresentation.Auto, ReferencePresentation binding = ReferencePresentation.Auto,
        string? format = null, CancellationToken cancellationToken = default) =>
        Analyze(text, policy, origin, field, binding, format, null, cancellationToken);

    public static IReadOnlyList<ReferenceMatch> Analyze(string text, ReferencePolicySnapshot policy, ReferenceOrigin origin,
        ReferencePresentation field, ReferencePresentation binding, string? format,
        Action<string, string>? explain, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(policy);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(origin) || !Enum.IsDefined(field) || !Enum.IsDefined(binding))
            throw new ReferencePolicyException("invalid_context");
        if (text.Length > MaximumLength) throw new ReferencePolicyException("input_limit");
        if (!policy.IssuanceEnabled) return Skip("suspended");
        var processor = policy.Processors.Single(x => x.Id == ReferencePolicyEvaluator.References);
        if (!processor.Activation.Enabled || !processor.Contexts[origin].Enabled) return Skip("processor_disabled");
        if (text.Length == 0) return Skip("empty_input");

        var preference = binding == ReferencePresentation.Auto ? field : binding;
        var candidates = new List<Candidate>();
        var timer = Stopwatch.StartNew();
        var protectedSpans = Handles().Matches(text).Select(x => (x.Index, End: x.Index + x.Length))
            .Take(MaximumMatches + 1).ToArray();
        if (protectedSpans.Length > MaximumMatches) throw new ReferencePolicyException("match_limit");
        if (preference == ReferencePresentation.Reference && protectedSpans.Length == 0)
            candidates.Add(new(new(0, text.Length, "presentation"), false, int.MinValue));

        foreach (var item in policy.Rules)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
                    candidates.Add(new(new(0, text.Length, rule.Id), required, rule.Priority));
                    continue;
                }
                var detector = Detector(rule);
                var matched = false;
                foreach (var match in detector.EnumerateMatches(text.AsSpan()))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (timer.Elapsed > TimeSpan.FromSeconds(1)) throw new ReferencePolicyException("match_timeout");
                    if (candidates.Count >= MaximumMatches) throw new ReferencePolicyException("match_limit");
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
        return Select(candidates, explain, cancellationToken);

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
        Action<string, string>? explain, CancellationToken ct)
    {
        var selected = new List<ReferenceMatch>();
        var required = candidates.Where(c => c.Mandatory).Select(c => c.Match).ToArray();
        static bool Covers(ReferenceMatch a, ReferenceMatch b) =>
            a.Start <= b.Start && a.Start + a.Length >= b.Start + b.Length;
        static bool Overlaps(ReferenceMatch a, ReferenceMatch b) =>
            a.Start < b.Start + b.Length && b.Start < a.Start + a.Length;
        foreach (var c in candidates.OrderByDescending(c => required.Any(r => Covers(c.Match, r)))
            .ThenByDescending(c => c.Match.Length).ThenBy(c => c.Priority)
            .ThenBy(c => c.Match.RuleId, StringComparer.Ordinal).ThenBy(c => c.Match.Start))
        {
            ct.ThrowIfCancellationRequested();
            if (selected.Any(m => Overlaps(m, c.Match)) ||
                required.Any(r => Overlaps(c.Match, r) && !Covers(c.Match, r)))
            {
                explain?.Invoke(c.Match.RuleId, "overlap");
                continue;
            }
            selected.Add(c.Match);
        }
        if (required.Any(r => !selected.Any(s => Covers(s, r))))
            throw new ReferencePolicyException("incompatible_requirements");
        return selected.OrderBy(m => m.Start).ToArray();
    }

    private sealed record Candidate(ReferenceMatch Match, bool Mandatory, int Priority);
}
