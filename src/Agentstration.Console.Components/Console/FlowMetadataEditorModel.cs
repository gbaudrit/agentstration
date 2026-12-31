using System.Text.Json.Serialization;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Console;

/// <summary>Track descriptive edits independently of the serialized functional draft.</summary>
public abstract class FlowMetadataEditorModel
{
    private ResourceMetadata initial = new();
    private string initialTags = string.Empty;
    private KeyValuePair<string, string>[] initialAnnotations = [];

    [JsonIgnore] public string Tags { get; set; } = string.Empty;
    [JsonIgnore] public List<FlowAnnotation> Annotations { get; } = [];
    [JsonIgnore] public string MetadataETag { get; private set; } = string.Empty;
    [JsonIgnore] public bool HasMetadataChanges => Tags != initialTags || AnnotationsChanged;
    [JsonIgnore] public bool PendingMetadataRetry { get; set; }

    private bool AnnotationsChanged => !initialAnnotations.SequenceEqual(
        Annotations.Select(row => new KeyValuePair<string, string>(row.Key, row.Value)));

    internal void LoadMetadata(ResourceMetadata metadata, string etag)
    {
        initial = metadata;
        MetadataETag = etag;
        PendingMetadataRetry = false;
        initialTags = Tags = string.Join(Environment.NewLine, metadata.Tags.Where(pair => EditableTag(pair))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}={pair.Value}"));
        initialAnnotations = metadata.Annotations.Where(pair => !FlowMetadataPatch.IsProtected(pair.Key))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
        Annotations.Clear();
        foreach (var (key, value) in initialAnnotations) Annotations.Add(new() { Key = key, Value = value });
    }

    // LabelsEditor uses a single key=value line per tag. Keep non-representable imported values intact.
    private static bool EditableTag(KeyValuePair<string, string> pair) =>
        !FlowMetadataPatch.IsProtected(pair.Key) && pair.Key.IndexOfAny(['=', '\r', '\n']) < 0
        && pair.Key.Trim() == pair.Key && pair.Value.IndexOfAny(['\r', '\n']) < 0 && !string.IsNullOrWhiteSpace(pair.Value);

    internal FlowMetadataPatch CreatePatch()
    {
        Dictionary<string, string>? tags = null, annotations = null;
        if (Tags != initialTags)
        {
            tags = initial.Tags.Where(pair => !EditableTag(pair) && !FlowMetadataPatch.IsProtected(pair.Key))
                .ToDictionary(StringComparer.Ordinal);
            foreach (var line in Tags.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = line.IndexOf('=', StringComparison.Ordinal);
                if (separator <= 0 || string.IsNullOrWhiteSpace(line[(separator + 1)..]))
                    throw new ArgumentException("Invalid tag.", nameof(Tags));
                var key = line[..separator].Trim();
                var value = line[(separator + 1)..];
                if (initial.Tags.TryGetValue(key, out var original) && original.TrimEnd() == value) value = original;
                Add(tags, key, value, nameof(Tags));
            }
        }
        if (AnnotationsChanged)
        {
            annotations = new(StringComparer.Ordinal);
            foreach (var row in Annotations) Add(annotations, row.Key, row.Value, nameof(Annotations));
        }
        return new(tags, annotations);

        static void Add(Dictionary<string, string> map, string key, string value, string field)
        {
            if (string.IsNullOrWhiteSpace(key) || FlowMetadataPatch.IsProtected(key.Trim()) || !map.TryAdd(key, value))
                throw new ArgumentException("Invalid or duplicate metadata key.", field);
        }
    }

    internal async Task<FlowResponse> SaveMetadataAsync(IFlowApiClient client, FlowResponse owner, FlowMetadataPatch patch,
        CancellationToken cancellationToken)
    {
        var scope = owner.ScopeRef!.Value;
        var saved = await client.UpdateFlowMetadataAsync(owner.Namespace, owner.Id, scope, patch, MetadataETag, cancellationToken);
        if (saved.Id != owner.Id || saved.Namespace != owner.Namespace || saved.ScopeRef != scope || saved.Uid != owner.Uid)
            throw new InvalidOperationException("The saved Flow identity does not match the edited resource.");
        return saved;
    }
}

public sealed class FlowAnnotation
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}
