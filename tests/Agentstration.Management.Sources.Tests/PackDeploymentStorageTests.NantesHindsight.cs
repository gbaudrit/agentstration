using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Asc.Abstractions;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Extensions.Hindsight;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.ConnectedServices;
using Agentstration.Infrastructure.Storage;
using Agentstration.Infrastructure.Tools;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    private const string NantesHindsightRegistration = "nantes-offline-hindsight";
    private const string NantesHindsightProfile = "hindsight-memory";
    private const string NantesHindsightVersion = "1.0.0";

    private async Task<StoredResource<StoreProfileVersionResource>> ProvisionNantesHindsightAsync(IServiceProvider native,
        ResourceScopeRef tenant, Guid actor, CancellationToken token)
    {
        var instance = ResourceScopeRef.Instance;
        var ns = ResourceNamespace.Default;
        var extensionNamespace = ResourceNamespace.Parse(HindsightContracts.Id);
        var empty = JsonSerializer.SerializeToElement(new { });
        var use = new DescendantUsePolicy { Grants = [new(tenant, IncludeDescendants: true)] };
        var store = native.GetRequiredService<IResourceStore>();
        using var system = native.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var transport = native.GetRequiredService<NantesOfflineHindsightTransport>();
        // Seed the existing native registration boundary. Staged enrollment and catalogue discovery are separate qualifications.
        var registration = (await store.PutExactAsync(instance, new ExtensionRegistrationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ExtensionKinds.ExtensionRegistration,
            ScopeRef = instance,
            Metadata = new() { Name = NantesHindsightRegistration },
            Generation = 1,
            Definition = new() { DisplayName = "Offline Hindsight", Endpoint = transport.Endpoint, ExpectedExtensionId = HindsightContracts.Id }
        }, null, true, token)).Value;
        Assert.IsEmpty(AepDescriptorValidator.Validate(transport.Manifest));
        var provisioners = native.GetServices<IAepEnrollmentResourceProvisioner>().ToArray();
        await provisioners.OfType<AepStorageTypeProvisioner>().Single().ProvisionAsync(registration, transport.Manifest, token);
        await provisioners.OfType<AepEnrollmentConnectedServiceTypeProvisioner>().Single().ProvisionAsync(registration, transport.Manifest, token);
        await provisioners.OfType<AepEnrollmentToolProvisioner>().Single().ProvisionAsync(registration, transport.Manifest, token);
        await GrantAsync(registration);

        var secrets = native.GetRequiredService<SecretManagementService>();
        var vault = await secrets.CreateVaultAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Vault,
            ScopeRef = instance,
            Metadata = new() { Name = NantesHindsightRegistration },
            Definition = new() { DisplayName = "Offline Hindsight", ProviderType = "nantes-offline" }
        }, token);
        var secret = await secrets.CreateSecretAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Secret,
            ScopeRef = instance,
            Metadata = new() { Name = NantesHindsightRegistration },
            Definition = new() { DisplayName = "Offline Hindsight", Vault = new(vault.Value.Name, instance, ns), Key = "token" }
        }, token);
        var connectedTypes = native.GetRequiredService<ConnectedServiceTypeManagementService>();
        var connectedType = await connectedTypes.GetExactAsync(instance, extensionNamespace, HindsightContracts.Service.Id, token);
        Assert.IsNotNull(connectedType);
        var governance = native.GetRequiredService<IResourceGovernanceContext>();
        using (governance.Push(connectedType.Value.Governance))
            connectedType = await connectedTypes.PutExactAsync(instance, extensionNamespace, connectedType.Value.Name,
                connectedType.Value.Definition with { UsePolicy = use }, connectedType.ETag, token);
        await GrantAsync(connectedType.Value);
        var serviceType = connectedType.Value.Definition.Versions.Single();
        var service = (await native.GetRequiredService<ConnectedServiceManagementService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedServiceResourceKinds.ConnectedService,
            ScopeRef = instance,
            Metadata = new() { Name = NantesHindsightRegistration },
            Definition = new()
            {
                DisplayName = "Offline Hindsight",
                Options = empty,
                UsePolicy = use,
                Type = new()
                {
                    Type = new(connectedType.Value.Name, instance, extensionNamespace),
                    TypeUid = connectedType.Value.Uid,
                    Version = serviceType.Version,
                    SchemaDigest = serviceType.SchemaDigest
                },
                Bindings =
                [
                    new() { InputId = "endpoint", Kind = ConnectedServiceBindingKind.Literal, Literal = JsonSerializer.SerializeToElement("http://127.0.0.1:9/") },
                    new() { InputId = "token", Kind = ConnectedServiceBindingKind.Secret, Secret = new(secret.Value.Address, instance) }
                ]
            }
        }, token)).Value;
        await GrantAsync(service);

        var storageTypes = native.GetRequiredService<StorageTypeManagementService>();
        var storageType = await storageTypes.GetExactAsync(instance, extensionNamespace, HindsightContracts.StorageTypeId, token);
        Assert.IsNotNull(storageType);
        using (governance.Push(storageType.Value.Governance))
            storageType = await storageTypes.PutExactAsync(instance, extensionNamespace, storageType.Value.Name,
                storageType.Value.Definition with { UsePolicy = use }, storageType.ETag, token);
        await GrantAsync(storageType.Value);
        var storageVersion = storageType.Value.Definition.Versions.Single();
        var storage = (await native.GetRequiredService<StorageManagementService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.Storage,
            ScopeRef = instance,
            Metadata = new() { Name = NantesHindsightRegistration },
            Definition = new()
            {
                DisplayName = "Offline Hindsight",
                Type = new()
                {
                    Type = new(storageType.Value.Name, instance, extensionNamespace),
                    TypeUid = storageType.Value.Uid,
                    Version = storageVersion.Version,
                    SchemaDigest = storageVersion.SchemaDigest,
                    ContractDigest = storageVersion.ContractDigest
                },
                ConnectedService = new() { Service = new(service.Address, instance), ServiceUid = service.Uid, Generation = service.Generation },
                ConnectedServiceType = service.Definition.Type,
                Bindings = storageVersion.Requirements.Select(requirement => new StorageExportBinding(requirement.Id,
                    serviceType.Exports.Single(export => export.Id == requirement.Id))).ToArray(),
                Configuration = empty,
                Envelope = empty
            }
        }, token)).Value;
        await GrantAsync(storage);

        var storageReference = new StorageRevisionReference(new(instance, storage.Namespace, storage.Kind, storage.Name),
            storage.Uid, storage.Generation, StorageDigests.Binding(storage.Definition));
        var profiles = native.GetRequiredService<StoreProfileManagementService>();
        var choice = (await profiles.ListStoreTypesAsync(storageReference, instance, null, token))
            .Single(option => option.Type.ContributionId == HindsightContracts.MemoryStoreTypeId);
        var draft = (await profiles.CreateAsync(new(NantesHindsightProfile, new("Offline Hindsight memory",
            storageReference, choice.Type, empty, choice.Operations), instance, ns), token)).Value;
        await GrantAsync(draft);
        return await PublishAndActivateNantesHindsightAsync(native, tenant, actor, registration, draft, token);

        Task GrantAsync(Resource resource) => GrantNantesHindsightUseAsync(native, tenant, resource, token);
    }

    private async Task<StoredResource<StoreProfileVersionResource>> PublishAndActivateNantesHindsightAsync(IServiceProvider native,
        ResourceScopeRef tenant, Guid actor, ExtensionRegistrationResource registration, StoreProfileDefinitionResource draft,
        CancellationToken token)
    {
        var instance = ResourceScopeRef.Instance;
        var ns = ResourceNamespace.Default;
        var store = native.GetRequiredService<IResourceStore>();
        var profiles = native.GetRequiredService<StoreProfileManagementService>();
        var definition = new ScopedResourceAddress(instance, draft.Namespace, draft.Kind, draft.Name);
        var publication = await ExecuteAsync(new(BootstrapDeclarativeSelectionMode.Explicit, 1)
        {
            PublishStoreProfile = new(definition, draft.Uid, NantesHindsightVersion)
        });
        var exact = await profiles.GetVersionAsync(instance, ns, NantesHindsightProfile, NantesHindsightVersion, token);
        Assert.AreEqual(exact.Value.Uid, publication.Revision?.Uid);
        Assert.AreEqual(exact.ETag, publication.Revision?.ETag);
        var reference = StoreProfileManagementService.Reference(exact.Value);
        Assert.AreEqual(reference.Address, publication.Address);
        TestContext.WriteLine("Bootstrap published the exact Instance hindsight-memory@1.0.0 Store profile.");
        // Existing profile use is governed by the draft; the physically pinned publication also needs Discover.
        await native.GetRequiredService<IResourceAccessPolicyService>().PutAsync(new(
            new(exact.Value.Uid, instance, exact.Value.Namespace, exact.Value.Kind, exact.Value.Generation, exact.Value.Version),
            [new(tenant, [ResourceAccessAction.Discover], IncludeDescendants: true)]), null, token);
        var provider = (await store.GetExactAsync<ToolProviderResource>(new(instance, ns,
            ToolResourceKinds.ToolProvider, registration.Name), token))!.Value;
        await GrantAsync(provider);
        foreach (var operation in new[] { HindsightContracts.Recall, HindsightContracts.Retain })
        {
            var address = new ScopedResourceAddress(instance, ns, ToolResourceKinds.Tool,
                ToolManagementService.ToolResourceName(registration.Name, operation));
            var activation = await ExecuteAsync(new(BootstrapDeclarativeSelectionMode.Explicit, 1)
            {
                ActivateStoreTool = new(reference.Address, reference.Uid, reference.Digest, operation)
            });
            var tool = await store.GetExactAsync<ToolResource>(address, token);
            Assert.IsNotNull(tool);
            Assert.IsTrue(tool.Value.Definition.Enabled);
            Assert.AreEqual(address, activation.Address);
            Assert.AreEqual(tool.Value.Uid, activation.Revision?.Uid);
            Assert.AreEqual(tool.ETag, activation.Revision?.ETag);
            await GrantAsync(tool.Value);
            TestContext.WriteLine($"Bootstrap activated the exact Hindsight {operation} Tool.");
        }
        return exact;

        Task GrantAsync(Resource resource) => GrantNantesHindsightUseAsync(native, tenant, resource, token);

        async Task<BootstrapDeclarativeEffectReceipt> ExecuteAsync(BootstrapDeclarativePlanOptions options)
        {
            var execution = await ExecuteNantesHindsightPlanAsync(native, new([]) { DeclarativePlanOptions = options }, actor, token);
            var step = execution.Steps.Single();
            Assert.AreEqual(BootstrapDeclarativeStepState.Committed, step.State);
            Assert.IsNotNull(step.Receipt);
            return step.Receipt;
        }
    }

    private static async Task GrantNantesHindsightUseAsync(IServiceProvider native, ResourceScopeRef tenant,
        Resource resource, CancellationToken token)
    {
        var instance = ResourceScopeRef.Instance;
        var policies = native.GetRequiredService<IResourceAccessPolicyStore>();
        var current = await policies.GetAsync(resource.Uid, instance, token);
        var identity = new ResourceAccessIdentity(resource.Uid, instance, resource.Namespace, resource.Kind, resource.Generation);
        var grants = (current?.Policy.Grants ?? []).Where(grant => grant.TargetScopeRef != tenant);
        await policies.PutAsync(new(identity, [.. grants, new(tenant, [ResourceAccessAction.Discover, ResourceAccessAction.Use], IncludeDescendants: true)]),
            current?.ETag, token);
    }

    private static async Task<BootstrapDeclarativeExecution> ExecuteNantesHindsightPlanAsync(IServiceProvider native,
        BootstrapProfileSelection selection, Guid actor, CancellationToken token)
    {
        var planner = native.GetRequiredService<BootstrapProfileManagementService>();
        var preview = await planner.PreviewAsync(selection, actor, token);
        var plan = preview.DeclarativePlan!;
        Assert.IsTrue(plan.CanApprove, string.Join("\n", plan.Issues.Select(issue => $"{issue.Code} {issue.ActionId}")));
        var app = await planner.StartAsync(new([], plan.Fingerprint, RequestId: Guid.NewGuid())
        {
            Composition = selection.Composition,
            DeclarativePlanOptions = selection.DeclarativePlanOptions
        }, actor, token);
        for (var remaining = plan.Actions.Count; remaining > 0; remaining--)
            if (!await planner.ProcessNextAsync(token)) break;
        var applied = await planner.GetApplicationAsync(app.Name, actor, token);
        Assert.IsNotNull(applied);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, applied.Definition.Status,
            string.Join("\n", applied.Definition.DeclarativeExecution!.Steps.Where(step => step.Code is not null).Select(step => $"{step.Id} {step.Code}")));
        return applied.Definition.DeclarativeExecution!;
    }

    private static bool IsHindsightReferenceIssue(BootstrapCompositionDependencyIssue issue) =>
        issue.Resource.Name == "nantes-veille-memoire" && issue.TargetKind == StoreProfileKinds.Definition;

    private static void AssertNantesHindsightProof(BootstrapCompositionPreview preview, StoredResource<StoreProfileVersionResource> hindsight)
    {
        var plan = preview.DeclarativePlan!;
        var publication = StoreProfileManagementService.Reference(hindsight.Value).Address;
        var matching = plan.Actions.Where(action => action.Resource == publication.Address && action.Owner == publication.ScopeRef).ToArray();
        Assert.HasCount(1, matching, "This plan must retain the exact Hindsight Store profile publication.");
        var retain = matching[0];
        Assert.AreEqual(BootstrapDeclarativeActionKind.Retain, retain.Kind);
        var expected = new BootstrapCompositionDependencyRevision(hindsight.Value.Uid, hindsight.Value.Generation,
            hindsight.ETag, hindsight.Value.Version);
        Assert.AreEqual(expected, retain.ExpectedRevision);
        var agent = plan.Actions.Single(action => action.Resource?.Name == "nantes-veille-memoire");
        Assert.Contains(retain.Id, agent.DependsOn);
    }

    private sealed class NantesOfflineHindsightTransport(bool embedded)
    {
        private readonly NantesEmbeddedHindsightRelease? catalogue = embedded ? new() : null;
        internal Uri Endpoint { get; } = new("https://nantes-offline-hindsight.invalid/");
        internal AepIssuedStaticBearerCredential Credentials { get; } = AepStaticBearerCredentials.Generate("nantes-bootstrap");
        internal AepManifest Manifest { get; } = ReadManifest(embedded);

        internal async Task<HttpResponseMessage?> RespondAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri is not { } target || target.GetLeftPart(UriPartial.Authority) != Endpoint.GetLeftPart(UriPartial.Authority))
                return null;
            if (catalogue is not null && (request.Headers.Authorization?.Scheme != "Bearer"
                || request.Headers.Authorization.Parameter != Credentials.AccessToken))
                return new(HttpStatusCode.Unauthorized);
            if (request.Method == HttpMethod.Get && target.AbsolutePath == AepProtocol.DiscoveryPath)
                return Reply(Manifest);
            if (request.Method == HttpMethod.Get && catalogue is not null)
                return catalogue.Respond(target, Manifest.Extension);
            if (request.RequestUri != new Uri(Endpoint, HindsightContracts.ServerPath)) return null;
            if (request.Method != HttpMethod.Post) return new(HttpStatusCode.MethodNotAllowed);
            var message = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            var method = message.GetProperty("method").GetString();
            if (method == "notifications/initialized") return new(HttpStatusCode.Accepted);
            var capabilities = new { tools = new { } };
            var serverInfo = new { name = HindsightContracts.Id, version = Manifest.Extension.Version };
            var mappings = Manifest.Contributions.StoreTypes!.Single(type => type.Id == HindsightContracts.MemoryStoreTypeId)
                .Versions.Single().NativeOperations;
            object result = method switch
            {
                "server/discover" => new
                {
                    supportedVersions = new[] { AscContract.McpProtocolVersion },
                    capabilities,
                    _meta = new Dictionary<string, object> { ["io.modelcontextprotocol/serverInfo"] = serverInfo }
                },
                "initialize" => new { protocolVersion = message.GetProperty("params").GetProperty("protocolVersion").GetString(), capabilities, serverInfo },
                "tools/list" => new
                {
                    tools = mappings.Select(mapping => new
                    { name = mapping.Mcp.Tool, inputSchema = mapping.Input.Schema, outputSchema = mapping.Output.Schema }).ToArray()
                },
                _ => throw new AssertFailedException("Unexpected Hindsight MCP method in the Nantes fixture.")
            };
            return Reply(new { jsonrpc = "2.0", id = message.GetProperty("id"), result });
        }

        private static AepManifest ReadManifest(bool embedded)
        {
            var native = HindsightContracts.CreateManifest(reflectEnabled: false, retainEnabled: true);
            return embedded ? native with
            {
                Capabilities = new Dictionary<string, AepCapabilityDescriptor>(native.Capabilities, StringComparer.Ordinal)
                {
                    [AepDeclarativeCatalogueProtocol.Capability] = new(AepDeclarativeCatalogueProtocol.Version, AepDeclarativeCatalogueProtocol.Path)
                }
            } : native;
        }

        private static HttpResponseMessage Reply<T>(T content) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(content, options: AepProtocol.JsonOptions) };
    }
}
