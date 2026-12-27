using System.Text.Json;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using static Agentstration.Management.Tests.BootstrapApplicationTestFixture;
using static Agentstration.Management.Tests.BootstrapConnectedServiceBindingFixture;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConnectedServiceBindingPlansACollectionSchemaBeforeItIsPublished(bool existingConnection)
    {
        using var directory = new PlanCatalog();
        await WriteConnectionBindingProfilesAsync(directory.Path, "instance", includeCollectionSchema: true);
        await using var factory = BindingFactory(directory.Path);
        using var client = factory.CreateClient();
        var actor = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        await using var scope = factory.Services.CreateAsyncScope();
        var management = scope.ServiceProvider.GetRequiredService<BootstrapProfileManagementService>();
        if (existingConnection)
        {
            var producer = new BootstrapProfileSelection(["binding-infrastructure"]);
            var producerPreview = await management.PreviewAsync(producer, actor.PrincipalId, default);
            Assert.AreEqual(BootstrapApplicationStatus.Succeeded,
                (await management.ApplyAsync(producer, producerPreview.Digest, actor.PrincipalId, default)).Definition.Status);
        }
        var consumer = new BootstrapProfileApplication("binding-consumer", Bindings:
            [new("binding-consumer", "database", new("binding-http", ResourceScopeRef.Instance),
                TargetProfile: existingConnection ? null : "binding-infrastructure")]);
        var selection = new BootstrapProfileSelection([], Applications: existingConnection
            ? [consumer] : [new("binding-infrastructure"), consumer]);
        if (existingConnection)
        {
            var path = Path.Combine(directory.Path, "binding-consumer", "20-store.yaml");
            var original = await File.ReadAllTextAsync(path);
            const string reference = "name: binding-document-schema, scopeRef: /instance, namespace: default, version: 1.0.0";
            foreach (var invalid in new[]
            {
                reference.Replace("version: 1.0.0", "version: 2.0.0", StringComparison.Ordinal),
                reference.Replace("namespace: default", "namespace: other", StringComparison.Ordinal),
                reference.Replace("scopeRef: /instance", "scopeRef: /workspaces/00000000-0000-4000-8000-000000000001", StringComparison.Ordinal)
            })
            {
                await File.WriteAllTextAsync(path, original.Replace(reference, invalid, StringComparison.Ordinal));
                Assert.IsFalse((await management.PreviewAsync(selection, actor.PrincipalId, default)).CanApply);
            }
            await File.WriteAllTextAsync(path, original);
        }
        var preview = await management.PreviewAsync(selection, actor.PrincipalId, default);
        Assert.IsTrue(preview.CanApply, string.Join(',', preview.Resources.Select(row => row.Message)));
        using (scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            Assert.IsNull(await scope.ServiceProvider.GetRequiredService<IResourceStore>().GetExactAsync<StorageResource>(
                new(ResourceScopeRef.Instance, ResourceNamespace.Default, "Storage", "binding-content"), default));
        var result = await management.ApplyAsync(selection, preview.Digest, actor.PrincipalId, default);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, result.Definition.Status,
            string.Join(',', result.Definition.Resources.Select(row => row.Failure?.Code)));
        using (scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            var store = (await scope.ServiceProvider.GetRequiredService<IResourceStore>().GetExactAsync<Agentstration.Stores.StoreResource>(
                new(ResourceScopeRef.Instance, ResourceNamespace.Default, "Store", "binding-documents"), default))!.Value;
            Assert.IsNotNull(store.Definition.Collections.Single().SchemaSnapshot);
        }
        var replay = await management.PreviewAsync(selection, actor.PrincipalId, default);
        Assert.IsTrue(replay.CanApply);
        Assert.IsTrue(replay.Resources.All(row => row.Disposition == BootstrapResourceDisposition.Skip));
    }

    [TestMethod]
    [DataRow("instance")]
    [DataRow("tenant")]
    [DataRow("workspace")]
    public async Task ConnectedServiceBindingPlansItsProducerPinsNativeStorageAndReplaysWithoutMutation(string level)
    {
        using var directory = new PlanCatalog();
        await WriteConnectionBindingProfilesAsync(directory.Path, level);
        await using var factory = BindingFactory(directory.Path);
        using var client = factory.CreateClient();
        var actor = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        var target = level == "instance" ? null : new BootstrapApplicationTarget(actor.TenantId, level == "workspace" ? actor.WorkspaceId : null);
        var owner = level == "instance" ? ResourceScopeRef.Instance : level == "tenant" ? ResourceScopeRef.Tenant(actor.TenantId) : ResourceScopeRef.Workspace(actor.WorkspaceId);
        BootstrapProfileApplication[] applications = [new("binding-infrastructure", target), new("binding-consumer", target,
            [new("binding-consumer", "database", new("binding-http"), TargetProfile: "binding-infrastructure")])];
        await using var scope = factory.Services.CreateAsyncScope();
        var management = scope.ServiceProvider.GetRequiredService<BootstrapProfileManagementService>();
        if (level != "instance")
            using (scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            {
                var types = scope.ServiceProvider.GetRequiredService<ConnectedServiceTypeManagementService>();
                var original = (await types.GetExactAsync(ResourceScopeRef.Instance, ResourceNamespace.Default, "http-endpoint", default))!.Value;
                await types.CreateAsync(new ConnectedServiceTypeResource
                {
                    ApiVersion = original.ApiVersion,
                    Kind = original.Kind,
                    ScopeRef = owner,
                    Metadata = new() { Name = "binding-http-type" },
                    Definition = original.Definition with { Versions = original.Definition.Versions.Select(version => version with { OperationDiscovery = null }).ToArray() }
                }, default);
            }
        var options = await management.GetPlanBindingTargetsAsync(new(null, BootstrapBindingTargetKind.ConnectedService, [],
            Applications: applications, ConsumerProfile: "binding-consumer"), actor.PrincipalId, default);
        Assert.IsTrue(options.Any(option => option.Name == "binding-http" && option.TargetProfile == "binding-infrastructure"));
        var selection = new BootstrapProfileSelection([], Applications: applications);
        var preview = await management.PreviewAsync(selection, actor.PrincipalId, default);
        Assert.IsTrue(preview.CanApply, string.Join(',', preview.Resources.Select(row => row.Message)));
        using (scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            Assert.IsNull(await scope.ServiceProvider.GetRequiredService<IResourceStore>().GetExactAsync<ConnectedServiceResource>(
                new(owner, ResourceNamespace.Default, "ConnectedService", "binding-http"), default));
        var applied = await management.ApplyAsync(selection, preview.Digest, actor.PrincipalId, default);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, applied.Definition.Status,
            string.Join(',', applied.Definition.Resources.Select(row => row.Failure?.Code)));
        Guid identity;
        using (scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            var store = scope.ServiceProvider.GetRequiredService<IResourceStore>();
            var service = (await store.GetExactAsync<ConnectedServiceResource>(new(owner, ResourceNamespace.Default, "ConnectedService", "binding-http"), default))!.Value;
            var storage = (await store.GetExactAsync<StorageResource>(new(owner, ResourceNamespace.Default, "Storage", "binding-content"), default))!.Value;
            identity = storage.Uid;
            Assert.AreEqual(service.Uid, storage.Definition.ConnectedService!.ServiceUid);
            Assert.AreEqual(owner, storage.Definition.ConnectedService.Service.ScopeRef);
            Assert.DoesNotContain("resourceRef", JsonSerializer.Serialize(storage.Definition), StringComparison.Ordinal);
        }
        var replay = await management.PreviewAsync(selection, actor.PrincipalId, default);
        Assert.IsTrue(replay.CanApply);
        Assert.IsTrue(replay.Resources.All(row => row.Disposition == BootstrapResourceDisposition.Skip));
        var repeated = await management.ApplyAsync(selection, replay.Digest, actor.PrincipalId, default);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, repeated.Definition.Status);
        using (scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            Assert.AreEqual(identity, (await scope.ServiceProvider.GetRequiredService<IResourceStore>().GetExactAsync<StorageResource>(
                new(owner, ResourceNamespace.Default, "Storage", "binding-content"), default))!.Value.Uid);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConnectedServiceBindingRejectsChangedOrUnavailableServiceAfterReview(bool deactivate)
    {
        using var directory = new PlanCatalog();
        await WriteConnectionBindingProfilesAsync(directory.Path, "instance");
        await using var factory = BindingFactory(directory.Path);
        using var client = factory.CreateClient();
        var actor = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        await using var scope = factory.Services.CreateAsyncScope();
        var management = scope.ServiceProvider.GetRequiredService<BootstrapProfileManagementService>();
        var producer = new BootstrapProfileSelection(["binding-infrastructure"]);
        var first = await management.PreviewAsync(producer, actor.PrincipalId, default);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, (await management.ApplyAsync(producer, first.Digest, actor.PrincipalId, default)).Definition.Status);
        var consumer = new BootstrapProfileSelection(["binding-consumer"], Bindings: [new("binding-consumer", "database", new("binding-http", ResourceScopeRef.Instance))]);
        var reviewed = await management.PreviewAsync(consumer, actor.PrincipalId, default);
        Assert.IsTrue(reviewed.CanApply);
        using (scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            var services = scope.ServiceProvider.GetRequiredService<ConnectedServiceManagementService>();
            var service = (await services.GetExactAsync(ResourceScopeRef.Instance, "binding-http", default))!;
            if (deactivate) await services.DeactivateAsync(ResourceScopeRef.Instance, "binding-http", service.ETag, default);
            else await services.PutExactAsync(ResourceScopeRef.Instance, ResourceNamespace.Default, "binding-http", service.Value.Definition with { DisplayName = "Changed after review" }, service.ETag, default);
        }
        await Assert.ThrowsAsync<DeclarativeBootstrapException>(() => management.ApplyAsync(consumer, reviewed.Digest, actor.PrincipalId, default));
        using (scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            Assert.IsNull(await scope.ServiceProvider.GetRequiredService<IResourceStore>().GetExactAsync<StorageResource>(
                new(ResourceScopeRef.Instance, ResourceNamespace.Default, "Storage", "binding-content"), default));
    }

    [TestMethod]
    public async Task ConnectedServiceBindingRejectsMissingDuplicateUnknownAndWrongKindSelections()
    {
        using var directory = new PlanCatalog();
        await WriteConnectionBindingProfilesAsync(directory.Path, "instance");
        await using var factory = BindingFactory(directory.Path);
        using var client = factory.CreateClient();
        var actor = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        await using var scope = factory.Services.CreateAsyncScope();
        var management = scope.ServiceProvider.GetRequiredService<BootstrapProfileManagementService>();
        var producer = new BootstrapProfileSelection(["binding-infrastructure"]);
        var first = await management.PreviewAsync(producer, actor.PrincipalId, default);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, (await management.ApplyAsync(producer, first.Digest, actor.PrincipalId, default)).Definition.Status);
        var valid = new BootstrapBindingSelection("binding-consumer", "database", new("binding-http", ResourceScopeRef.Instance));
        foreach (var bindings in new BootstrapBindingSelection[][] { [], [valid, valid], [valid with { Name = "undeclared" }] })
            await Assert.ThrowsAsync<DeclarativeBootstrapException>(() => management.PreviewAsync(new(["binding-consumer"], Bindings: bindings), actor.PrincipalId, default));
        foreach (var name in new[] { "missing", "binding-storage" })
        {
            var invalid = await management.PreviewAsync(new(["binding-consumer"], Bindings: [valid with { Target = new(name, ResourceScopeRef.Instance) }]), actor.PrincipalId, default);
            Assert.IsFalse(invalid.CanApply);
        }
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() => management.GetBindingTargetsAsync(null,
            BootstrapBindingTargetKind.ConnectedService, ["binding-consumer"], Guid.NewGuid(), default));
        using (scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            Assert.IsNull(await scope.ServiceProvider.GetRequiredService<IResourceStore>().GetExactAsync<StorageResource>(
                new(ResourceScopeRef.Instance, ResourceNamespace.Default, "Storage", "binding-content"), default));
    }

    [TestMethod]
    public async Task ConnectedServiceBindingCannotUseAWorkspaceConnectionFromAnInstanceConsumer()
    {
        using var directory = new PlanCatalog();
        await WriteConnectionBindingProfilesAsync(directory.Path, "instance");
        await using var factory = BindingFactory(directory.Path);
        using var client = factory.CreateClient();
        var actor = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
        await using var scope = factory.Services.CreateAsyncScope();
        var management = scope.ServiceProvider.GetRequiredService<BootstrapProfileManagementService>();
        var producer = new BootstrapProfileSelection(["binding-infrastructure"]);
        var first = await management.PreviewAsync(producer, actor.PrincipalId, default);
        await management.ApplyAsync(producer, first.Digest, actor.PrincipalId, default);
        using (scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            var store = scope.ServiceProvider.GetRequiredService<IResourceStore>();
            var original = (await store.GetExactAsync<ConnectedServiceResource>(new(ResourceScopeRef.Instance, ResourceNamespace.Default, "ConnectedService", "binding-http"), default))!.Value;
            var foreign = ResourceScopeRef.Workspace(actor.WorkspaceId);
            await store.PutExactAsync(foreign, original with
            {
                Metadata = new() { Name = "foreign-http" },
                ScopeRef = foreign,
                Uid = Guid.Empty,
                ETag = null,
                Governance = ResourceGovernance.User
            }, null, true, default);
        }
        var preview = await management.PreviewAsync(new(["binding-consumer"], Bindings:
            [new("binding-consumer", "database", new("foreign-http", ResourceScopeRef.Workspace(actor.WorkspaceId)))]), actor.PrincipalId, default);
        Assert.IsFalse(preview.CanApply);
        var options = await management.GetBindingTargetsAsync(null, BootstrapBindingTargetKind.ConnectedService, ["binding-consumer"], actor.PrincipalId, default);
        Assert.IsFalse(options.Any(option => option.Name == "foreign-http"));
        Assert.IsTrue(options.Any(option => option.Name == "binding-http" && option.ScopeRef == ResourceScopeRef.Instance));
    }

}
