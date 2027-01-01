namespace Agentstration.Http.Diagnostics;

/// <summary>Marks outbound operations whose bodies belong to a protected execution.</summary>
public static class HttpDiagnosticPayloadScope
{
    private static readonly AsyncLocal<bool> Suppressed = new();

    internal static bool IsSuppressed => Suppressed.Value;

    public static IDisposable Suppress()
    {
        var scope = new Scope(Suppressed.Value);
        Suppressed.Value = true;
        return scope;
    }

    private sealed class Scope(bool previous) : IDisposable
    {
        public void Dispose() => Suppressed.Value = previous;
    }
}
