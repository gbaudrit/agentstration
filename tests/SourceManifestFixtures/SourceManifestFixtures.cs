using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Agentstration.TestFixtures;

internal static class SourceManifestFixtures
{
    internal static string Manifest(string version, string displayName, bool includeChannel) => $$"""
        apiVersion: agentstration.io/v1
        kind: SourceVersion
        metadata:
          name: official-samples
        definition:
          version: "{{version}}"
          displayName: {{displayName}}
          publisher:
            name: agentstration
          bindings:{{(includeChannel ? "\n    - name: git-distribution\n      targetKind: sourceProvider" : " []")}}
          channels:{{(includeChannel ? "\n    - name: stable\n      compatibility:\n        agentstration:\n          minVersion: 0.2.0-alpha.1\n      provider:\n        binding: git-distribution\n      configuration:\n        optionSet: git/source-channel\n        version: \"1.0\"\n        schemaDigest: sha256:test\n        values: {}" : " []")}}
          catalogs: []
        """;

    internal static string BootstrapCatalog() => """
        apiVersion: agentstration.io/v1
        kind: BootstrapCatalog
        metadata:
          name: official-bootstrap-samples
        definition:
          displayName: Agentstration Bootstrap samples
          description: Official profiles for discovering and demonstrating Agentstration.
          entries:
            - name: solution-discovery
              defaultLocale: fr-FR
              variants:
                - locale: fr-FR
                  path: profiles/solution-discovery/fr-FR
                - locale: en-US
                  path: profiles/solution-discovery/en-US
        """;
}
