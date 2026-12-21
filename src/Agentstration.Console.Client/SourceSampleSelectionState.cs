namespace Agentstration.Web.Console;

// Circuit-scoped references only. The server re-authorizes every restored sample;
// neither payloads nor execution permission are cached here.
public sealed class SourceSampleSelectionState(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<string, (string Id, DateTimeOffset ExpiresAt)> references = [];
    public string? Find(string key)
    {
        Prune();
        return references.TryGetValue(key, out var value) ? value.Id : null;
    }
    public void Remember(string key, string id, DateTimeOffset expiresAt)
    {
        Prune();
        if (expiresAt <= clock.GetUtcNow()) return;
        if (!references.ContainsKey(key) && references.Count >= 32)
            references.Remove(references.MinBy(pair => pair.Value.ExpiresAt).Key);
        references[key] = (id, expiresAt);
    }
    public void Forget(string key) => references.Remove(key);
    private void Prune()
    {
        foreach (var pair in references.Where(pair => pair.Value.ExpiresAt <= clock.GetUtcNow()).ToArray())
            references.Remove(pair.Key);
    }
}
