using System.Diagnostics;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

/// <summary>Shares the matching time across model inputs, without charging time spent waiting on the reference store.</summary>
internal sealed class ReferenceMatchBudget(int milliseconds, CancellationToken cancellationToken)
{
    private TimeSpan spent;

    internal Measurement Begin()
    {
        var measurement = new Measurement(this, Stopwatch.GetTimestamp());
        measurement.Check();
        return measurement;
    }

    internal readonly struct Measurement(ReferenceMatchBudget owner, long startedAt) : IDisposable
    {
        public void Check() => _ = RemainingMilliseconds();

        public int RegexTimeout(int limit) => Math.Min(limit, RemainingMilliseconds());

        private int RemainingMilliseconds()
        {
            owner.Token.ThrowIfCancellationRequested();
            var remaining = owner.Milliseconds - (owner.spent + Stopwatch.GetElapsedTime(startedAt)).TotalMilliseconds;
            if (remaining <= 0) throw new ReferencePolicyException("match_timeout");
            return (int)Math.Ceiling(remaining);
        }

        public void Dispose() => owner.spent += Stopwatch.GetElapsedTime(startedAt);
    }

    private int Milliseconds => milliseconds;
    private CancellationToken Token => cancellationToken;
}
