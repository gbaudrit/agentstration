using System.Text;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public enum RuntimeReferenceKind { Document, Value, Parameter, Secret }

public readonly record struct RuntimeReferenceFragment(string Text, RuntimeReferenceKind? Kind = null);

/// <summary>Retains only an ambiguous suffix or an incomplete reserved marker.</summary>
public sealed class RuntimeReferenceStream
{
    private const int MaximumMarkerLength = 512;
    private static readonly string[] Openings = ["[[d:", "[[v:", "[[p:", "[[s:"];
    private string pending = string.Empty;
    private bool finished;

    public IReadOnlyList<RuntimeReferenceFragment> Read(string delta, bool final = false)
    {
        if (finished) throw new InvalidOperationException("The response stream has finished.");
        var source = pending + delta;
        pending = string.Empty;
        var fragments = new List<RuntimeReferenceFragment>();
        var literal = new StringBuilder();
        var position = 0;
        while (position < source.Length)
        {
            var escaped = source[position] == '\\';
            var start = position + (escaped ? 1 : 0);
            var remaining = source.AsSpan(start);
            var kind = FindOpening(remaining, out var possible);
            if (kind is null)
            {
                if (!final && possible)
                {
                    pending = source[position..];
                    break;
                }
                literal.Append(source[position++]);
                continue;
            }

            var close = source.IndexOf("]]", start + 4, StringComparison.Ordinal);
            if (close < 0 && !final && source.Length - start <= MaximumMarkerLength)
            {
                pending = source[position..];
                break;
            }
            if (escaped)
            {
                // Escaped source text has no registry meaning, even if it is malformed.
                var end = close < 0 ? source.Length : close + 2;
                literal.Append(source, start, end - start);
                position = end;
                continue;
            }
            if (close < 0 || close - start + 2 > MaximumMarkerLength || close == start + 4)
                throw new RuntimeGovernedOperationException("invalid_reference_marker", "The response contains an invalid reference.");

            FlushLiteral();
            fragments.Add(new(source[(start + 4)..close], kind));
            position = close + 2;
        }

        finished = final;
        FlushLiteral();
        return fragments;

        void FlushLiteral()
        {
            if (literal.Length == 0) return;
            fragments.Add(new(literal.ToString()));
            literal.Clear();
        }
    }

    public static string EscapeLiteral(string text)
    {
        StringBuilder? escaped = null;
        var previous = 0;
        for (var index = text.IndexOf("[[", StringComparison.Ordinal); index >= 0;
             index = text.IndexOf("[[", index + 2, StringComparison.Ordinal))
        {
            if (FindOpening(text.AsSpan(index), out _) is null) continue;
            escaped ??= new StringBuilder(text.Length);
            escaped.Append(text, previous, index - previous).Append('\\');
            previous = index;
        }
        return escaped is null ? text : escaped.Append(text, previous, text.Length - previous).ToString();
    }

    private static RuntimeReferenceKind? FindOpening(ReadOnlySpan<char> remaining, out bool possible)
    {
        possible = false;
        for (var index = 0; index < Openings.Length; index++)
        {
            var opening = Openings[index].AsSpan();
            if (remaining.StartsWith(opening, StringComparison.Ordinal)) return (RuntimeReferenceKind)index;
            possible |= opening.StartsWith(remaining, StringComparison.Ordinal);
        }
        return null;
    }
}
