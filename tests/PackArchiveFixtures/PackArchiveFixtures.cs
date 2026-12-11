using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.TestFixtures;

internal static class PackArchiveFixtures
{
    internal static MemoryStream CreateZip(IReadOnlyDictionary<string, string> files)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                var entry = archive.CreateEntry(file.Key);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(file.Value);
            }
        }
        stream.Position = 0;
        return stream;
    }

    internal static string Manifest(params string[] resources) => $$"""
        apiVersion: agentstration.io/v1
        kind: Pack
        metadata:
          name: test-pack
          publisher: agentstration
          version: 1.0.0
        definition:
          resources: [{{string.Join(", ", resources)}}]
        """;

    internal static string Resource(string kind, string name) => $$"""
        apiVersion: agentstration.io/v1
        kind: {{kind}}
        metadata:
          name: {{name}}
        definition: {}
        """;
}
