using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static Agentstration.TestFixtures.PackArchiveFixtures;

namespace Agentstration.Management.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class FlowManagedManifestHttpTests
{
    private static readonly ResourceNamespace Namespace = new PackIdentity("agentstration", "test-pack").Namespace;
    private const string Contract = "connected-service-operation-acquisition/v1";

    [TestMethod]
    public async Task PackImportCannotAdoptAnExtensionFlowOrSilentlyReplaceAnInstalledPack()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseEnvironment("Testing").UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "false"));
        using var client = factory.CreateClient();
        var context = (await client.GetFromJsonAsync<ConsoleContextView>("/api/identity/context"))!.Context;
        var scope = ResourceScopeRef.Workspace(context.WorkspaceId);
        client.DefaultRequestHeaders.Add(PrincipalResolutionMiddleware.WorkspaceHeader, context.WorkspaceId.ToString("D"));
        client.DefaultRequestHeaders.Add(RequestContextMiddleware.ConsoleContextHeader, scope.Value);
        var identities = factory.Services.GetRequiredService<IIdentityStore>();
        var flows = factory.Services.GetRequiredService<FlowService>();
        var authority = ResourceGovernance.Extension("bundle-installation", "test-extension", "1.0.0");
        var bundle = new AepDataSourceProfileBundleContribution("ops", "Operations", "1.0.0",
            [ResourceManifestSerializer.ToYaml(Document("extension-flow", Namespace.Value, "supplied"))]);
        await using var services = factory.Services.CreateAsyncScope();
        var installer = ActivatorUtilities.CreateInstance<AepDataSourceProfileBundleInstaller>(services.ServiceProvider);
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context))
        using (factory.Services.GetRequiredService<IResourceGovernanceContext>().Push(authority))
        {
            var result = await installer.InstallAsync(bundle, new(context.TenantId, context.WorkspaceId),
                new Dictionary<string, ResourceReference>(), default);
            Assert.AreEqual(BootstrapResourceDisposition.Create, result.Resources.Single().Disposition);
        }

        await ImportAsync("supplied", collision: false, replace: false, "yaml", null);
        var packaged = await ReadAsync("pack-flow");
        var extension = await ReadAsync("extension-flow");
        Assert.AreEqual(ResourceManagementAuthorityKind.PackInstallation, packaged.Value.Governance.ManagedBy?.Kind);
        Assert.AreEqual(authority, extension.Value.Governance);
        foreach (var administrator in new[] { false, true })
        {
            if (administrator)
                await identities.AddPlatformAdministratorAsync(new PlatformAdministrator(context.PrincipalId, DateTimeOffset.UtcNow), default);
            Assert.AreEqual(administrator, await identities.IsPlatformAdministratorAsync(context.PrincipalId, default));
            foreach (var format in new[] { "json", "yaml" })
                foreach (var value in new string?[] { null, "local" })
                {
                    await ImportAsync(value, collision: false, replace: false, format, "pack_already_installed");
                    await ImportAsync(value, collision: true, replace: true, format, "pack_resource_conflict");
                    await AssertUnchangedAsync(packaged);
                    await AssertUnchangedAsync(extension);
                }
        }

        // An explicitly requested replacement that contains only the installation's own Flow may reconcile it.
        await ImportAsync("reconciled", collision: false, replace: true, "json", null);
        var updated = await ReadAsync("pack-flow");
        Assert.AreEqual(packaged.Value.Uid, updated.Value.Uid);
        Assert.AreEqual(packaged.Value.Governance, updated.Value.Governance);
        Assert.AreNotEqual(packaged.Value.MetadataETag, updated.Value.MetadataETag);
        Assert.AreEqual("reconciled", updated.Value.ResourceMetadata.Tags["team"]);
        Assert.AreEqual("reconciled", updated.Value.ResourceMetadata.Annotations["note"]);
        Assert.AreEqual(Contract, updated.Value.Metadata[FlowMetadataKeys.Contract]);
        await AssertUnchangedAsync(extension);

        async Task<StoredFlow> ReadAsync(string name) =>
            await flows.GetExactAsync(scope, new FlowId(name, Namespace), default) ?? throw new AssertFailedException(name);

        async Task AssertUnchangedAsync(StoredFlow previous)
        {
            var current = await ReadAsync(previous.Value.Id.Value);
            Assert.AreEqual(previous.Value.Uid, current.Value.Uid);
            Assert.AreEqual(previous.ETag, current.ETag);
            Assert.AreEqual(previous.Value.MetadataETag, current.Value.MetadataETag);
            Assert.AreEqual(previous.Value.Governance, current.Value.Governance);
            Assert.AreEqual("supplied", current.Value.ResourceMetadata.Tags["team"]);
            Assert.AreEqual("supplied", current.Value.ResourceMetadata.Annotations["note"]);
            Assert.AreEqual(Contract, current.Value.Metadata[FlowMetadataKeys.Contract]);
        }

        async Task ImportAsync(string? value, bool collision, bool replace, string format, string? error)
        {
            var files = new Dictionary<string, string>();
            void Include(string name)
            {
                var document = Document(name, "default", value);
                files[$"resources/{name}.{format}"] = format == "yaml"
                    ? ResourceManifestSerializer.ToYaml(document) : document.GetRawText();
            }
            Include("pack-flow");
            if (collision) Include("extension-flow");
            files["pack.yaml"] = Manifest(files.Keys.ToArray());
            using var archive = CreateZip(files);
            using var content = new ByteArrayContent(archive.ToArray());
            content.Headers.ContentType = new("application/zip");
            content.Headers.Add("X-Pack-File-Name", "flows.pack.zip");
            using var response = await client.PostAsync(replace ? "/api/packs?replaceExisting=true" : "/api/packs", content);
            Assert.AreEqual(error is null ? HttpStatusCode.Created : HttpStatusCode.Conflict,
                response.StatusCode, await response.Content.ReadAsStringAsync());
            if (error is not null)
                Assert.AreEqual(error, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("title").GetString());
        }
    }

    private static JsonElement Document(string name, string ns, string? value) => JsonSerializer.SerializeToElement(new
    {
        apiVersion = ResourceApiVersions.CoreV1,
        kind = FlowResourceKinds.Flow,
        metadata = new
        {
            name,
            @namespace = ns,
            tags = value is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["team"] = value },
            annotations = value is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["note"] = value }
        },
        definition = new
        {
            version = "1.0.0",
            publish = false,
            activate = false,
            spec = new { flowKind = "direct", target = new { kind = "agent", id = "assistant" } },
            metadata = new Dictionary<string, string> { [FlowMetadataKeys.Contract] = Contract }
        }
    });
}
