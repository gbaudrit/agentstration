using System.Text;
using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Infrastructure.Api;
using Agentstration.Infrastructure.Provisioning;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class SourceParameterMaterializationStorageTests
{
    [TestMethod]
    [DataRow(false, DisplayName = "Local receipt on SQLite")]
    [DataRow(true, DisplayName = "Local receipt on PostgreSQL")]
    public async Task LocalParameterReceiptsRetainExactInstallationAndNativeIdentityAsync(bool postgres)
    {
        var root = Directory.CreateTempSubdirectory("agentstration-local-receipt-");
        try
        {
            var connection = postgres ? Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES")
                : $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            if (string.IsNullOrWhiteSpace(connection))
                Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");
            await ExerciseLocalAsync(root, connection, postgres, TestContext.CancellationToken);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task ExerciseLocalAsync(DirectoryInfo root, string connection, bool postgres, CancellationToken token)
    {
        const string caption = "Exact local fixture caption";
        const string catalogName = "unit-resources";
        const string entryPath = "private-directory/caption.json";
        const string managedPath = "private-directory/managed-caption.json";
        var directory = root.CreateSubdirectory("resource-manifests");
        directory.CreateSubdirectory("private-directory");
        var path = Path.Combine(directory.FullName, entryPath);
        var indexPath = Path.Combine(directory.FullName, "catalog.yaml");
        var manifest = Encoding.UTF8.GetBytes($$$"""
            {"kind":"Parameter","apiVersion":"agentstration.io/v1","metadata":{"name":"caption"},
                "definition":{"valueType":"string","displayName":"Caption","value":"{{{caption}}}"}}
            """);
        using var document = JsonDocument.Parse(manifest);
        var entry = new ResourceManifestCatalogEntry
        {
            Identity = new(ParameterResourceKinds.Parameter, ResourceNamespace.Default, "caption", "2.0.0", "fr-FR"),
            Path = entryPath,
            ContentDigest = ResourceManifestCatalogReader.Digest(manifest),
            CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(document.RootElement)
        };
        var managed = entry with
        {
            Identity = entry.Identity with { Version = "3.0.0" },
            Path = managedPath,
            ManagementIntent = ResourceManifestManagementIntent.ExtensionManaged
        };
        byte[] IndexBytes(ResourceManifestCatalogEntry advertised) => JsonSerializer.SerializeToUtf8Bytes(new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind = ResourceManifestCatalogContract.Kind,
            metadata = new { name = catalogName },
            definition = new { entries = new[] { advertised, managed } }
        }, JsonSerializerOptions.Web);
        var index = IndexBytes(entry);
        await File.WriteAllBytesAsync(indexPath, index, token);
        await File.WriteAllBytesAsync(path, manifest, token);
        await File.WriteAllBytesAsync(Path.Combine(directory.FullName, managedPath), manifest, token);
        var local = new LocalResourceManifestCatalog(new([new ParameterManifestDefinitionValidator()]), directory.FullName, "catalog.yaml");

        var actorA = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var actorB = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var workspaceA = ResourceScopeRef.Workspace(actorA.WorkspaceId);
        var workspaceB = ResourceScopeRef.Workspace(actorB.WorkspaceId);
        LocalResourceCatalogSelector selector;
        ResourceCatalogMaterializationReceipt first;
        ResourceCatalogMaterializationReceipt second;
        await using (var host = CreateHost(connection, postgres, actorA, actorB))
        {
            await InitializeStorageAsync(host, postgres, token);
            var installation = Installation(host);
            await installation.InitializeAsync(token);
            var installed = await installation.ReadAsync(token);
            var pin = (await local.BrowseAsync(token)).Pin;
            selector = new(new(pin.Identity, entry.Identity), installed, pin.IndexDigest, entry.ContentDigest, entry.CanonicalDigest);
            Assert.AreNotEqual(selector.ContentDigest, selector.CanonicalDigest);
            var identities = host.GetRequiredService<IIdentityStore>();
            await SeedWorkspaceAsync(identities, actorA, token);
            await SeedWorkspaceAsync(identities, actorB, token);
            await GrantPlatformAdministratorAsync(identities, actorA, token);

            var context = host.GetRequiredService<CurrentRequestContext>();
            var receiptStore = new ConcurrentReceiptGate(host.GetRequiredService<IResourceCatalogMaterializationStore>(), workspaceA);
            var (materializer, parameters) = Materializer(host, receiptStore);
            var provision = new LocalParameterProvisioning(new(local, installation, context,
                host.GetRequiredService<IPlatformAuthorizationService>()), materializer);

            using (context.Push(actorB))
            {
                var denied = await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => provision.MaterializeAsync(selector, workspaceB, token));
                StringAssert.Contains(denied.Message, "platform/admin");
                Assert.IsNull(await parameters.GetExactAsync(workspaceB, entry.Identity.Name, token));
            }
            await GrantPlatformAdministratorAsync(identities, actorB, token);

            using (context.Push(actorA))
            {
                await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => provision.MaterializeAsync(selector, workspaceB, token));
                await AssertCatalogIssueAsync("catalog_origin_pin_mismatch", () => provision.MaterializeAsync(
                    selector with { Installation = new(Guid.NewGuid()) }, workspaceA, token));
                await AssertCatalogIssueAsync("catalog_reference_invalid", () => provision.MaterializeAsync(
                    selector with { Reference = selector.Reference with { Catalog = new("source.acme.official", catalogName) } }, workspaceA, token));
                await AssertCatalogIssueAsync("catalog_reference_invalid", () => provision.MaterializeAsync(
                    selector with { Reference = selector.Reference with { Manifest = entry.Identity with { Kind = "Flow" } } }, workspaceA, token));
                await AssertCatalogIssueAsync("manifest_version_missing", () => provision.MaterializeAsync(
                    selector with { Reference = selector.Reference with { Manifest = entry.Identity with { Namespace = new("other") } } }, workspaceA, token));
                await AssertCatalogIssueAsync("manifest_version_missing", () => provision.MaterializeAsync(
                    selector with { Reference = selector.Reference with { Manifest = entry.Identity with { Locale = "neutral" } } }, workspaceA, token));
                await AssertCatalogIssueAsync("manifest_catalog_pin_mismatch", () => provision.MaterializeAsync(
                    selector with { IndexDigest = selector.ContentDigest }, workspaceA, token));
                await AssertCatalogIssueAsync("catalog_content_pin_mismatch", () => provision.MaterializeAsync(
                    selector with { ContentDigest = selector.CanonicalDigest }, workspaceA, token));
                await AssertCatalogIssueAsync("catalog_content_pin_mismatch", () => provision.MaterializeAsync(
                    selector with { CanonicalDigest = selector.ContentDigest }, workspaceA, token));
                await AssertCatalogIssueAsync("catalog_management_authority_unavailable", () => provision.MaterializeAsync(
                    selector with { Reference = selector.Reference with { Manifest = managed.Identity } }, workspaceA, token));

                // Formatting drift keeps the semantic fingerprint and still fails the raw pin.
                var altered = manifest.Concat(new[] { (byte)'\n' }).ToArray();
                await File.WriteAllBytesAsync(path, altered, token);
                await AssertCatalogIssueAsync("manifest_content_mismatch", () => provision.MaterializeAsync(selector, workspaceA, token));
                var changedIndex = IndexBytes(entry with { ContentDigest = ResourceManifestCatalogReader.Digest(altered) });
                await File.WriteAllBytesAsync(indexPath, changedIndex, token);
                await AssertCatalogIssueAsync("manifest_version_conflict", () => provision.MaterializeAsync(
                    selector with { IndexDigest = ResourceManifestCatalogReader.Digest(changedIndex) }, workspaceA, token));
                await File.WriteAllBytesAsync(indexPath, index, token);
                await File.WriteAllBytesAsync(path, manifest, token);
                Assert.IsNull(await parameters.GetExactAsync(workspaceA, entry.Identity.Name, token));

                var attempts = await Task.WhenAll(provision.MaterializeAsync(selector, workspaceA, token),
                    provision.MaterializeAsync(selector, workspaceA, token));
                Assert.AreEqual(2, receiptStore.InitialLookups);
                Assert.AreEqual(1, attempts.Count(attempt => attempt.Created));
                first = attempts[0].Receipt;
                Assert.AreEqual(first.Native, attempts[1].Receipt.Native);
                Assert.AreEqual(first.Native, (await provision.MaterializeAsync(selector, workspaceA, token)).Receipt.Native);
            }

            using (context.Push(actorB))
            {
                var existing = await parameters.CreateAsync(new ParameterResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = ParameterResourceKinds.Parameter,
                    ScopeRef = workspaceB,
                    Metadata = new() { Name = entry.Identity.Name },
                    Definition = new() { DisplayName = "Caption", ValueType = ParameterValueType.Text, Value = JsonSerializer.SerializeToElement(caption) }
                }, token);
                await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => provision.MaterializeAsync(selector, workspaceB, token));
                Assert.AreEqual(existing.Value.Uid, (await parameters.GetExactAsync(workspaceB, entry.Identity.Name, token))?.Value.Uid);
                await parameters.DeleteExactAsync(workspaceB, entry.Identity.Name, existing.ETag, token);
                second = (await provision.MaterializeAsync(selector, workspaceB, token)).Receipt;
                Assert.AreNotEqual(first.Native.Uid, second.Native.Uid);
                Assert.AreEqual(first.Proof.Fingerprint(), second.Proof.Fingerprint());
            }
        }

        File.Delete(path);
        await using var restarted = CreateHost(connection, postgres, actorA, actorB);
        var currentInstallation = Installation(restarted);
        Assert.AreEqual(selector.Installation, await currentInstallation.ReadAsync(token));
        var restartedStore = restarted.GetRequiredService<IResourceCatalogMaterializationStore>();
        var (restartedMaterializer, restartedParameters) = Materializer(restarted, restartedStore);
        var restartedContext = restarted.GetRequiredService<CurrentRequestContext>();
        var restartedProvision = new LocalParameterProvisioning(new(local, currentInstallation, restartedContext,
            restarted.GetRequiredService<IPlatformAuthorizationService>()), restartedMaterializer);
        using (restartedContext.Push(actorA))
        {
            var fingerprint = first.Proof.Fingerprint();
            Assert.AreEqual(first.Native, await restartedProvision.VerifyNativeReferenceAsync(fingerprint, workspaceA, token));
            var receipt = await restartedStore.FindCatalogMaterializationAsync(workspaceA, fingerprint, token);
            Assert.IsNotNull(receipt);
            Assert.AreEqual(first.Native, receipt.Native);
            Assert.AreEqual(selector.Reference, receipt.Proof.Reference);
            Assert.AreEqual(selector.IndexDigest, receipt.Proof.IndexDigest);
            Assert.AreEqual(selector.ContentDigest, receipt.Proof.ContentDigest);
            Assert.AreEqual(selector.CanonicalDigest, receipt.Proof.CanonicalDigest);
            Assert.AreEqual(LocalParameterProvisioning.LocalOriginFormat, receipt.Proof.Origin.Format);
            Assert.AreEqual(ResourceScopeRef.Instance, receipt.Proof.Origin.Scope);
            Assert.AreEqual(selector.Installation.Value, receipt.Proof.Origin.Details.GetProperty("installationUid").GetGuid());
            Assert.IsNull(receipt.Proof.ManifestPath);
            var proofJson = JsonSerializer.Serialize(receipt.Proof, JsonSerializerOptions.Web);
            Assert.IsFalse(proofJson.Contains(caption, StringComparison.Ordinal));
            Assert.IsFalse(proofJson.Contains(entryPath, StringComparison.Ordinal));
            Assert.IsFalse(proofJson.Contains(directory.FullName, StringComparison.Ordinal));
            Assert.IsFalse(proofJson.Contains("\"manifestPath\"", StringComparison.Ordinal));
            Assert.IsFalse(proofJson.Contains("\"definition\"", StringComparison.Ordinal));

            var current = await restartedParameters.GetExactAsync(workspaceA, entry.Identity.Name, token);
            Assert.IsNotNull(current);
            Assert.AreEqual(ResourceGovernance.User, current.Value.Governance);
            var currentJson = JsonSerializer.Serialize(current.Value, JsonSerializerOptions.Web);
            Assert.IsFalse(currentJson.Contains(selector.IndexDigest, StringComparison.Ordinal));
            Assert.IsFalse(currentJson.Contains(selector.Installation.Value.ToString("D"), StringComparison.Ordinal));
            await AssertCatalogIssueAsync("manifest_version_missing", () => restartedProvision.MaterializeAsync(selector, workspaceA, token));
            var edited = await restartedParameters.PutExactAsync(workspaceA, entry.Identity.Name,
                current.Value.Definition with { Value = JsonSerializer.SerializeToElement("Edited") }, current.ETag, token);
            Assert.AreEqual(2L, edited.Value.Generation);
            await AssertCatalogIssueAsync("catalog_native_reference_stale", () => restartedProvision.VerifyNativeReferenceAsync(fingerprint, workspaceA, token));
            Assert.AreEqual(first.Native, (await restartedStore.FindCatalogMaterializationAsync(workspaceA, fingerprint, token))?.Native);
        }
        using (restartedContext.Push(actorB))
            Assert.AreEqual(second.Native, await restartedProvision.VerifyNativeReferenceAsync(second.Proof.Fingerprint(), workspaceB, token));
    }

    private static InstallationMetadata Installation(ServiceProvider host) => new(host.GetRequiredService<IResourceStore>(),
        host.GetRequiredService<IRequestContextScopeFactory>(), host.GetRequiredService<IResourceGovernanceContext>());

    private static async Task GrantPlatformAdministratorAsync(IIdentityStore identity, RequestContext actor, CancellationToken cancellationToken)
    {
        await identity.AddPrincipalAsync(new(actor.PrincipalId, PrincipalKind.Human, "Operator", null,
            PrincipalStatus.Active, DateTimeOffset.UnixEpoch), cancellationToken);
        await identity.AddPlatformAdministratorAsync(new(actor.PrincipalId, DateTimeOffset.UnixEpoch), cancellationToken);
    }

    private static async Task AssertCatalogIssueAsync(string code, Func<Task> operation)
    {
        var exception = await Assert.ThrowsExactlyAsync<ResourceValidationException>(operation);
        Assert.AreEqual(code, exception.Issues.Single().Code);
    }
}
