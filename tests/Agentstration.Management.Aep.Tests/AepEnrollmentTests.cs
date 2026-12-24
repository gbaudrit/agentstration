extern alias crawl4ai;
extern alias openapi;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Extensions;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.ConnectedServices;
using Agentstration.Infrastructure.Declarative;
using Agentstration.Infrastructure.Storage;
using Agentstration.Infrastructure.Tools;
using Agentstration.ModelProviders;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Crawl4AiDataSourceProfileBundle = crawl4ai::Agentstration.Extensions.Crawl4AI.Crawl4AiDataSourceProfileBundle;

namespace Agentstration.Management.Tests;

public sealed partial class AepEnrollmentTests
{

    [TestMethod]
    public async Task EnrollmentMaterializesConnectedServiceTypesAsExtensionOwnedResources()
    {
        await using var factory = EnrollmentFactory();
        var context = await GetBootstrapContextAsync(factory);
        var target = ResourceScopeRef.Tenant(context.TenantId);
        var registration = new ExtensionRegistrationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ExtensionKinds.ExtensionRegistration,
            Metadata = new() { Name = "paired-storage" },
            ScopeRef = target,
            Definition = new()
            {
                DisplayName = "Storage extension",
                Endpoint = new("https://storage.extension.example")
            }
        };
        var schema = JsonSerializer.SerializeToElement(new
        {
            type = "object",
            additionalProperties = false
        });
        var manifest = new AepManifest(
            AepProtocol.Version,
            new("io.agentstration.test.storage", "Storage extension", "2.0.0"),
            new Dictionary<string, AepCapabilityDescriptor>
            {
                [AepCapabilityNames.ConnectedServiceTypes] = new(
                    AepProtocol.ConnectedServiceTypesCapabilityVersion),
                [AepCapabilityNames.ConnectedServiceOperationTypes] = new(
                    AepProtocol.ConnectedServiceOperationTypesCapabilityVersion)
            },
            new AepContributions([], ConnectedServiceTypes:
            [
                new AepConnectedServiceTypeContribution(
                    "s3-account",
                    "S3 account",
                    "1.0.0",
                    [AepConnectedServiceTypeVersionDescriptor.Create("1.0.0", schema)])
            ], ConnectedServiceOperationTypes:
            [
                new AepConnectedServiceOperationTypeContribution(
                    "s3-operation",
                    "S3 operation",
                    "1.0.0",
                    [AepConnectedServiceOperationTypeVersionDescriptor.Create(
                        "1.0.0", schema,
                        AepConnectedServiceOperationInteraction.RequestResponse,
                        new("s3.invoke", "1.0"))])
            ]),
            null);

        using var systemScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var operationTypeProvisioner = factory.Services.GetServices<IAepEnrollmentResourceProvisioner>()
            .OfType<AepEnrollmentConnectedServiceOperationTypeProvisioner>().Single();
        await operationTypeProvisioner.ProvisionAsync(registration, manifest, default);
        var provisioner = factory.Services.GetServices<IAepEnrollmentResourceProvisioner>()
            .OfType<AepEnrollmentConnectedServiceTypeProvisioner>().Single();
        await provisioner.ProvisionAsync(registration, manifest, default);

        var types = factory.Services.GetRequiredService<ConnectedServiceTypeManagementService>();
        var created = await types.GetExactAsync(target,
            ResourceNamespace.Parse("io.agentstration.test.storage"), "s3-account", default);
        Assert.IsNotNull(created);
        Assert.AreEqual(ResourceOriginKind.Extension, created.Value.Governance.Origin.Kind);
        Assert.AreEqual("io.agentstration.test.storage", created.Value.Governance.Origin.Reference);
        Assert.AreEqual(ResourceManagementAuthorityKind.ExtensionInstallation,
            created.Value.Governance.ManagedBy?.Kind);
        Assert.AreEqual($"{target.Value}/{ExtensionKinds.ExtensionRegistration}/default/paired-storage",
            created.Value.Governance.ManagedBy?.Reference);
        var operationType = await factory.Services
            .GetRequiredService<ConnectedServiceOperationTypeManagementService>()
            .GetExactAsync(target, ResourceNamespace.Parse("io.agentstration.test.storage"),
                "s3-operation", default);
        Assert.IsNotNull(operationType);
        Assert.AreEqual(ResourceOriginKind.Extension, operationType.Value.Governance.Origin.Kind);
        Assert.AreEqual("s3.invoke",
            operationType.Value.Definition.Versions.Single().Invocation.ProviderOperationId);

        await provisioner.ProvisionAsync(registration, manifest, default);
        Assert.AreEqual(created.ETag, (await types.GetExactAsync(target,
            ResourceNamespace.Parse("io.agentstration.test.storage"), "s3-account", default))!.ETag);
    }

    [TestMethod]
    public async Task PairingCodeCanBeDisabledAndConfigurationCanLockTheMode()
    {
        await using (var factory = EnrollmentFactory())
        {
            var context = await GetBootstrapContextAsync(factory);
            var settings = factory.Services.GetRequiredService<AepEnrollmentSettingsService>();
            var updated = await settings.UpdateAsync(context, pairingCodeEnabled: false, sharedKeyFileEnabled: true, ifMatch: null, default);
            Assert.IsFalse(updated.PairingCodeEnabled);
            Assert.IsTrue(updated.PairingCodeConfigurable);

            var service = factory.Services.GetRequiredService<AepEnrollmentService>();
            var rejected = await Assert.ThrowsAsync<AepEnrollmentException>(() => service.AnnounceAsync(new(
                Guid.NewGuid(),
                new AepExtensionIdentity("extension.disabled-pairing", "Disabled pairing", "1.0.0"),
                new Uri("https://extension.example/"),
                new Uri("https://extension.example/aep/enrollment/pair")), default));
            Assert.AreEqual("enrollment_mode_disabled", rejected.Code);
        }

        await using var lockedFactory = EnrollmentFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<AepEnrollmentPolicyOptions>();
            services.AddSingleton(new AepEnrollmentPolicyOptions { PairingCodeAllowed = false });
        }));
        var lockedContext = await GetBootstrapContextAsync(lockedFactory);
        var lockedSettings = lockedFactory.Services.GetRequiredService<AepEnrollmentSettingsService>();
        var locked = await lockedSettings.UpdateAsync(lockedContext, pairingCodeEnabled: true, sharedKeyFileEnabled: true, ifMatch: null, default);
        Assert.IsFalse(locked.PairingCodeEnabled);
        Assert.IsFalse(locked.PairingCodeConfigurable);
    }

    [TestMethod]
    public async Task PairingAnnouncementsAreIdempotentAndConcurrentClaimsHaveOneWinner()
    {
        await using var factory = EnrollmentFactory();
        var context = await GetBootstrapContextAsync(factory);
        var service = factory.Services.GetRequiredService<AepEnrollmentService>();
        var instanceId = Guid.NewGuid();
        var announcement = new AepEnrollmentAnnouncement(
            instanceId,
            new AepExtensionIdentity("extension.pairing-test", "Pairing test", "1.0.0"),
            new Uri("https://extension.example/"),
            new Uri("https://extension.example/aep/enrollment/pair"));

        _ = await service.AnnounceAsync(announcement, default);
        _ = await service.AnnounceAsync(announcement, default);
        Assert.HasCount(1, await service.ListAsync(context, default));
        await service.AssignAsync(context, instanceId, ResourceScopeRef.Workspace(context.WorkspaceId), default);

        var first = await service.RotateAsync(context, instanceId, default);
        var second = await service.RotateAsync(context, instanceId, default);
        var stale = await Assert.ThrowsAsync<AepEnrollmentException>(() => service.ClaimAsync(
            new(instanceId, instanceId, first.Code), default));
        Assert.AreEqual("code_invalid", stale.Code);

        async Task<bool> ClaimAsync()
        {
            try
            {
                _ = await service.ClaimAsync(new(instanceId, instanceId, second.Code), default);
                return true;
            }
            catch (AepEnrollmentException exception) when (exception.Code == "code_consumed")
            {
                return false;
            }
        }

        var results = await Task.WhenAll(ClaimAsync(), ClaimAsync());
        Assert.AreEqual(1, results.Count(value => value));
        var request = (await service.ListAsync(context, default)).Single();
        Assert.AreEqual(AepEnrollmentState.CredentialIssued, request.Definition.State);
        Assert.IsNull(request.Definition.CodeDigest);
        Assert.IsNull(request.Definition.CompletionDigest);
        Assert.IsNotNull(request.Definition.CredentialSecretName);
        Assert.IsNotNull(request.Definition.RegistrationName);

        var audit = (await factory.Services.GetRequiredService<ISecurityAuditStore>().ListLatestAsync(100, default))
            .Where(value => value.TargetAccountId == instanceId)
            .ToArray();
        Assert.IsTrue(audit.Any(value => value.Action == SecurityAuditActions.AepEnrollmentAnnounced));
        Assert.IsTrue(audit.Any(value => value.Action == SecurityAuditActions.AepPairingCodeIssued));
        Assert.IsTrue(audit.Any(value => value.Action == SecurityAuditActions.AepCredentialIssued));
        var auditJson = JsonSerializer.Serialize(audit);
        Assert.DoesNotContain(second.Code, auditJson, StringComparison.Ordinal);
        Assert.DoesNotContain("CodeDigest", auditJson, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task PairingAnnouncementEndpointAcceptsTheAepProtocolJsonRepresentation()
    {
        await using var factory = EnrollmentFactory();
        using var client = factory.CreateClient();
        var instanceId = Guid.NewGuid();
        using var response = await client.PostAsJsonAsync(
            AepEnrollmentProtocol.AnnouncementPath,
            new AepEnrollmentAnnouncement(
                instanceId,
                new AepExtensionIdentity("extension.http-pairing", "HTTP pairing", "1.0.0"),
                new Uri("http://localhost:5260/"),
                new Uri("http://localhost:5260/aep/enrollment/pair")),
            AepProtocol.JsonOptions);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var result = await response.Content.ReadFromJsonAsync<AepEnrollmentAnnouncementResponse>(AepProtocol.JsonOptions);
        Assert.IsNotNull(result);
        Assert.AreEqual(instanceId, result.RequestId);
        Assert.AreEqual("pending", result.State);
    }

    [TestMethod]
    public async Task PairingAnnouncementRejectsCrossOriginForm()
    {
        await using var factory = EnrollmentFactory();
        var context = await GetBootstrapContextAsync(factory);
        var service = factory.Services.GetRequiredService<AepEnrollmentService>();
        var instanceId = Guid.NewGuid();

        var exception = await Assert.ThrowsAsync<AepEnrollmentException>(() => service.AnnounceAsync(new(
            instanceId,
            new AepExtensionIdentity("extension.pairing-test", "Pairing test", "1.0.0"),
            new Uri("https://extension.example/"),
            new Uri("https://attacker.example/aep/enrollment/pair")), default));

        Assert.AreEqual("pairing_origin_mismatch", exception.Code);
    }

    [TestMethod]
    public async Task UnassignedAnnouncementsAreVisibleOnlyToPlatformAdministrators()
    {
        await using var factory = EnrollmentFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IPlatformAuthorizationService>();
            services.AddSingleton<IPlatformAuthorizationService, DenyEnrollmentPlatformAdministrator>();
        }));
        var context = await GetBootstrapContextAsync(factory);
        var enrollment = factory.Services.GetRequiredService<AepEnrollmentService>();
        var endpoint = new Uri($"https://{Guid.NewGuid():N}.extension.example/");
        _ = await enrollment.AnnounceAsync(new(
            Guid.NewGuid(),
            new AepExtensionIdentity("extension.unassigned", "Unassigned", "1.0.0"),
            endpoint,
            new Uri(endpoint, AepEnrollmentProtocol.PairingPath)), default);

        Assert.IsEmpty(await enrollment.ListAsync(context, default));
        var inventory = await factory.Services.GetRequiredService<ExtensionInventoryService>().ListAsync(context, default);
        Assert.IsFalse(inventory.Any(value => value.Endpoint == endpoint));
    }

    [TestMethod]
    public async Task PairingAssignmentSupportsInstanceTenantAndWorkspaceScopes()
    {
        var handler = new EnrollmentLifecycleHandler("extension.scope-test");
        await using var factory = EnrollmentFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(new EnrollmentHttpClientFactory(handler));
        }));
        var context = await GetBootstrapContextAsync(factory);
        var service = factory.Services.GetRequiredService<AepEnrollmentService>();
        var registrations = factory.Services.GetRequiredService<ExtensionRegistrationManagementService>();
        var targets = new[]
        {
            ResourceScopeRef.Instance,
            ResourceScopeRef.Tenant(context.TenantId),
            ResourceScopeRef.Workspace(context.WorkspaceId)
        };

        foreach (var target in targets)
        {
            var instanceId = Guid.NewGuid();
            _ = await service.AnnounceAsync(new(
                instanceId,
                new AepExtensionIdentity("extension.scope-test", "Scope test", "1.0.0"),
                new Uri($"https://{target.Kind.ToString().ToLowerInvariant()}.extension.example/"),
                new Uri($"https://{target.Kind.ToString().ToLowerInvariant()}.extension.example/aep/enrollment/pair")), default);

            var unassigned = await Assert.ThrowsAsync<AepEnrollmentException>(() => service.RotateAsync(context, instanceId, default));
            Assert.AreEqual("scope_required", unassigned.Code);
            if (target.Kind != ResourceScopeKind.Workspace)
            {
                using var workspaceScope = factory.Services
                    .GetRequiredService<IRequestContextScopeFactory>()
                    .Push(context);
                await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() =>
                    service.AssignAsync(context, instanceId, target, default));
            }
            using var ownerScope = PushOwnerScope(factory, context, target);
            await service.AssignAsync(context, instanceId, target, default);
            var code = await service.RotateAsync(context, instanceId, default);
            var credential = await service.ClaimAsync(new(instanceId, instanceId, code.Code), default);
            _ = await service.ReadyAsync(new(instanceId, instanceId, credential.CompletionToken), default);

            using var systemScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var registration = await registrations.GetExactAsync(
                target,
                ResourceNamespace.Default,
                $"paired-{instanceId:N}",
                default);
            Assert.IsNotNull(registration, $"Expected a registration in {target.Value}.");
            var provider = await factory.Services.GetRequiredService<ToolManagementService>().GetProviderExactAsync(
                target,
                $"paired-{instanceId:N}",
                ResourceNamespace.Default,
                default);
            Assert.IsNull(provider, "An extension that advertises no Tools must not create a ToolProvider.");
        }
    }

    private static AepStorageTypeVersion NativeBackend()
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
        var native = new AepStorageOperationBinding("read", new("protected-storage", "native_read"),
            AepStorageProtocol.McpProtocolVersion, AepStorageOperationSchema.From(schema), AepStorageOperationSchema.From(schema), []);
        return new AepStorageTypeVersion("1.0.0", AepSchemaDigest.Compute(schema), schema,
            AepSchemaDigest.Compute(schema), schema, false, [], new(false, false, false, false), new(1, 1, 1), null)
        { NativeOperations = [native] };
    }

    private static AepManifest NativeManifest(string id, string name, params AepStorageTypeVersion[] versions) =>
        new(AepProtocol.Version, new(id, name, "1.0.0"),
            new Dictionary<string, AepCapabilityDescriptor> { [AepStorageProtocol.Capability] = new(AepStorageProtocol.Version) },
            new([], StorageTypes: [new("backend", "Backend", versions[^1].Version, versions)]), new([new("protected-storage", "/mcp")]));

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task PairingReadyProvisionsResourcesFromTheAuthenticatedManifestAndExactRegistration(bool nativeOnly)
    {
        var recorder = new RecordingResourceProvisioner();
        var backend = NativeBackend();
        var handler = new EnrollmentLifecycleHandler("extension.tools-test", advertiseTool: true)
        {
            DiscoveryManifest = nativeOnly ? NativeManifest("extension.tools-test", "Tools test", backend) : null
        };
        await using var factory = EnrollmentFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(new EnrollmentHttpClientFactory(handler));
            services.RemoveAll<IAepEnrollmentResourceProvisioner>();
            services.AddSingleton<IAepEnrollmentResourceProvisioner>(recorder);
            if (nativeOnly)
                services.AddSingleton<IAepEnrollmentResourceProvisioner, AepStorageTypeProvisioner>();
        }));
        var context = await GetBootstrapContextAsync(factory);
        var service = factory.Services.GetRequiredService<AepEnrollmentService>();
        var instanceId = Guid.NewGuid();
        var target = ResourceScopeRef.Tenant(context.TenantId);
        _ = await service.AnnounceAsync(new(
            instanceId,
            new AepExtensionIdentity("extension.tools-test", "Tools test", "1.0.0"),
            new Uri("https://tools.example/"),
            new Uri("https://tools.example/aep/enrollment/pair")), default);
        using var ownerScope = PushOwnerScope(factory, context, target);
        await service.AssignAsync(context, instanceId, target, default);
        var code = await service.RotateAsync(context, instanceId, default);
        var credential = await service.ClaimAsync(new(instanceId, instanceId, code.Code), default);

        var result = await service.ReadyAsync(new(instanceId, instanceId, credential.CompletionToken), default);

        Assert.AreEqual("available", result.State);
        Assert.IsNotNull(recorder.Registration);
        Assert.AreEqual(target, recorder.Registration.ScopeRef);
        Assert.AreEqual($"paired-{instanceId:N}", recorder.Registration.Name);
        if (nativeOnly)
        {
            using var systemScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var installed = await factory.Services.GetRequiredService<StorageTypeManagementService>()
                .GetExactAsync(target, ResourceNamespace.Parse("extension.tools-test"), "backend", default);
            Assert.IsNotNull(installed);
            var version = installed.Value.Definition.Versions.Single();
            Assert.IsNull(version.Asc);
            Assert.AreEqual(AepStorageProtocol.Digest(backend), version.Contribution!.Digest);
            Assert.AreEqual(recorder.Registration!.Uid, version.Contribution.ProviderUid);
            Assert.IsEmpty(recorder.Manifest!.Contributions.StoreTypes ?? []);
        }
        else
        {
            Assert.HasCount(1, recorder.Manifest!.Contributions.Tools!);
            Assert.AreEqual("lookup", recorder.Manifest.Contributions.Tools![0].Id);
        }
    }

    [TestMethod]
    public async Task InstanceInventoryPreservesTheSelectedScopeWhenLoadingContributions()
    {
        var handler = new EnrollmentLifecycleHandler("extension.instance-inventory", advertiseTool: true);
        await using var factory = EnrollmentFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(new EnrollmentHttpClientFactory(handler));
            services.RemoveAll<IToolProviderDiscovery>();
            services.AddSingleton<IToolProviderDiscovery, StaticToolDiscovery>();
        }));
        var context = await GetBootstrapContextAsync(factory);
        var enrollment = factory.Services.GetRequiredService<AepEnrollmentService>();
        var instanceId = Guid.NewGuid();
        var endpoint = new Uri("https://instance-inventory.extension.example/");
        _ = await enrollment.AnnounceAsync(new(
            instanceId,
            new AepExtensionIdentity("extension.instance-inventory", "Instance inventory", "1.0.0"),
            endpoint,
            new Uri(endpoint, AepEnrollmentProtocol.PairingPath)), default);
        using var ownerScope = PushOwnerScope(factory, context, ResourceScopeRef.Instance);
        await enrollment.AssignAsync(context, instanceId, ResourceScopeRef.Instance, default);
        var code = await enrollment.RotateAsync(context, instanceId, default);
        var credential = await enrollment.ClaimAsync(new(instanceId, instanceId, code.Code), default);
        _ = await enrollment.ReadyAsync(new(instanceId, instanceId, credential.CompletionToken), default);

        var item = (await factory.Services.GetRequiredService<ExtensionInventoryService>().ListAsync(context, default))
            .Single(value => value.EnrollmentInstanceId == instanceId);

        Assert.AreEqual(ResourceScopeRef.Instance, item.RegistrationScopeRef);
        Assert.IsNotNull(item.Extension);
        Assert.IsTrue(
            item.Extension.Contributions.Any(value => value.Kind == AepContributionKinds.Tool && value.Id == "lookup"),
            $"Expected lookup Tool contribution; status={item.AvailabilityStatus}, details={item.Extension.Details}, contributions={string.Join(',', item.Extension.Contributions.Select(value => $"{value.Kind}:{value.Id}"))}.");
    }

    [TestMethod]
    public async Task PairingReadyFailsEnrollmentWhenResourceProvisioningFails()
    {
        var recorder = new RecordingResourceProvisioner { Failure = new InvalidOperationException("collision") };
        var handler = new EnrollmentLifecycleHandler("extension.tools-failure", advertiseTool: true);
        await using var factory = EnrollmentFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(new EnrollmentHttpClientFactory(handler));
            services.RemoveAll<IAepEnrollmentResourceProvisioner>();
            services.AddSingleton<IAepEnrollmentResourceProvisioner>(recorder);
        }));
        var context = await GetBootstrapContextAsync(factory);
        var service = factory.Services.GetRequiredService<AepEnrollmentService>();
        var instanceId = Guid.NewGuid();
        _ = await service.AnnounceAsync(new(
            instanceId,
            new AepExtensionIdentity("extension.tools-failure", "Tools failure", "1.0.0"),
            new Uri("https://tools-failure.example/"),
            new Uri("https://tools-failure.example/aep/enrollment/pair")), default);
        using var ownerScope = PushOwnerScope(factory, context, ResourceScopeRef.Instance);
        await service.AssignAsync(context, instanceId, ResourceScopeRef.Instance, default);
        var code = await service.RotateAsync(context, instanceId, default);
        var credential = await service.ClaimAsync(new(instanceId, instanceId, code.Code), default);

        var exception = await Assert.ThrowsAsync<AepEnrollmentException>(() =>
            service.ReadyAsync(new(instanceId, instanceId, credential.CompletionToken), default));

        Assert.AreEqual("resource_provisioning_failed", exception.Code);
        var enrollment = (await service.ListAsync(context, default)).Single(value => value.Definition.InstanceId == instanceId);
        Assert.AreEqual(AepEnrollmentState.VerificationFailed, enrollment.Definition.State);
        Assert.AreEqual("resource_provisioning_failed", enrollment.Definition.Outcome);
    }

    [TestMethod]
    [DataRow(ResourceScopeKind.Instance)]
    [DataRow(ResourceScopeKind.Tenant)]
    [DataRow(ResourceScopeKind.Workspace)]
    public async Task PairingMaterializesToolsAndPreservesAuthorizedActivationOnRetry(ResourceScopeKind scopeKind)
    {
        var handler = new EnrollmentLifecycleHandler("extension.materialization-test", advertiseTool: true);
        await using var factory = EnrollmentFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(new EnrollmentHttpClientFactory(handler));
            services.RemoveAll<IToolProviderDiscovery>();
            services.AddSingleton<IToolProviderDiscovery, StaticToolDiscovery>();
        }));
        var context = await GetBootstrapContextAsync(factory);
        var enrollment = factory.Services.GetRequiredService<AepEnrollmentService>();
        var tools = factory.Services.GetRequiredService<ToolManagementService>();
        var instanceId = Guid.NewGuid();
        var target = scopeKind switch
        {
            ResourceScopeKind.Instance => ResourceScopeRef.Instance,
            ResourceScopeKind.Tenant => ResourceScopeRef.Tenant(context.TenantId),
            _ => ResourceScopeRef.Workspace(context.WorkspaceId)
        };
        var registrationName = $"paired-{instanceId:N}";
        _ = await enrollment.AnnounceAsync(new(
            instanceId,
            new AepExtensionIdentity("extension.materialization-test", "Materialization test", "1.0.0"),
            new Uri("https://materialization.example/"),
            new Uri("https://materialization.example/aep/enrollment/pair")), default);
        using var ownerScope = PushOwnerScope(factory, context, target);
        await enrollment.AssignAsync(context, instanceId, target, default);
        var code = await enrollment.RotateAsync(context, instanceId, default);
        var credential = await enrollment.ClaimAsync(new(instanceId, instanceId, code.Code), default);

        _ = await enrollment.ReadyAsync(new(instanceId, instanceId, credential.CompletionToken), default);

        var firstProvider = await tools.GetProviderExactAsync(target, registrationName, ResourceNamespace.Default, default);
        var firstTool = (await tools.ListToolsAsync(default)).Single(value => value.Value.ScopeRef == target
            && value.Value.Definition.Provider?.Name == registrationName);
        Assert.IsNotNull(firstProvider);
        Assert.AreEqual(target, firstProvider.Value.Definition.Aep!.Extension.ScopeRef);
        Assert.AreEqual(registrationName, firstProvider.Value.Definition.Aep.Extension.Name);
        Assert.AreEqual("lookup", firstTool.Value.Definition.ExternalId);
        Assert.IsFalse(firstTool.Value.Definition.Enabled);
        Assert.AreEqual(ResourceOriginKind.Extension, firstProvider.Value.Governance.Origin.Kind);
        Assert.AreEqual("extension.materialization-test", firstProvider.Value.Governance.Origin.Reference);
        Assert.AreEqual("1.0.0", firstProvider.Value.Governance.Origin.Version);
        Assert.AreEqual(ResourceManagementAuthorityKind.ExtensionInstallation, firstProvider.Value.Governance.ManagedBy?.Kind);
        Assert.AreEqual(firstProvider.Value.Governance, firstTool.Value.Governance);

        if (scopeKind != ResourceScopeKind.Workspace)
        {
            var workspaceScope = ResourceScopeRef.Workspace(context.WorkspaceId);
            var policies = factory.Services.GetRequiredService<IResourceAccessPolicyService>();
            _ = await policies.PutAsync(new ResourceAccessPolicy(
                new(firstTool.Value.Uid, target, firstTool.Value.Namespace, ToolResourceKinds.Tool, firstTool.Value.Generation),
                [new(workspaceScope, [ResourceAccessAction.Discover])]), null, default);
            using var workspace = PushOwnerScope(factory, context, workspaceScope);
            await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() =>
                tools.SetToolEnabledAsync(firstTool.Value.Name, firstTool.Value.Namespace, true, firstTool.ETag, default, target));
        }

        var activated = await tools.SetToolEnabledAsync(firstTool.Value.Name, firstTool.Value.Namespace,
            true, firstTool.ETag, default, target);
        Assert.AreEqual(JsonSerializer.Serialize(firstTool.Value.Definition with { Enabled = true }),
            JsonSerializer.Serialize(activated.Value.Definition));
        Assert.AreEqual(firstTool.Value.Uid, activated.Value.Uid);
        Assert.AreEqual(firstTool.Value.Governance, activated.Value.Governance);
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
            tools.SetToolEnabledAsync(firstTool.Value.Name, firstTool.Value.Namespace, false, firstTool.ETag, default, target));

        var registration = await factory.Services.GetRequiredService<ExtensionRegistrationManagementService>()
            .GetExactAsync(target, ResourceNamespace.Default, registrationName, default);
        var manifest = handler.Manifest();
        await factory.Services.GetServices<IAepEnrollmentResourceProvisioner>().OfType<AepEnrollmentToolProvisioner>().Single()
            .ProvisionAsync(registration!.Value, manifest, default);
        var secondProvider = await tools.GetProviderExactAsync(target, registrationName, ResourceNamespace.Default, default);
        var secondTool = (await tools.ListToolsAsync(default)).Single(value => value.Value.ScopeRef == target
            && value.Value.Definition.Provider?.Name == registrationName);

        Assert.AreEqual(firstProvider.Value.Uid, secondProvider!.Value.Uid);
        Assert.AreEqual(firstProvider.Value.Generation, secondProvider.Value.Generation);
        Assert.AreEqual(activated.Value.Uid, secondTool.Value.Uid);
        Assert.AreEqual(activated.Value.Generation, secondTool.Value.Generation);
        Assert.IsTrue(secondTool.Value.Definition.Enabled);
        var deactivated = await tools.SetToolEnabledAsync(secondTool.Value.Name, secondTool.Value.Namespace,
            false, secondTool.ETag, default, target);
        Assert.IsFalse(deactivated.Value.Definition.Enabled);
        Assert.IsTrue(deactivated.Value.Definition.Discovery!.Available);
    }

    [TestMethod]
    [DataRow(ResourceScopeKind.Instance, false, false, "none")]
    [DataRow(ResourceScopeKind.Tenant, false, false, "none")]
    [DataRow(ResourceScopeKind.Workspace, false, false, "none")]
    [DataRow(ResourceScopeKind.Workspace, true, false, "none")]
    [DataRow(ResourceScopeKind.Workspace, true, true, "none")]
    [DataRow(ResourceScopeKind.Workspace, false, false, "generation")]
    [DataRow(ResourceScopeKind.Workspace, false, false, "missing")]
    [DataRow(ResourceScopeKind.Workspace, false, false, "owner")]
    [DataRow(ResourceScopeKind.Workspace, false, false, "published")]
    [DataRow(ResourceScopeKind.Workspace, false, false, "manifest")]
    [DataRow(ResourceScopeKind.Workspace, false, false, "flow")]
    [DataRow(ResourceScopeKind.Workspace, false, false, "unrecorded")]
    public async Task PairingInstallsAdvertisedBundleAndPersistsGovernedInventory(
        ResourceScopeKind scopeKind, bool conflictOnFirstApply, bool interruptPublication, string drift)
    {
        var handler = new EnrollmentLifecycleHandler("Agentstration.Extensions.Crawl4AI", advertiseBundle: true);
        var conflict = new BundleApplyConflict { Pending = conflictOnFirstApply, InterruptPublication = interruptPublication };
        await using var factory = EnrollmentFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(new EnrollmentHttpClientFactory(handler));
            services.RemoveAll<IHttpMessageHandlerFactory>();
            services.AddSingleton<IHttpMessageHandlerFactory>(new EnrollmentHttpClientFactory(handler));
            services.RemoveAll<IToolProviderDiscovery>();
            services.AddSingleton<IToolProviderDiscovery, CrawlToolDiscovery>();
            var flowHandler = services.Single(value => value.ServiceType == typeof(IBootstrapResourceHandler)
                && value.ImplementationType == typeof(FlowBootstrapResourceHandler));
            services.Remove(flowHandler);
            services.AddScoped<IBootstrapResourceHandler>(provider => new ConflictingFlowHandler(
                ActivatorUtilities.CreateInstance<FlowBootstrapResourceHandler>(provider),
                provider.GetRequiredService<FlowService>(), conflict));
        }));
        var context = await GetBootstrapContextAsync(factory);
        var enrollment = factory.Services.GetRequiredService<AepEnrollmentService>();
        var store = factory.Services.GetRequiredService<IResourceStore>();
        var instanceId = Guid.NewGuid();
        var target = scopeKind switch
        {
            ResourceScopeKind.Instance => ResourceScopeRef.Instance,
            ResourceScopeKind.Tenant => ResourceScopeRef.Tenant(context.TenantId),
            _ => ResourceScopeRef.Workspace(context.WorkspaceId)
        };
        _ = await enrollment.AnnounceAsync(new(
            instanceId,
            new AepExtensionIdentity("Agentstration.Extensions.Crawl4AI", "Crawl4AI", "1.0.0"),
            new Uri("https://crawl4ai.example/"),
            new Uri("https://crawl4ai.example/aep/enrollment/pair")), default);
        using var ownerScope = PushOwnerScope(factory, context, target);
        await enrollment.AssignAsync(context, instanceId, target, default);
        var code = await enrollment.RotateAsync(context, instanceId, default);
        var credential = await enrollment.ClaimAsync(new(instanceId, instanceId, code.Code), default);

        StoredResource<ExtensionBundleInstallationResource>? failedInstallation = null;
        StoredResource<ToolSetResource>? partialToolSet = null;
        if (conflictOnFirstApply)
        {
            var failure = await Assert.ThrowsExactlyAsync<AepEnrollmentException>(() =>
                enrollment.ReadyAsync(new(instanceId, instanceId, credential.CompletionToken), default));
            Assert.AreEqual("resource_provisioning_failed", failure.Code);
            Assert.AreEqual(AepEnrollmentState.VerificationFailed,
                (await enrollment.ListAsync(context, default)).Single().Definition.State);
            using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
            {
                failedInstallation = (await store.ListExactAsync<ExtensionBundleInstallationResource>(target,
                    ExtensionKinds.ExtensionBundleInstallation, 0, 10, default)).Single();
                Assert.AreEqual(ExtensionBundleInstallationState.Failed, failedInstallation.Value.Definition.State);
                StringAssert.Contains(failedInstallation.Value.Definition.Diagnostic!, "Conflict");
                Assert.IsTrue(failedInstallation.Value.Definition.ManagedResources.Any(resource => resource.Kind == ToolResourceKinds.ToolSet));
                Assert.IsTrue(failedInstallation.Value.Definition.ManagedResources.Any(resource => resource.Published));
                if (interruptPublication)
                {
                    Assert.IsTrue(failedInstallation.Value.Definition.ManagedResources.Any(resource => resource.Kind == FlowResourceKinds.Flow));
                    Assert.IsFalse(failedInstallation.Value.Definition.ManagedResources.Any(resource => resource.Kind == "FlowVersion"));
                }
                partialToolSet = (await store.ListExactAsync<ToolSetResource>(target,
                    ToolResourceKinds.ToolSet, 0, 10, default)).Single();
            }
            code = await enrollment.RotateAsync(context, instanceId, default);
            credential = await enrollment.ClaimAsync(new(instanceId, instanceId, code.Code), default);
        }

        try
        {
            _ = await enrollment.ReadyAsync(new(instanceId, instanceId, credential.CompletionToken), default);
        }
        catch (AepEnrollmentException)
        {
            using var systemScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var failed = await store.ListExactAsync<ExtensionBundleInstallationResource>(target,
                ExtensionKinds.ExtensionBundleInstallation, 0, 10, default);
            Assert.Fail(failed.SingleOrDefault()?.Value.Definition.Diagnostic ?? "Bundle installation did not create a diagnostic record.");
        }

        using var readScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var installations = await store.ListExactAsync<ExtensionBundleInstallationResource>(target,
            ExtensionKinds.ExtensionBundleInstallation, 0, 10, default);
        var installation = installations.Single().Value;
        Assert.AreEqual(ExtensionBundleInstallationState.Installed, installation.Definition.State);
        Assert.AreEqual("crawl4ai-web", installation.Definition.BundleId);
        Assert.HasCount(3, installation.Definition.ToolBindings);
        Assert.IsTrue(installation.Definition.ToolBindings.All(value =>
            value.Key.StartsWith("crawl4ai.", StringComparison.Ordinal)
            && value.Value.Name.EndsWith("." + value.Key, StringComparison.Ordinal)));
        Assert.IsTrue(installation.Definition.ManagedResources.Any(value =>
            value.Kind == DataSourceResourceKinds.DataSourceProfile && value.Name == "crawl4ai-web"));
        Assert.IsTrue(installation.Definition.ManagedResources.All(value => value.ScopeRef == target));
        Assert.IsTrue(installation.Definition.ManagedResources.All(value => value.DefinitionHash is not null));
        var registrationName = $"paired-{instanceId:N}";
        var extensionView = (await factory.Services.GetRequiredService<ExtensionManagementService>()
            .ListAsync(default)).Single(value => value.RegistrationName == registrationName);
        Assert.HasCount(1, extensionView.BundleInstallations);
        Assert.AreEqual("unavailable", extensionView.Status);
        Assert.AreEqual(ExtensionBundleInstallationState.Installed,
            extensionView.BundleInstallations.Single().Definition.State);

        var toolSetEvidence = installation.Definition.ManagedResources.Single(value =>
            value.Kind == ToolResourceKinds.ToolSet && !value.Published);
        var toolSetAddress = ScopedResourceAddress.Create(target, toolSetEvidence.Namespace,
            toolSetEvidence.Kind, toolSetEvidence.Name);
        var toolSet = await store.GetExactAsync<ToolSetResource>(toolSetAddress, default);
        Assert.IsNotNull(toolSet);
        Assert.AreEqual(toolSet.Value.Uid, toolSetEvidence.Uid);
        Assert.AreEqual(toolSet.Value.Generation, toolSetEvidence.Generation);
        Assert.AreEqual(toolSet.Value.Definition.Version, toolSetEvidence.Version);
        var definitionBytes = JsonSerializer.SerializeToUtf8Bytes(toolSet.Value.Definition, AepProtocol.JsonOptions);
        Assert.AreEqual(Convert.ToHexStringLower(SHA256.HashData(definitionBytes)), toolSetEvidence.DefinitionHash);
        if (failedInstallation is not null)
        {
            Assert.AreEqual(failedInstallation.Value.Uid, installation.Uid);
            Assert.AreEqual(partialToolSet!.Value.Uid, toolSet.Value.Uid);
            Assert.AreEqual(partialToolSet.Value.Generation, toolSet.Value.Generation);
        }
        var registration = await store.GetExactAsync<ExtensionRegistrationResource>(ScopedResourceAddress.Create(
            target, ResourceNamespace.Default, ExtensionKinds.ExtensionRegistration, registrationName), default);
        Assert.IsNotNull(registration);
        if (scopeKind == ResourceScopeKind.Instance && drift == "none")
        {
            var tools = factory.Services.GetRequiredService<ToolManagementService>();
            var binding = installation.Definition.ToolBindings.Values.First();
            var requiredTool = await tools.GetToolExactAsync(target, binding.Name, binding.Namespace ?? ResourceNamespace.Default, default);
            Assert.IsNotNull(requiredTool);
            Assert.IsTrue(requiredTool.Value.Definition.Enabled);
            var disabled = await tools.SetToolEnabledAsync(requiredTool.Value.Name, requiredTool.Value.Namespace,
                false, requiredTool.ETag, default, target);
            await factory.Services.GetServices<IAepEnrollmentResourceProvisioner>().OfType<AepEnrollmentToolProvisioner>()
                .Single().ProvisionAsync(registration.Value, handler.Manifest(), default);
            var reconciled = await tools.GetToolExactAsync(target, disabled.Value.Name, disabled.Value.Namespace, default);
            Assert.IsNotNull(reconciled);
            Assert.IsFalse(reconciled.Value.Definition.Enabled);
            Assert.AreEqual(disabled.ETag, reconciled.ETag);
        }
        await factory.Services.GetServices<IAepEnrollmentResourceProvisioner>()
            .OfType<AepEnrollmentBundleProvisioner>().Single()
            .ProvisionAsync(registration.Value, handler.Manifest(), default);
        var repeated = (await store.ListExactAsync<ExtensionBundleInstallationResource>(target,
            ExtensionKinds.ExtensionBundleInstallation, 0, 10, default)).Single();
        Assert.AreEqual(installations.Single().ETag, repeated.ETag);
        Assert.AreEqual(toolSet.ETag, (await store.GetExactAsync<ToolSetResource>(toolSetAddress, default))!.ETag);
        var mutation = await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
            store.PutExactAsync(target, toolSet.Value with
            {
                Definition = toolSet.Value.Definition with { DisplayName = "Forged" }
            }, toolSet.ETag, false, default));
        StringAssert.StartsWith(mutation.Message, "resource_managed:");
        var publication = await Assert.ThrowsExactlyAsync<ToolSetValidationException>(() =>
            factory.Services.GetRequiredService<ToolSetService>().PublishExactAsync(target, toolSet.Value.Namespace,
                toolSet.Value.Name, toolSet.Value.Definition.Version, default));
        Assert.AreEqual("resource_managed", publication.Code);
        var profileService = factory.Services.GetRequiredService<Agentstration.DataSources.DataSourceProfileService>();
        var protectedProfile = await Assert.ThrowsExactlyAsync<Agentstration.DataSources.DataSourceValidationException>(() =>
            profileService.PublishAsync(default, "crawl4ai-web", target, new("1.0.0", true), default));
        Assert.AreEqual("resource_managed", protectedProfile.Code);
        var flowService = factory.Services.GetRequiredService<FlowService>();
        var protectedFlow = await Assert.ThrowsExactlyAsync<ResourceGovernanceViolationException>(() =>
            flowService.PublishVersionExactAsync(target, new("crawl4ai-web-acquisition"), "1.0.0", true, default));
        Assert.AreEqual("resource_managed", protectedFlow.Code);

        if (drift != "none")
            await AssertBundleDriftRejectedAsync(factory, target, registration.Value, handler.Manifest(),
                installation, toolSet, drift);
        else if (scopeKind == ResourceScopeKind.Workspace && !conflictOnFirstApply)
        {
            await enrollment.UnenrollAsync(context, instanceId, default);
            var offline = (await factory.Services.GetRequiredService<ExtensionManagementService>().ListAsync(default))
                .Single(value => value.RegistrationName == registrationName);
            Assert.HasCount(1, offline.BundleInstallations);
            var afterUnenrollment = await Assert.ThrowsExactlyAsync<ToolSetValidationException>(() =>
                factory.Services.GetRequiredService<ToolSetService>().PublishExactAsync(target,
                    toolSet.Value.Namespace, toolSet.Value.Name, toolSet.Value.Definition.Version, default));
            Assert.AreEqual("resource_managed", afterUnenrollment.Code);
        }
    }

    [TestMethod]
    public async Task CredentialRotationPreservesWorkspaceBoundClientIdentity()
    {
        var handler = new EnrollmentLifecycleHandler("extension.pairing-test");
        await using var factory = EnrollmentFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(new EnrollmentHttpClientFactory(handler));
        }));
        var context = await GetBootstrapContextAsync(factory);
        var service = factory.Services.GetRequiredService<AepEnrollmentService>();
        var instanceId = Guid.NewGuid();
        _ = await service.AnnounceAsync(new(
            instanceId,
            new AepExtensionIdentity("extension.pairing-test", "Pairing test", "1.0.0"),
            new Uri("https://extension.example/"),
            new Uri("https://extension.example/aep/enrollment/pair")), default);
        await service.AssignAsync(context, instanceId, ResourceScopeRef.Workspace(context.WorkspaceId), default);
        var code = await service.RotateAsync(context, instanceId, default);
        var credential = await service.ClaimAsync(new(instanceId, instanceId, code.Code), default);
        _ = await service.ReadyAsync(new(instanceId, instanceId, credential.CompletionToken), default);

        _ = await service.RotateCredentialAsync(context, instanceId, default);

        Assert.IsNotNull(handler.Rotation);
        Assert.AreEqual(instanceId, handler.Rotation.InstanceId);
        Assert.AreEqual($"agentstration:{ResourceScopeRef.Workspace(context.WorkspaceId).Value}:{instanceId:D}", handler.Rotation.ClientId);
        Assert.AreEqual(1, handler.PreviousRevocationCount);
    }

    [TestMethod]
    public async Task InstancePairingEnrollmentCanBeUnenrolledAndEnrolledAgainWithoutADuplicateRegistration()
    {
        var handler = new EnrollmentLifecycleHandler("extension.reenrollment-test");
        await using var factory = EnrollmentFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(new EnrollmentHttpClientFactory(handler));
        }));
        var context = await GetBootstrapContextAsync(factory);
        var service = factory.Services.GetRequiredService<AepEnrollmentService>();
        var registrations = factory.Services.GetRequiredService<ExtensionRegistrationManagementService>();
        var initialTarget = ResourceScopeRef.Instance;
        var reenrollmentTarget = ResourceScopeRef.Workspace(context.WorkspaceId);
        var instanceId = Guid.NewGuid();
        _ = await service.AnnounceAsync(new(
            instanceId,
            new AepExtensionIdentity("extension.reenrollment-test", "Re-enrollment test", "1.0.0"),
            new Uri("https://reenrollment.example/"),
            new Uri("https://reenrollment.example/aep/enrollment/pair")), default);
        AepEnrollmentCredential firstCredential;
        using (PushOwnerScope(factory, context, initialTarget))
        {
            await service.AssignAsync(context, instanceId, initialTarget, default);
            var firstCode = await service.RotateAsync(context, instanceId, default);
            firstCredential = await service.ClaimAsync(new(instanceId, instanceId, firstCode.Code), default);
            _ = await service.ReadyAsync(new(instanceId, instanceId, firstCredential.CompletionToken), default);

            await service.UnenrollAsync(context, instanceId, default);
            await service.UnenrollAsync(context, instanceId, default);
        }

        var unenrolled = (await service.ListAsync(context, default)).Single(value => value.Definition.InstanceId == instanceId);
        Assert.AreEqual(AepEnrollmentState.Unpaired, unenrolled.Definition.State);
        Assert.AreEqual("unenrolled", unenrolled.Definition.Outcome);
        Assert.AreEqual(1, handler.UnenrollmentCount);
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            var disabled = await registrations.GetExactAsync(initialTarget, ResourceNamespace.Default, $"paired-{instanceId:N}", default);
            Assert.IsNotNull(disabled);
            Assert.IsFalse(disabled.Value.Definition.Enabled);
        }

        AepEnrollmentCredential secondCredential;
        using (PushOwnerScope(factory, context, reenrollmentTarget))
        {
            await service.AssignAsync(context, instanceId, reenrollmentTarget, default);
            var secondCode = await service.RotateAsync(context, instanceId, default);
            secondCredential = await service.ClaimAsync(new(instanceId, instanceId, secondCode.Code), default);
            _ = await service.ReadyAsync(new(instanceId, instanceId, secondCredential.CompletionToken), default);
        }

        Assert.AreNotEqual(firstCredential.AccessToken, secondCredential.AccessToken);
        using (factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            var enabled = await registrations.GetExactAsync(reenrollmentTarget, ResourceNamespace.Default, $"paired-{instanceId:N}", default);
            Assert.IsNotNull(enabled);
            Assert.IsTrue(enabled.Value.Definition.Enabled);
        }
        var inventory = await factory.Services.GetRequiredService<ExtensionInventoryService>().ListAsync(context, default);
        Assert.HasCount(1, inventory.Where(value => value.EnrollmentInstanceId == instanceId).ToArray());
        var audit = await factory.Services.GetRequiredService<ISecurityAuditStore>().ListLatestAsync(100, default);
        Assert.IsTrue(audit.Any(value => value.Action == SecurityAuditActions.AepEnrollmentUnenrolled && value.TargetAccountId == instanceId));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SharedKeyAnnouncementProvesPossessionAndCreatesTheRegistration(bool provisionContributions)
    {
        var recorder = new RecordingResourceProvisioner();
        var backend = NativeBackend();
        var handler = new EnrollmentLifecycleHandler("extension.shared-key")
        {
            DiscoveryManifest = NativeManifest("extension.shared-key", "Shared key extension", backend)
        };
        var path = Path.GetTempFileName();
        var sharedKey = new string('s', 43);
        await File.WriteAllTextAsync(path, sharedKey + "\n");
        try
        {
            await using var factory = EnrollmentFactory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Agentstration:Extensions:extension.shared-key:EnrollmentMode", "SharedKeyFile");
                builder.UseSetting("Agentstration:Extensions:extension.shared-key:SharedKeyFile:Path", path);
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IAepEnrollmentResourceProvisioner>();
                    if (provisionContributions)
                    {
                        services.AddSingleton<IAepEnrollmentResourceProvisioner>(recorder);
                        services.AddSingleton<IAepEnrollmentResourceProvisioner, AepStorageTypeProvisioner>();
                        services.RemoveAll<IHttpClientFactory>();
                        services.AddSingleton<IHttpClientFactory>(new EnrollmentHttpClientFactory(handler));
                    }
                });
            });
            var context = await GetBootstrapContextAsync(factory);
            var service = factory.Services.GetRequiredService<AepEnrollmentService>();
            var announcement = new AepEnrollmentAnnouncement(
                Guid.NewGuid(),
                new AepExtensionIdentity("extension.shared-key", "Shared key extension", "1.0.0"),
                new Uri("https://shared-key.example/"),
                null,
                AepEnrollmentMethod.SharedKeyFile);
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var proof = new AepEnrollmentProof(timestamp, AepEnrollmentProofs.Sign(announcement, timestamp, sharedKey));

            var response = await service.AnnounceAsync(announcement, proof, default);

            Assert.AreEqual("pending", response.State);
            var targetScope = ResourceScopeRef.Workspace(context.WorkspaceId);
            await service.AssignAsync(context, announcement.InstanceId, targetScope, default);
            var enrollment = (await service.ListAsync(context, default)).Single(value => value.Definition.InstanceId == announcement.InstanceId);
            Assert.AreEqual(AepEnrollmentState.Available, enrollment.Definition.State);
            Assert.AreEqual(AepEnrollmentMode.SharedKeyFile, enrollment.Definition.EnrollmentMode);
            if (provisionContributions)
            {
                Assert.IsNotNull(recorder.Manifest);
                Assert.AreEqual("extension.shared-key", recorder.Manifest.Extension.Id);
                Assert.AreEqual(targetScope, recorder.Registration!.ScopeRef);
            }
            Assert.AreEqual("extension-shared-key", enrollment.Definition.RegistrationName);
            using var systemScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var registration = await factory.Services.GetRequiredService<ExtensionRegistrationManagementService>().GetExactAsync(
                targetScope,
                ResourceNamespace.Default,
                "extension-shared-key",
                default);
            Assert.IsNotNull(registration);
            Assert.AreEqual(announcement.Endpoint, registration.Value.Definition.Endpoint);
            Assert.AreEqual(AepEnrollmentMode.SharedKeyFile, registration.Value.Definition.EnrollmentMode);
            var types = factory.Services.GetRequiredService<StorageTypeManagementService>();
            var ns = ResourceNamespace.Parse(announcement.Extension.Id);
            var installed = await types.GetExactAsync(targetScope, ns, "backend", default);
            var selector = new BootstrapContributionSelector
            {
                Kind = StorageResourceKinds.StorageType,
                ExtensionId = ns.Value,
                ContributionId = "backend"
            };
            var resolver = new BootstrapStorageTypeContributionResolver(factory.Services.GetRequiredService<IResourceStore>());
            var storages = factory.Services.GetRequiredService<StorageManagementService>();
            var bootstrap = new StorageBootstrapResourceHandler(storages);
            var operation = new BootstrapResourceOperationContext("storage", ".", BootstrapProfileScope.Workspace,
                new(WorkspaceId: context.WorkspaceId));
            BootstrapResourceDocument? storage = null;
            string? storageETag = null;
            if (provisionContributions)
            {
                Assert.IsNotNull(installed);
                Assert.AreEqual(StorageAvailability.Ready, installed.Value.ObservedVersions.Single().Availability);
                var initial = await resolver.ResolveAsync(registration.Value, selector, default);
                storage = new()
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = StorageResourceKinds.Storage,
                    Metadata = new() { Name = "enrollment-storage" },
                    Definition = JsonSerializer.SerializeToElement(new
                    {
                        displayName = "Enrollment storage",
                        type = initial.TargetValue!.Value,
                        configuration = new { },
                        envelope = new { }
                    })
                };
                Assert.AreEqual(BootstrapResourceApplyResult.Created, await bootstrap.ApplyAsync(storage, operation, default));
                var created = await storages.GetExactAsync(targetScope, ResourceNamespace.Default, storage.Metadata.Name, default);
                Assert.IsNotNull(created);
                storageETag = created.ETag;
                Assert.AreEqual(BootstrapResourceDisposition.Skip, (await bootstrap.PlanAsync(storage, operation, new(), default)).Disposition);
                Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await bootstrap.ApplyAsync(storage, operation, default));
            }

            await service.UnenrollAsync(context, announcement.InstanceId, default);
            await service.UnenrollAsync(context, announcement.InstanceId, default);
            var unenrolled = (await service.ListAsync(context, default)).Single(value => value.Definition.InstanceId == announcement.InstanceId);
            Assert.AreEqual(AepEnrollmentState.Unpaired, unenrolled.Definition.State);
            var disabled = await factory.Services.GetRequiredService<ExtensionRegistrationManagementService>().GetExactAsync(
                targetScope,
                ResourceNamespace.Default,
                "extension-shared-key",
                default);
            Assert.IsNotNull(disabled);
            Assert.IsFalse(disabled.Value.Definition.Enabled);

            await service.AssignAsync(context, announcement.InstanceId, targetScope, default);
            var reenrolled = (await service.ListAsync(context, default)).Single(value => value.Definition.InstanceId == announcement.InstanceId);
            Assert.AreEqual(AepEnrollmentState.Available, reenrolled.Definition.State);
            var enabled = await factory.Services.GetRequiredService<ExtensionRegistrationManagementService>().GetExactAsync(
                targetScope,
                ResourceNamespace.Default,
                "extension-shared-key",
                default);
            Assert.IsNotNull(enabled);
            Assert.IsTrue(enabled.Value.Definition.Enabled);
            Assert.AreEqual(registration.Value.Uid, enabled.Value.Uid);
            Assert.IsTrue(enabled.Value.Generation > registration.Value.Generation);
            if (provisionContributions)
            {
                Assert.IsNotNull(installed);
                var retained = await types.GetExactAsync(targetScope, ns, "backend", default);
                Assert.IsNotNull(retained);
                Assert.AreEqual(installed.ETag, retained.ETag);
                Assert.AreEqual(registration.Value.Generation, retained.Value.Definition.Versions.Single().Contribution!.ProviderGeneration);
                Assert.AreEqual(StorageAvailability.Unavailable, retained.Value.ObservedVersions.Single().Availability);

                // Reapplying a previously resolved reference must not skip the unavailable provider.
                Assert.IsNotNull(storage);
                var planFailure = await Assert.ThrowsExactlyAsync<StorageException>(() => bootstrap.PlanAsync(storage, operation, new(), default));
                var applyFailure = await Assert.ThrowsExactlyAsync<StorageException>(() => bootstrap.ApplyAsync(storage, operation, default));
                Assert.AreEqual("storage_provider_unavailable", planFailure.Code);
                Assert.AreEqual("storage_provider_unavailable", applyFailure.Code);
                var unchanged = await storages.GetExactAsync(targetScope, ResourceNamespace.Default, storage.Metadata.Name, default);
                Assert.IsNotNull(unchanged);
                Assert.AreEqual(storageETag, unchanged.ETag);

                var unavailable = await Assert.ThrowsExactlyAsync<BootstrapDependencyException>(() =>
                    resolver.ResolveAsync(enabled.Value, selector, default));
                Assert.AreEqual("contribution_unavailable", unavailable.Code);

                var provisioner = factory.Services.GetServices<IAepEnrollmentResourceProvisioner>().OfType<AepStorageTypeProvisioner>().Single();
                var changed = backend with { Limits = new(2, 1, 1) };
                var conflict = await Assert.ThrowsExactlyAsync<StorageException>(() =>
                    provisioner.ProvisionAsync(enabled.Value, NativeManifest(ns.Value, "Shared key extension", changed), default));
                Assert.AreEqual("storage_type_version_immutable", conflict.Code);

                await provisioner.ProvisionAsync(enabled.Value,
                    NativeManifest(ns.Value, "Shared key extension", backend, changed with { Version = "2.0.0" }), default);
                var updated = await types.GetExactAsync(targetScope, ns, "backend", default);
                Assert.IsNotNull(updated);
                Assert.AreEqual(installed.Value.Uid, updated.Value.Uid);
                Assert.AreEqual(StorageAvailability.Unavailable, updated.Value.ObservedVersions.Single(item => item.Version == "1.0.0").Availability);
                Assert.AreEqual(StorageAvailability.Ready, updated.Value.ObservedVersions.Single(item => item.Version == "2.0.0").Availability);
                var resolved = await resolver.ResolveAsync(enabled.Value, selector, default);
                Assert.AreEqual("2.0.0", resolved.TargetValue!.Value.GetProperty("version").GetString());
            }
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public async Task SharedKeyAnnouncementRejectsAnInvalidProofBeforeRegistration()
    {
        var path = Path.GetTempFileName();
        await File.WriteAllTextAsync(path, new string('s', 43) + "\n");
        try
        {
            await using var factory = EnrollmentFactory().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Agentstration:Extensions:extension.invalid-proof:EnrollmentMode", "SharedKeyFile");
                builder.UseSetting("Agentstration:Extensions:extension.invalid-proof:SharedKeyFile:Path", path);
            });
            var context = await GetBootstrapContextAsync(factory);
            var announcement = new AepEnrollmentAnnouncement(
                Guid.NewGuid(),
                new AepExtensionIdentity("extension.invalid-proof", "Invalid proof", "1.0.0"),
                new Uri("https://invalid-proof.example/"),
                null,
                AepEnrollmentMethod.SharedKeyFile);

            var exception = await Assert.ThrowsAsync<AepEnrollmentException>(() => factory.Services
                .GetRequiredService<AepEnrollmentService>()
                .AnnounceAsync(announcement, new AepEnrollmentProof(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "invalid"), default));

            Assert.AreEqual("shared_key_proof_invalid", exception.Code);
            using var systemScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var registration = await factory.Services.GetRequiredService<ExtensionRegistrationManagementService>().GetExactAsync(
                ResourceScopeRef.Instance,
                ResourceNamespace.Default,
                "extension-invalid-proof",
                default);
            Assert.IsNull(registration);
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public async Task ExtensionInventoryPreservesDistinctScopesAndLinksThePairedRegistration()
    {
        var handler = new EnrollmentLifecycleHandler("extension.inventory-test");
        await using var factory = EnrollmentFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Agentstration:Extensions:extension.inventory-test:Endpoint", "https://extension.example/");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(new EnrollmentHttpClientFactory(handler));
            });
        });
        var context = await GetBootstrapContextAsync(factory);
        var enrollment = factory.Services.GetRequiredService<AepEnrollmentService>();
        var instanceId = Guid.NewGuid();
        _ = await enrollment.AnnounceAsync(new(
            instanceId,
            new AepExtensionIdentity("extension.inventory-test", "Inventory test", "1.0.0"),
            new Uri("https://extension.example/"),
            new Uri("https://extension.example/aep/enrollment/pair")), default);

        var before = await factory.Services.GetRequiredService<ExtensionInventoryService>().ListAsync(context, default);
        var announced = before.Where(value => value.Endpoint == new Uri("https://extension.example/")).ToArray();
        Assert.HasCount(2, announced);
        Assert.HasCount(1, announced.Where(value => value.RegistrationName is not null));
        Assert.IsNull(announced.Single(value => value.EnrollmentInstanceId == instanceId).RegistrationName);

        await enrollment.AssignAsync(context, instanceId, ResourceScopeRef.Workspace(context.WorkspaceId), default);
        var code = await enrollment.RotateAsync(context, instanceId, default);
        var credential = await enrollment.ClaimAsync(new(instanceId, instanceId, code.Code), default);
        _ = await enrollment.ReadyAsync(new(instanceId, instanceId, credential.CompletionToken), default);

        var after = await factory.Services.GetRequiredService<ExtensionInventoryService>().ListAsync(context, default);
        var paired = after.Where(value => value.Endpoint == new Uri("https://extension.example/")).ToArray();
        Assert.HasCount(2, paired);
        var enrolled = paired.Single(value => value.EnrollmentInstanceId == instanceId);
        Assert.AreEqual(ResourceScopeRef.Workspace(context.WorkspaceId), enrolled.RegistrationScopeRef);
        Assert.IsNotNull(enrolled.RegistrationName);
        Assert.AreEqual(AepEnrollmentState.Available, enrolled.EnrollmentStatus);
        Assert.AreEqual("unavailable", enrolled.AvailabilityStatus);
        Assert.HasCount(1, enrolled.Connections);
        Assert.StartsWith("paired-", enrolled.Connections[0].RegistrationName, StringComparison.Ordinal);
        Assert.AreNotEqual(enrolled.RegistrationScopeRef, paired.Single(value => value.EnrollmentInstanceId is null).RegistrationScopeRef);
    }

    [TestMethod]
    [DataRow(ResourceScopeKind.Instance)]
    [DataRow(ResourceScopeKind.Tenant)]
    [DataRow(ResourceScopeKind.Workspace)]
    public async Task PairingInstallsOpenApiBundleAtExactScopeAndProtectsPublishedResources(ResourceScopeKind scopeKind)
    {
        var bundle = openapi::Agentstration.Extensions.OpenApi.OpenApiDataSourceProfileBundle.Create();
        var handler = new EnrollmentLifecycleHandler("Agentstration.Extensions.OpenApi", bundleOverride: bundle);
        await using var factory = EnrollmentFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IHttpClientFactory>();
            services.AddSingleton<IHttpClientFactory>(new EnrollmentHttpClientFactory(handler));
            services.RemoveAll<IHttpMessageHandlerFactory>();
            services.AddSingleton<IHttpMessageHandlerFactory>(new EnrollmentHttpClientFactory(handler));
            services.RemoveAll<IToolProviderDiscovery>();
            services.AddSingleton<IToolProviderDiscovery, OpenApiToolDiscovery>();
        }));
        var context = await GetBootstrapContextAsync(factory);
        var enrollment = factory.Services.GetRequiredService<AepEnrollmentService>();
        var target = scopeKind switch
        {
            ResourceScopeKind.Instance => ResourceScopeRef.Instance,
            ResourceScopeKind.Tenant => ResourceScopeRef.Tenant(context.TenantId),
            _ => ResourceScopeRef.Workspace(context.WorkspaceId)
        };
        var instanceId = Guid.NewGuid();
        _ = await enrollment.AnnounceAsync(new(instanceId, handler.Manifest().Extension,
            new Uri("https://openapi.example/"), new Uri("https://openapi.example/aep/enrollment/pair")), default);
        using var ownerScope = PushOwnerScope(factory, context, target);
        await enrollment.AssignAsync(context, instanceId, target, default);
        var code = await enrollment.RotateAsync(context, instanceId, default);
        var credential = await enrollment.ClaimAsync(new(instanceId, instanceId, code.Code), default);
        try
        {
            _ = await enrollment.ReadyAsync(new(instanceId, instanceId, credential.CompletionToken), default);
        }
        catch (AepEnrollmentException exception)
        {
            using var systemScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var failed = await factory.Services.GetRequiredService<IResourceStore>()
                .ListExactAsync<ExtensionBundleInstallationResource>(target, ExtensionKinds.ExtensionBundleInstallation, 0, 10, default);
            Assert.Fail(failed.SingleOrDefault()?.Value.Definition.Diagnostic ?? exception.ToString());
        }
        using var readScope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var store = factory.Services.GetRequiredService<IResourceStore>();
        var installed = (await store.ListExactAsync<ExtensionBundleInstallationResource>(target,
            ExtensionKinds.ExtensionBundleInstallation, 0, 10, default)).Single();
        Assert.AreEqual(ExtensionBundleInstallationState.Installed, installed.Value.Definition.State);
        Assert.AreEqual(bundle.Id, installed.Value.Definition.BundleId);
        Assert.HasCount(2, installed.Value.Definition.ToolBindings);
        Assert.HasCount(8, installed.Value.Definition.ManagedResources);
        Assert.IsTrue(installed.Value.Definition.ManagedResources.All(value => value.ScopeRef == target));
        var tools = (await store.ListExactAsync<ToolResource>(target, ToolResourceKinds.Tool, 0, int.MaxValue, default))
            .Where(value => value.Value.Definition.Provider?.Name == $"paired-{instanceId:N}").ToArray();
        Assert.HasCount(2, tools);
        Assert.IsTrue(tools.All(value => value.Value.Definition.Enabled));
        var flows = factory.Services.GetRequiredService<FlowService>();
        foreach (var name in new[] { "openapi-discovery", "openapi-acquisition" })
        {
            var flow = await flows.GetExactAsync(target, new(name), default);
            Assert.IsNotNull(flow);
            var failure = await Assert.ThrowsExactlyAsync<ResourceGovernanceViolationException>(() =>
                flows.PublishVersionExactAsync(target, new(name), flow.Value.Version, true, default));
            Assert.AreEqual("resource_managed", failure.Code);
        }
        var registration = (await store.GetExactAsync<ExtensionRegistrationResource>(ScopedResourceAddress.Create(
            target, ResourceNamespace.Default, ExtensionKinds.ExtensionRegistration, $"paired-{instanceId:N}"), default))!;
        await factory.Services.GetServices<IAepEnrollmentResourceProvisioner>().OfType<AepEnrollmentBundleProvisioner>()
            .Single().ProvisionAsync(registration.Value, handler.Manifest(), default);
        var repeated = (await store.ListExactAsync<ExtensionBundleInstallationResource>(target,
            ExtensionKinds.ExtensionBundleInstallation, 0, 10, default)).Single();
        Assert.AreEqual(installed.ETag, repeated.ETag);
    }
}
