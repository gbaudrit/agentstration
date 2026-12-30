using System.Text;
using System.Text.Json;
using Agentstration.Infrastructure.Provisioning;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources;
using Agentstration.Sources.Contracts;

namespace Agentstration.TestFixtures;

internal sealed class PinnedParameterSourceFixture : ISourceCatalogContentResolver
{
    internal const string Caption = "Fixture caption";
    private readonly PinnedContent content;
    private int reads;

    public SourceResourceManifestCatalog Catalog { get; }
    public SourceParameterCatalogSelector Selector { get; }
    public int Reads => Volatile.Read(ref reads);
    public bool Available { get; set; } = true;

    public PinnedParameterSourceFixture(ResourceManifestManagementIntent intent = ResourceManifestManagementIntent.Editable,
        string minimumVersion = "1.0.0")
    {
        var parameterReader = new ResourceManifestCatalogReader([new ParameterManifestDefinitionValidator()]);
        var identity = new ResourceManifestIdentity(ParameterResourceKinds.Parameter, ResourceNamespace.Default, "caption", "2.0.0", "fr-FR");
        const string catalogName = "unit-resources";
        const string catalogPath = "unit-catalog.json";
        const string manifestPath = "caption.json";
        var manifest = Encoding.UTF8.GetBytes("""
            {"kind":"Parameter","apiVersion":"agentstration.io/v1","metadata":{"name":"caption"},
                "definition":{"valueType":"string","displayName":"Caption","value":"Fixture caption"}}
            """);
        using var json = JsonDocument.Parse(manifest);
        var entry = new ResourceManifestCatalogEntry
        {
            Identity = identity,
            Path = manifestPath,
            ContentDigest = ResourceManifestCatalogReader.Digest(manifest),
            CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(json.RootElement),
            ManagementIntent = intent,
            MinimumAgentstrationVersion = minimumVersion
        };
        var index = JsonSerializer.SerializeToUtf8Bytes(new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind = ResourceManifestCatalogContract.Kind,
            metadata = new { name = catalogName },
            definition = new { entries = new[] { entry } }
        }, JsonSerializerOptions.Web);
        var pinnedIndex = parameterReader.ReadIndex(index, catalogPath, "source.acme.official");
        var source = new SourceResource
        {
            Uid = Guid.NewGuid(),
            ApiVersion = ResourceApiVersions.CoreV1,
            Metadata = new() { Name = "official" },
            ScopeRef = ResourceScopeRef.Instance,
            Definition = new() { Publisher = "acme" }
        };
        var sourceVersion = Guid.NewGuid();
        var snapshotUid = Guid.NewGuid();
        var origin = new SourceCatalogProvenance(source.Uid, sourceVersion, "4.1.0", "stable", snapshotUid,
            new string('a', 64), SourceCatalogKinds.ResourceManifest, catalogName, catalogPath);
        var requested = new SourceCatalogContentSelection(ResourceScopeRef.Instance, source.Definition.Publisher, source.Name,
            sourceVersion, origin.Channel, snapshotUid, origin.CatalogKind, origin.CatalogName);
        Selector = new(new(pinnedIndex.Pin.Identity, identity), requested, source.Uid, origin.SnapshotDigest,
            pinnedIndex.Pin.IndexDigest, entry.ContentDigest, entry.CanonicalDigest);
        var snapshot = new SourceChannelSnapshotResource
        {
            Uid = snapshotUid,
            ApiVersion = ResourceApiVersions.CoreV1,
            Definition = new()
            {
                SourceUid = source.Uid,
                SourceVersionUid = sourceVersion,
                SourceVersion = origin.SourceVersion,
                Channel = origin.Channel,
                RequestedConfiguration = new() { OptionSet = "fixture", Version = "1.0.0", SchemaDigest = "fixture" },
                ResolvedRevision = "fixture",
                ResolvedIntegrity = new("sha256", origin.SnapshotDigest),
                Provider = new()
                {
                    Uid = Guid.NewGuid(),
                    ScopeRef = ResourceScopeRef.Instance,
                    Namespace = ResourceNamespace.Default,
                    Name = "git",
                    Generation = 1,
                    ContributionId = "git"
                },
                Artifact = new("fixture", "application/zip", origin.SnapshotDigest, index.Length + manifest.Length,
                    index.Length + manifest.Length, 2),
                MaterializedAt = DateTimeOffset.UnixEpoch,
                ResourceManifestCatalogs = [pinnedIndex]
            }
        };
        content = new(source, snapshot, origin, catalogPath, index, manifestPath, manifest);
        Catalog = new(this, parameterReader);
    }

    public Task<IResolvedSourceCatalogContent> ResolveAsync(SourceCatalogContentSelection selection, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref reads);
        if (!Available || selection != Selector.Selection)
            throw new SourceValidationException("source_snapshot_missing", "The requested exact fixture snapshot is unavailable.");
        return Task.FromResult<IResolvedSourceCatalogContent>(content);
    }

    private sealed class PinnedContent(SourceResource source, SourceChannelSnapshotResource snapshot,
        SourceCatalogProvenance origin, string catalogPath, byte[] catalog, string manifestPath, byte[] manifest) : IResolvedSourceCatalogContent
    {
        public SourceResource Source { get; } = source;
        public SourceChannelSnapshotResource Snapshot { get; } = snapshot;
        public SourceCatalogProvenance Provenance { get; } = origin;
        public SourceVersionResource Version => throw new NotSupportedException();
        public SourceCatalogDocument Catalog => throw new NotSupportedException();
        public IReadOnlyCollection<string> Paths { get; } = [catalogPath, manifestPath];

        public Task<byte[]> ReadBytesAsync(string path, int maximumBytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = path == catalogPath ? catalog : path == manifestPath ? manifest
                : throw new InvalidOperationException("The selected fixture path does not exist.");
            return bytes.Length <= maximumBytes ? Task.FromResult(bytes)
                : throw new InvalidOperationException("The selected fixture content exceeds the read limit.");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
