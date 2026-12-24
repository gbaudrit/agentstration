using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BootstrapProjectionRequiresAStoreEvenWhenItsMappingIsPlanned(bool planMapping)
    {
        var catalog = Directory.CreateTempSubdirectory("review8-");
        try
        {
            var profile = catalog.CreateSubdirectory("review-projection");
            await File.WriteAllTextAsync(Path.Combine(profile.FullName, "profile.yaml"), """
                apiVersion: agentstration.io/v1
                kind: BootstrapProfile
                metadata: { name: review-projection }
                definition: { displayName: Test projection, targetScope: instance }
                """);
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            const string flow = "deploy/bootstrap/profiles/knowledge-memory-offline/42-projection-flow.yaml";
            while (directory is not null && !File.Exists(Path.Combine(directory.FullName, flow)))
                directory = directory.Parent;
            Assert.IsNotNull(directory);
            var flowManifest = await File.ReadAllTextAsync(Path.Combine(directory.FullName, flow));
            await File.WriteAllTextAsync(Path.Combine(profile.FullName, "10-flow.yaml"), flowManifest.Replace("artifacts: []",
                "artifacts: [{ artifactId: example, kind: inline, disposition: publishable, mediaType: text/plain, contentBase64: Zml4dHVyZQ== }]",
                StringComparison.Ordinal));
            var examples = Path.Combine(directory.FullName, "deploy/bootstrap/profiles/preview-postgresql-documents");
            File.Copy(Path.Combine(examples, "10-schema.yaml"), Path.Combine(profile.FullName, "11-schema.yaml"));
            if (planMapping)
                File.Copy(Path.Combine(examples, "50-materialization.yaml"), Path.Combine(profile.FullName, "12-materialization.yaml"));
            // Neither variant installs the Store.
            var definition = """
                apiVersion: agentstration.io/v1
                kind: Projection
                metadata: { name: review-native }
                definition:
                  displayName: Native projection
                  dataSources:
                    - name: reference
                      dataSource: { name: native-source, scopeRef: /instance }
                      refreshIfNecessary: true
                  projectionFlow: { name: investigation-reference-projection-flow, version: 1.0.0, useActiveVersion: false }
                  retrievalFlow: { name: knowledge-retrieval-builtin, scopeRef: /instance }
                  materializationBinding:
                    materialization: { name: preview-postgresql-documents, version: 1.0.0 }
                    store: { name: review-missing-store }
                    modelVersion: 1.0.0
                """;
            await File.WriteAllTextAsync(Path.Combine(profile.FullName, "20-projection.yaml"), definition);
            await using var factory = Factory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Agentstration:Bootstrap:Path", catalog.FullName);
                builder.UseSetting("Agentstration:Aep:SecretAccess:PublicBaseUrl", "http://localhost");
            });
            await using var worker = await AwpTestWorker.StartAsync(factory);
            var services = factory.Services;
            var fixture = await PrepareAsync(services);
            using var caller = services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
            var input = await services.GetRequiredService<DataSourceManagementService>().CreateAsync(
                Source("native-source", fixture, JsonSerializer.SerializeToElement(new { dataset = "direct result" })), default);
            Assert.IsNotNull(input.Value.Definition.Dataset);
            Assert.IsNull(input.Value.Definition.Dataset.Structured?.Destination);
            var bootstrap = services.GetRequiredService<IBootstrapProfileApiService>();
            var selection = new BootstrapProfileSelection(["review-projection"]);
            var actor = fixture.Context.PrincipalId;
            var preview = await bootstrap.PreviewAsync(selection, actor, default);
            var flows = services.GetRequiredService<Agentstration.Flows.Application.FlowService>();
            Assert.IsFalse(preview.CanApply);
            Assert.AreEqual(BootstrapResourceDisposition.Invalid,
                preview.Resources.Single(x => x.Kind == ProjectionKinds.Projection).Disposition,
                string.Join("\n", preview.Resources.Select(item => item.Message)));
            Assert.IsNull(await flows.GetExactAsync(Owner, new("investigation-reference-projection-flow"), default));
        }
        finally { catalog.Delete(recursive: true); }
    }
}
