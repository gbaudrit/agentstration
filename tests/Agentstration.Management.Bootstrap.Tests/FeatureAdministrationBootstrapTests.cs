using System.Text.Json;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Tools;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task IndependentAdministrationProfileInitializesVerifiedFeaturesAndFutureSelection(bool includeFuture)
    {
        using var directory = new TemporaryDirectory();
        var initial = Directory.CreateDirectory(Path.Combine(directory.Path, "installation"));
        await File.WriteAllTextAsync(Path.Combine(initial.FullName, "00-topology.yaml"), Tenant("product", "Product") + "\n---\n" + Workspace("development", "Development", "product"));
        await using var factory = Factory(initial.FullName, InitialPassword);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var fixture = await SeedBootstrapFeaturesAsync(services);
        var profile = Directory.CreateDirectory(Path.Combine(directory.Path, "administration"));
        await File.WriteAllTextAsync(Path.Combine(profile.FullName, "profile.yaml"), Profile("administration", "instance"));
        await File.WriteAllTextAsync(Path.Combine(profile.FullName, "10-administration.yaml"), FeatureAdministrationYaml(includeFuture));
        var bootstrap = services.GetRequiredService<DeclarativeBootstrapService>();
        var selection = new BootstrapProfileSelection(["administration"]);
        var policies = services.GetRequiredService<IResourceAccessPolicyService>();
        var access = services.GetRequiredService<ToolAccessService>();
        var preview = await bootstrap.PreviewAsync(selection, default);
        Assert.IsTrue(preview.CanApply, string.Join(";", preview.Resources.Select(value => value.Message)));
        Assert.IsFalse(await access.IsEnabledAsync(fixture.Tool.Value, default), "Preview must never enable a Tool.");
        Assert.IsNull(await policies.GetAsync(fixture.Registration.Uid, default));
        var result = await bootstrap.ExecuteAsync(selection, default, expectedDigest: preview.Digest);
        Assert.IsNull(result.Error, result.Error);
        foreach (var detail in preview.Resources.SelectMany(value => value.Details ?? []))
        {
            Assert.IsNull(detail.Contract, "Feature administration is not a connection requirement.");
            Assert.IsNotNull(detail.Description);
        }
        Assert.IsTrue(await access.IsEnabledAsync(fixture.Tool.Value, default));
        var identities = services.GetRequiredService<IIdentityStore>();
        var tenant = await identities.FindTenantByNameAsync("product", default);
        var workspace = await identities.FindWorkspaceByNameAsync(tenant!.Id, "development", default);
        var consumer = ResourceScopeRef.Workspace(workspace!.Id);
        Assert.IsTrue((await policies.EvaluateAsync(ToolAccessService.Identity(fixture.Tool.Value), consumer, ResourceAccessAction.Use, default)).Allowed);
        var store = services.GetRequiredService<IResourceStore>();
        var unchanged = await store.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(ResourceScopeRef.Instance,
            ResourceNamespace.Default, "Tool", fixture.Tool.Value.Name), default);
        Assert.AreEqual(fixture.Tool.ETag, unchanged!.ETag);
        Assert.IsFalse(unchanged.Value.Definition.Enabled);
        StoredResource<ToolResource> future;
        using (services.GetRequiredService<IResourceGovernanceContext>().Push(fixture.Authority))
            future = await store.PutExactAsync(ResourceScopeRef.Instance, fixture.Tool.Value with
            { Uid = Guid.Empty, ETag = null, Metadata = new() { Name = "future-tool" }, Definition = fixture.Tool.Value.Definition with { ExternalId = "future" } }, null, true, default);
        Assert.AreEqual(includeFuture, await access.IsEnabledAsync(future.Value, default));
        Assert.AreEqual(includeFuture, (await policies.EvaluateAsync(ToolAccessService.Identity(future.Value), consumer, ResourceAccessAction.Use, default)).Allowed);
        var registration = await store.GetExactAsync<ExtensionRegistrationResource>(ScopedResourceAddress.Create(ResourceScopeRef.Instance,
            ResourceNamespace.Default, "ExtensionRegistration", "feature-extension"), default);
        await store.PutExactAsync(ResourceScopeRef.Instance, registration!.Value with
            { Definition = registration.Value.Definition with { DisplayName = "Refreshed registration" } }, registration.ETag, false, default);
        Assert.IsTrue((await policies.EvaluateAsync(ToolAccessService.Identity(fixture.Tool.Value), consumer, ResourceAccessAction.Use, default)).Allowed,
            "Administrative Extension access remains bound to its live exact UID across refreshes.");
        var states = services.GetRequiredService<IResourceOperationalStateStore>();
        await states.PutAsync(ToolAccessService.Identity(fixture.Tool.Value), false, null, default);
        var repeated = await bootstrap.ExecuteAsync(selection, default);
        Assert.IsNull(repeated.Error, repeated.Error);
        Assert.IsTrue(repeated.Resources.All(value => value.Disposition == BootstrapResourceDisposition.Skip));
        Assert.IsFalse(await access.IsEnabledAsync(fixture.Tool.Value, default), "Bootstrap must preserve explicit administrative deactivation.");
        var parent = (await policies.GetAsync(fixture.Registration.Uid, default))!;
        await policies.PutAsync(parent.Policy with { AllDescendantActions = [] }, parent.ETag, default);
        Assert.IsFalse((await policies.EvaluateAsync(ToolAccessService.Identity(fixture.Tool.Value), consumer, ResourceAccessAction.Use, default)).Allowed);
    }

    [TestMethod]
    public async Task ActivationUsesExactContributionIdentityAndRejectsChangedReviewedInventory()
    {
        using var directory = new TemporaryDirectory();
        await using var factory = Factory(directory.Path, InitialPassword);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var fixture = await SeedBootstrapFeaturesAsync(services);
        var profile = Directory.CreateDirectory(Path.Combine(Directory.GetParent(directory.Path)!.FullName, directory.Path.Split(Path.DirectorySeparatorChar).Last() + "-rules"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(profile.FullName, "profile.yaml"), Profile(profile.Name, "instance"));
            await File.WriteAllTextAsync(Path.Combine(profile.FullName, "10-activation.yaml"), """
                apiVersion: agentstration.io/v1
                kind: ResourceActivation
                metadata: { name: exact-read }
                definition:
                  resource:
                    extensionRef:
                      registration: { id: tests.bootstrap-features }
                      contribution: { kind: Tool, id: read }
                  enabled: true
                """);
            var bootstrap = services.GetRequiredService<DeclarativeBootstrapService>();
            var selection = new BootstrapProfileSelection([profile.Name]);
            var preview = await bootstrap.PreviewAsync(selection, default);
            Assert.IsTrue(preview.CanApply, string.Join(";", preview.Resources.Select(value => value.Message)));
            var store = services.GetRequiredService<IResourceStore>();
            using (services.GetRequiredService<IResourceGovernanceContext>().Push(fixture.Authority))
                await store.PutExactAsync(ResourceScopeRef.Instance, fixture.Tool.Value with
                { Definition = fixture.Tool.Value.Definition with { Description = "changed after review" } }, fixture.Tool.ETag, false, default);
            var rejected = await bootstrap.ExecuteAsync(selection, default, expectedDigest: preview.Digest);
            Assert.IsNotNull(rejected.Error);
            Assert.IsNull(await services.GetRequiredService<IResourceOperationalStateStore>().GetAsync(ToolAccessService.Identity(fixture.Tool.Value), default));
        }
        finally { Directory.Delete(profile.FullName, true); }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AdministrationPrecedesConsumerValidationInManualAndInitialBootstrap(bool initialBootstrap)
    {
        using var directory = new TemporaryDirectory();
        var initial = Directory.CreateDirectory(Path.Combine(directory.Path, "installation"));
        var consumer = new ExtensionConsumerHandler();
        await using var factory = Factory(initial.FullName, InitialPassword, services =>
            services.AddSingleton<IBootstrapResourceHandler>(consumer));
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var fixture = await SeedBootstrapFeaturesAsync(services);
        var profile = Directory.CreateDirectory(Path.Combine(directory.Path, "administration"));
        await File.WriteAllTextAsync(Path.Combine(profile.FullName, "profile.yaml"), Profile("administration", "instance"));
        await File.WriteAllTextAsync(Path.Combine(profile.FullName, "10-administration.yaml"), FeatureAdministrationYaml(false));
        await File.WriteAllTextAsync(Path.Combine(profile.FullName, "20-consumer.yaml"), Resource("ExtensionConsumer", "after-administration",
            "{\"tool\":{\"extensionContribution\":{\"extensionId\":\"tests.bootstrap-features\",\"kind\":\"Tool\",\"contributionId\":\"read\"}}}"));
        var bootstrap = services.GetRequiredService<DeclarativeBootstrapService>();
        var selection = new BootstrapProfileSelection(["administration"]);
        var preview = await bootstrap.PreviewAsync(selection, default);
        Assert.IsTrue(preview.CanApply, string.Join(";", preview.Resources.Select(value => value.Message)));
        Assert.IsTrue(preview.Resources.Single(value => value.Kind == "ExtensionConsumer").ValidationDeferred);
        Assert.AreEqual(0, consumer.Applied);
        Assert.IsFalse(await services.GetRequiredService<ToolAccessService>().IsEnabledAsync(fixture.Tool.Value, default));
        if (initialBootstrap)
        {
            services.GetRequiredService<IConfiguration>()["Agentstration:Bootstrap:InitialProfiles:0"] = "administration";
            var startup = services.GetRequiredService<BootstrapStartupState>();
            startup.Begin();
            await services.GetRequiredService<BootstrapStartupCoordinator>().ExecuteAsync(_ => Task.CompletedTask, default);
            var steps = startup.Read().Steps;
            Assert.AreEqual("succeeded", steps.Single(value => value.Id == "administration").State);
            Assert.AreEqual("succeeded", steps.Single(value => value.Id == "resources").State);
            Assert.IsFalse(startup.IsReady, "Ordinary execution remains gated until host finalization.");
        }
        else
        {
            var result = await bootstrap.ExecuteAsync(selection, default, expectedDigest: preview.Digest);
            Assert.IsNull(result.Error, result.Error);
        }
        Assert.AreEqual(1, consumer.Applied);
        Assert.AreEqual(fixture.Tool.Value.Name, consumer.Planned.GetProperty("tool").GetProperty("name").GetString());
        await services.GetRequiredService<IResourceOperationalStateStore>().PutAsync(ToolAccessService.Identity(fixture.Tool.Value), false, null, default);
        var blocked = await bootstrap.ExecuteAsync(selection, default);
        Assert.IsNotNull(blocked.Error);
        StringAssert.Contains(blocked.Error, "disabled");
        Assert.AreEqual("contribution_disabled", blocked.Resources.Single(value => value.Kind == "ExtensionConsumer").Failure!.Code);
        Assert.AreEqual(1, consumer.Applied, "A retained explicit deactivation must still block the consumer stage.");
    }

    [TestMethod]
    public async Task VerifiedToolSetContributionIdSelectsMembersWithoutInferringGeneratedNames()
    {
        using var directory = new TemporaryDirectory();
        var initial = Directory.CreateDirectory(Path.Combine(directory.Path, "installation"));
        await using var factory = Factory(initial.FullName, InitialPassword);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var fixture = await SeedBootstrapFeaturesAsync(services);
        var profile = Directory.CreateDirectory(Path.Combine(directory.Path, "group-administration"));
        await File.WriteAllTextAsync(Path.Combine(profile.FullName, "profile.yaml"), Profile("group-administration", "instance"));
        await File.WriteAllTextAsync(Path.Combine(profile.FullName, "10-activation.yaml"), """
            apiVersion: agentstration.io/v1
            kind: ResourceActivation
            metadata: { name: exact-set }
            definition:
              resource:
                extensionRef:
                  registration: { id: tests.bootstrap-features }
                  contribution: { kind: ToolSet, id: reads }
              selection: { related: all }
              includeFuture: true
              enabled: true
            """);
        var bootstrap = services.GetRequiredService<DeclarativeBootstrapService>();
        var selection = new BootstrapProfileSelection(["group-administration"]);
        var preview = await bootstrap.PreviewAsync(selection, default);
        Assert.IsTrue(preview.CanApply, string.Join(";", preview.Resources.Select(value => value.Message)));
        Assert.AreEqual(fixture.Tool.Value.Name, preview.Resources.Single().Details!.Single().Name);
        var result = await bootstrap.ExecuteAsync(selection, default, expectedDigest: preview.Digest);
        Assert.IsNull(result.Error, result.Error);
        var access = services.GetRequiredService<ToolAccessService>();
        Assert.IsTrue(await access.IsEnabledAsync(fixture.Tool.Value, default));
        var store = services.GetRequiredService<IResourceStore>();
        StoredResource<ToolResource> future;
        using (services.GetRequiredService<IResourceGovernanceContext>().Push(fixture.Authority))
        {
            future = await store.PutExactAsync(ResourceScopeRef.Instance, fixture.Tool.Value with
            { Uid = Guid.Empty, ETag = null, Metadata = new() { Name = "new-member" }, Definition = fixture.Tool.Value.Definition with { ExternalId = "next" } }, null, true, default);
            Assert.IsFalse(await access.IsEnabledAsync(future.Value, default), "A same-registration Tool outside the selected set must remain disabled.");
            var set = await store.GetExactAsync<ToolSetResource>(ScopedResourceAddress.Create(ResourceScopeRef.Instance,
                ResourceNamespace.Default, "ToolSet", "opaque-group-name"), default);
            await store.PutExactAsync(ResourceScopeRef.Instance, set!.Value with { Definition = set.Value.Definition with { Members =
                [..set.Value.Definition.Members, new() { Tool = new(future.Value.Name, ResourceScopeRef.Instance, ResourceNamespace.Default),
                    ToolUid = future.Value.Uid, ToolGeneration = future.Value.Generation, Route = "next", Capability = "repository.read" }] } }, set.ETag, false, default);
        }
        Assert.IsTrue(await access.IsEnabledAsync(future.Value, default));
        Assert.IsNull(await services.GetRequiredService<IResourceOperationalStateStore>().GetAsync(ToolAccessService.Identity(future.Value), default),
            "A future member inherits a verified rule; Bootstrap does not synthesize an explicit Tool override.");
    }

    [TestMethod]
    public async Task AdministrativePresenceRequiresCompletedEnrollmentAndExactProfileOwnership()
    {
        using var directory = new TemporaryDirectory();
        var initial = Directory.CreateDirectory(Path.Combine(directory.Path, "installation"));
        await File.WriteAllTextAsync(Path.Combine(initial.FullName, "00-topology.yaml"), Tenant("child", "Child"));
        await using var factory = Factory(initial.FullName, InitialPassword);
        using var client = factory.CreateClient();
        using var scope = factory.Services.CreateScope();
        var services = scope.ServiceProvider;
        using var system = services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var fixture = await SeedBootstrapFeaturesAsync(services);
        var resolver = services.GetRequiredService<BootstrapAdministrationResources>();
        var selector = new BootstrapAdministrationResourceSelector
        {
            ExtensionRef = new(new(Id: "tests.bootstrap-features"))
        };
        var store = services.GetRequiredService<IResourceStore>();
        var request = await store.PutExactAsync(ResourceScopeRef.Instance, new AepEnrollmentRequestResource
        {
            ApiVersion = ResourceApiVersions.CoreV1, Kind = ExtensionKinds.AepEnrollmentRequest,
            ScopeRef = ResourceScopeRef.Instance, Metadata = new() { Name = "pending-features" },
            Definition = new() { InstanceId = Guid.NewGuid(), ExtensionId = "tests.bootstrap-features", ExtensionName = "Features",
                ExtensionVersion = "1.0.0", Endpoint = new("http://localhost:1"), RegistrationName = "feature-extension",
                TargetScopeRef = ResourceScopeRef.Instance, State = AepEnrollmentState.Verifying }
        }, null, true, default);
        var pending = await Assert.ThrowsExactlyAsync<BootstrapDependencyException>(() => resolver.ResolveAsync(selector, ResourceScopeRef.Instance, default));
        Assert.AreEqual("contribution_unavailable", pending.Code);
        await store.PutExactAsync(ResourceScopeRef.Instance, request.Value with
            { Definition = request.Value.Definition with { State = AepEnrollmentState.Disabled } }, request.ETag, false, default);
        Assert.AreEqual(fixture.Registration.Uid, (await resolver.ResolveAsync(selector, ResourceScopeRef.Instance, default)).Uid,
            "A materialized but disabled installation must remain administrable.");
        var tenant = await services.GetRequiredService<IIdentityStore>().FindTenantByNameAsync("child", default);
        Assert.IsNotNull(tenant);
        var foreign = await Assert.ThrowsExactlyAsync<BootstrapDependencyException>(() => resolver.ResolveAsync(selector, ResourceScopeRef.Tenant(tenant.Id), default));
        Assert.AreEqual("contribution_unavailable", foreign.Code, "A profile must never administer an ancestor installation.");
    }

    private static string FeatureAdministrationYaml(bool includeFuture) => $$"""
        apiVersion: agentstration.io/v1
        kind: ResourceAccessPolicy
        metadata: { name: extension-access }
        definition:
          resource: { kind: ExtensionRegistration, name: feature-extension }
          allDescendantActions: [discover, use]
        ---
        apiVersion: agentstration.io/v1
        kind: ResourceAccessPolicy
        metadata: { name: feature-access }
        definition:
          resource: { kind: ExtensionRegistration, name: feature-extension }
          selection: { related: all }
          includeFuture: {{includeFuture.ToString().ToLowerInvariant()}}
          allDescendantActions: [discover, use]
        ---
        apiVersion: agentstration.io/v1
        kind: ResourceActivation
        metadata: { name: feature-activation }
        definition:
          resource: { kind: ExtensionRegistration, name: feature-extension }
          selection: { related: all }
          includeFuture: {{includeFuture.ToString().ToLowerInvariant()}}
          enabled: true
        """;

    private sealed record BootstrapFeatureFixture(ResourceAccessIdentity Registration, StoredResource<ToolResource> Tool, ResourceGovernance Authority, Guid SetUid);
    private static async Task<BootstrapFeatureFixture> SeedBootstrapFeaturesAsync(IServiceProvider services,
        string name = "feature-extension", string extensionId = "tests.bootstrap-features")
    {
        var store = services.GetRequiredService<IResourceStore>();
        var registration = await store.PutExactAsync(ResourceScopeRef.Instance, new ExtensionRegistrationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1, Kind = ExtensionKinds.ExtensionRegistration, ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = name }, Definition = new() { DisplayName = "Feature extension", Endpoint = new("http://localhost:1"), ExpectedExtensionId = extensionId }
        }, null, true, default);
        var authority = ResourceGovernance.Extension($"/instance/ExtensionRegistration/default/{name}", extensionId, "1.0.0", registration.Value.Uid);
        using var governance = services.GetRequiredService<IResourceGovernanceContext>().Push(authority);
        var provider = await store.PutExactAsync(ResourceScopeRef.Instance, new ToolProviderResource
        {
            ApiVersion = ResourceApiVersions.CoreV1, Kind = "ToolProvider", ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = name }, Definition = new() { DisplayName = "Feature provider", ProviderType = ToolProviderType.Aep,
                Aep = new() { Extension = new(name, ResourceScopeRef.Instance, ResourceNamespace.Default) } }
        }, null, true, default);
        var tool = await store.PutExactAsync(ResourceScopeRef.Instance, new ToolResource
        {
            ApiVersion = ResourceApiVersions.CoreV1, Kind = "Tool", ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = name == "feature-extension" ? "generated-tool-name" : name + "-tool" }, Definition = new() { DisplayName = "Read", Enabled = false, ExternalId = "read",
                Provider = new(provider.Value.Name, ResourceScopeRef.Instance, ResourceNamespace.Default),
                Discovery = new() { Available = true, FirstSeenAt = DateTimeOffset.UnixEpoch, LastSeenAt = DateTimeOffset.UnixEpoch },
                Schema = new() { Input = JsonSerializer.SerializeToElement(new { type = "object" }) } }
        }, null, true, default);
        var set = await store.PutExactAsync(ResourceScopeRef.Instance, new ToolSetResource
        {
            ApiVersion = ResourceApiVersions.CoreV1, Kind = "ToolSet", ScopeRef = ResourceScopeRef.Instance,
            Metadata = new() { Name = name == "feature-extension" ? "opaque-group-name" : name + "-set" }, Definition = new() { DisplayName = "Reads", ContributionId = "reads", Members = [new()
            { Tool = new(tool.Value.Name, ResourceScopeRef.Instance, ResourceNamespace.Default), ToolUid = tool.Value.Uid,
                ToolGeneration = tool.Value.Generation, Route = "read", Capability = "repository.read" }] }
        }, null, true, default);
        return new(new(registration.Value.Uid, ResourceScopeRef.Instance, ResourceNamespace.Default, "ExtensionRegistration"), tool, authority, set.Value.Uid);
    }
}
