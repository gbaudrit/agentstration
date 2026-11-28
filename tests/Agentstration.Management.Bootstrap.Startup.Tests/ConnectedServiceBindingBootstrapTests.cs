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

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    [DataRow("instance")]
    [DataRow("tenant")]
    [DataRow("workspace")]
    public async Task ConnectedServiceBindingPlansItsProducerPinsNativeStorageAndReplaysWithoutMutation(string level)
    {
        using var directory = new TemporaryDirectory();
        await WriteConnectionBindingProfilesAsync(directory.Path, level);
        await using var factory = CompleteFactory(directory.Path, new(), null,
            services => services.Replace(ServiceDescriptor.Singleton<IStorageTypeAvailabilityProvider>(new BindingStorageAvailability())));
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
        using var directory = new TemporaryDirectory();
        await WriteConnectionBindingProfilesAsync(directory.Path, "instance");
        await using var factory = CompleteFactory(directory.Path, new(), null,
            services => services.Replace(ServiceDescriptor.Singleton<IStorageTypeAvailabilityProvider>(new BindingStorageAvailability())));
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
    public async Task GuidStartupReferenceBindsTheEarlierConnectionAndPreservesItOnReplay()
    {
        using var directory = new TemporaryDirectory();
        await WriteConnectionBindingProfilesAsync(directory.Path, "instance");
        var guid = Guid.NewGuid().ToString("D");
        var settings = Path.Combine(directory.Path, guid + ".appsettings.json");
        await File.WriteAllTextAsync(settings, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [guid] = new
            {
                Bootstrap = new
                {
                    InitialBootstrapEnabled = true,
                    ProfileReferences = new object[]
            {
                new { Path = Path.Combine(directory.Path, "binding-infrastructure") },
                new { Path = Path.Combine(directory.Path, "binding-consumer"), Bindings = new[]
                { new { Profile = "binding-consumer", Name = "database", Target = "binding-http", ScopeRef = "/instance" } } }
            }
                }
            }
        }));
        await using var factory = CompleteFactory(directory.Path, new(), null,
            services => services.Replace(ServiceDescriptor.Singleton<IStorageTypeAvailabilityProvider>(new BindingStorageAvailability())))
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Agentstration:Bootstrap:InitialBootstrapEnabled", "true");
                builder.UseSetting("Agentstration:Bootstrap:EnableAdditionalSettingsBootstrap", "true");
                builder.UseSetting("Agentstration:AdditionalSettings:0", settings);
            });
        using var client = factory.CreateClient();
        var state = factory.Services.GetRequiredService<BootstrapStartupState>();
        Assert.IsTrue(state.IsReady);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IResourceStore>();
        Guid storageId;
        using (scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            storageId = (await store.GetExactAsync<StorageResource>(new(ResourceScopeRef.Instance, ResourceNamespace.Default, "Storage", "binding-content"), default))!.Value.Uid;
            await scope.ServiceProvider.GetRequiredService<BootstrapStartupCoordinator>().ExecuteAsync(_ => Task.CompletedTask, default);
            Assert.AreEqual(storageId, (await store.GetExactAsync<StorageResource>(new(ResourceScopeRef.Instance, ResourceNamespace.Default, "Storage", "binding-content"), default))!.Value.Uid);
        }
    }

    [TestMethod]
    public async Task ConnectedServiceBindingRejectsMissingDuplicateUnknownAndWrongKindSelections()
    {
        using var directory = new TemporaryDirectory();
        await WriteConnectionBindingProfilesAsync(directory.Path, "instance");
        await using var factory = CompleteFactory(directory.Path, new(), null,
            services => services.Replace(ServiceDescriptor.Singleton<IStorageTypeAvailabilityProvider>(new BindingStorageAvailability())));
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
        using var directory = new TemporaryDirectory();
        await WriteConnectionBindingProfilesAsync(directory.Path, "instance");
        await using var factory = CompleteFactory(directory.Path, new(), null,
            services => services.Replace(ServiceDescriptor.Singleton<IStorageTypeAvailabilityProvider>(new BindingStorageAvailability())));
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
            await store.PutExactAsync(foreign, original with { Metadata = new() { Name = "foreign-http" }, ScopeRef = foreign, Uid = Guid.Empty, ETag = null }, null, true, default);
        }
        var preview = await management.PreviewAsync(new(["binding-consumer"], Bindings:
            [new("binding-consumer", "database", new("foreign-http", ResourceScopeRef.Workspace(actor.WorkspaceId)))]), actor.PrincipalId, default);
        Assert.IsFalse(preview.CanApply);
        var options = await management.GetBindingTargetsAsync(null, BootstrapBindingTargetKind.ConnectedService, ["binding-consumer"], actor.PrincipalId, default);
        Assert.IsFalse(options.Any(option => option.Name == "foreign-http"));
        Assert.IsTrue(options.Any(option => option.Name == "binding-http" && option.ScopeRef == ResourceScopeRef.Instance));
    }

    private static async Task WriteConnectionBindingProfilesAsync(string root, string level)
    {
        var producer = Directory.CreateDirectory(Path.Combine(root, "binding-infrastructure")).FullName;
        var consumer = Directory.CreateDirectory(Path.Combine(root, "binding-consumer")).FullName;
        await File.WriteAllTextAsync(Path.Combine(producer, "profile.yaml"), Profile("binding-infrastructure", level));
        await File.WriteAllTextAsync(Path.Combine(consumer, "profile.yaml"), Profile("binding-consumer", level) + "\n  bindings:\n    - {name: database, targetKind: connectedService, required: true}\n");
        var schema = JsonSerializer.SerializeToElement(new { type = "object" });
        await File.WriteAllTextAsync(Path.Combine(producer, "10-type.yaml"), $$"""
            apiVersion: agentstration.io/v1
            kind: StorageType
            metadata: {name: binding-storage}
            definition:
              displayName: Binding storage
              preferredVersion: 1.0.0
              versions:
                - version: 1.0.0
                  schemaDigest: {{StorageDigests.Schema(schema)}}
                  configurationSchema: {type: object}
                  envelopeSchemaDigest: {{StorageDigests.Schema(schema)}}
                  envelopeSchema: {type: object}
                  requiresConnectedService: true
            """);
        var serviceType = level == "instance" ? "{name: http-endpoint, scopeRef: /instance, version: 1.0.0}" : "{name: binding-http-type, version: 1.0.0}";
        await File.WriteAllTextAsync(Path.Combine(producer, "20-service.yaml"), $$"""
            apiVersion: agentstration.io/v1
            kind: ConnectedService
            metadata: {name: binding-http}
            definition:
              displayName: Binding HTTP
              type: {resourceRef: {{serviceType}}}
              options: {}
              bindings:
                - {inputId: baseUrl, kind: literal, literal: 'https://example.invalid/'}
            """);
        await File.WriteAllTextAsync(Path.Combine(consumer, "10-storage.yaml"), """
            apiVersion: agentstration.io/v1
            kind: Storage
            metadata: {name: binding-content}
            definition:
              displayName: Binding content
              type: {resourceRef: {name: binding-storage, version: 1.0.0}}
              configuration: {}
              envelope: {}
              connectedService: {binding: database}
            """);
    }

    private sealed class BindingStorageAvailability : IStorageTypeAvailabilityProvider
    {
        public Task<bool> IsAvailableAsync(StorageTypeResource type, StorageTypeVersionDescriptor version, CancellationToken cancellationToken) => Task.FromResult(true);
    }
}
