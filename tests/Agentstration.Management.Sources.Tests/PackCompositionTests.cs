using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Packs;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Work;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class PackCompositionTests
{
    [TestMethod]
    public async Task CreateProjectStoresImmutableWorkspaceSnapshot()
    {
        var directory = Path.Combine(Path.GetTempPath(), "agentstration-pack-composition-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await using var provider = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<ICurrentRequestContext, SystemOperationRequestContext>()
            .AddSqliteControlPlane($"Data Source={Path.Combine(directory, "management.db")};Pooling=False")
            .BuildServiceProvider();
        try
        {
            var store = provider.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(default);
            var artifacts = new FileSystemPackArtifactStore(Path.Combine(directory, "artifacts"));
            var service = new PackCompositionService(store, artifacts, new ZipPackArchiveReader(), new CatalogStub(), TimeProvider.System);

            var project = await service.CreateProjectAsync(new()
            {
                Publisher = "local",
                Name = "workspace-assistant",
                Version = "0.1.0",
                DisplayName = "Workspace Assistant",
                Resources = [CatalogStub.Entry]
            }, default);

            Assert.AreEqual(PackProjectSourceKind.WorkspaceSnapshot, project.Value.Definition.SourceKind);
            Assert.IsNull(project.Value.Definition.Origin);
            Assert.HasCount(3, project.Value.Definition.SourceResources);
            Assert.AreEqual(1, project.Value.Definition.SourceResources.Count(resource => resource.ExplicitlySelected));
            await using var source = await artifacts.OpenReadAsync(project.Value.Definition.SourceArtifact, default);
            using var archive = new ZipArchive(source, ZipArchiveMode.Read);
            Assert.IsNotNull(archive.GetEntry("pack.json"));
            Assert.IsNotNull(archive.GetEntry("agents/concierge.json"));
            using var agentDocument = await JsonDocument.ParseAsync(archive.GetEntry("agents/concierge.json")!.Open());
            Assert.AreEqual("model-reasoning", agentDocument.RootElement.GetProperty("definition").GetProperty("modelProfile").GetProperty("binding").GetString());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [TestMethod]
    public async Task PortableProjectEditsAndBuildsAnExactVerifiedProfileWithoutInstalling()
    {
        await RunPortableFixtureAsync(new CatalogStub(), async (service, authoring, store) =>
        {
            var selection = new[] { CatalogStub.Entry, CatalogStub.Flow, CatalogStub.Agent };
            var command = PortableCommand(selection);
            var preview = await service.PreviewAsync(new(selection) { PortableProfile = true }, default);
            Assert.IsTrue(preview.CanCreate, string.Join("; ", preview.Issues.Select(issue => issue.Message)));
            var binding = preview.Bindings.Single();
            Assert.AreEqual("model-default-agent-concierge-modelprofile", binding.Name);

            var project = await service.CreateProjectAsync(command, default);
            Assert.AreEqual(PackProjectSourceKind.PortableProfile, project.Value.Definition.SourceKind);
            Assert.IsTrue(project.Value.Definition.SourceResources.All(resource => resource.ExplicitlySelected));
            var docs = await authoring.ListSourceDocumentsAsync(project.Value.Uid, default);
            Assert.HasCount(3, docs);
            var agent = docs.Single(doc => doc.Kind == AgentResourceKinds.Agent);
            using (var document = JsonDocument.Parse(agent.Source))
            {
                var native = document.RootElement;
                Assert.IsFalse(native.TryGetProperty("uid", out _));
                Assert.IsFalse(native.TryGetProperty("status", out _));
                Assert.IsFalse(native.TryGetProperty("scopeRef", out _));
                Assert.AreEqual(binding.Name, native.GetProperty("definition").GetProperty("modelProfile").GetProperty("binding").GetString());
                Assert.IsTrue(native.GetProperty("definition").GetProperty("inputSchema").GetProperty("properties").TryGetProperty("uid", out _));
            }
            var edited = JsonNode.Parse(agent.Source)!.AsObject();
            edited["definition"]!["description"] = "Edited portable definition";
            project = await authoring.UpdateSourceDocumentAsync(project.Value.Uid, new(agent.Path, edited.ToJsonString()), project.ETag, default);
            project = await authoring.UpdateProjectAsync(project.Value.Uid,
                new("0.2.0", "Portable Assistant", null), project.ETag, default);
            var build = await authoring.BuildAsync(project.Value.Uid, default);
            Assert.IsTrue(build.Value.Definition.PortableProfile);
            Assert.AreNotEqual(project.Value.Uid.ToString("N"), project.Value.Name);
            Assert.AreNotEqual(build.Value.Uid.ToString("N"), build.Value.Name);
            Assert.AreEqual(build.Value.Uid, (await authoring.GetProjectAsync(project.Value.Uid, default))?.Value.Definition.LastBuildId);

            await using var opened = await authoring.OpenBuildAsync(project.Value.Uid, build.Value.Uid, default);
            var archive = await new ZipPackArchiveReader().ReadAsync(opened, build.Value.Definition.Artifact.FileName, default);
            Assert.IsEmpty(archive.Resources);
            Assert.IsNotNull(archive.ProfileIndex);
            Assert.AreEqual($"sha256:{build.Value.Definition.Artifact.Sha256}", archive.ProfileIndex.ArchiveDigest);
            var pin = new PackArchivePin(archive.ProfileIndex.Identity, archive.ProfileIndex.Version, archive.ProfileIndex.ArchiveDigest);
            await using var exact = await authoring.OpenExactBuildAsync(CatalogStub.Scope, project.Value.Uid, build.Value.Uid, pin, default);
            Assert.IsNotNull(exact);
            Assert.IsNull(await authoring.OpenExactBuildAsync(CatalogStub.Scope, project.Value.Uid, build.Value.Uid,
                pin with { Version = "0.1.0" }, default));
            Assert.IsNull(await authoring.OpenExactBuildAsync(CatalogStub.Scope, build.Value.Uid, project.Value.Uid, pin, default));
            Assert.IsNull(await authoring.OpenExactBuildAsync(ResourceScopeRef.Workspace(Guid.NewGuid()),
                project.Value.Uid, build.Value.Uid, pin, default));
            var profile = archive.ProfileContents.Single();
            Assert.AreEqual(new PackProfileIdentity(new("local.workspace-assistant"), "workspace-assistant", "0.2.0"), profile.Pin.Identity);
            CollectionAssert.AreEqual(new[] { "agents/concierge.json", "flows/main-flow.json", "entries/main-entry.json" },
                profile.Pin.Resources.Select(resource => resource.File.Path).ToArray());
            var descriptor = profile.Descriptor!.Value.GetProperty("definition");
            Assert.AreEqual("0.2.0", descriptor.GetProperty("version").GetString());
            var requirement = descriptor.GetProperty("bindings").EnumerateArray().Single();
            Assert.AreEqual(binding.Name, requirement.GetProperty("name").GetString());
            Assert.AreEqual("modelProfile", requirement.GetProperty("targetKind").GetString());
            Assert.IsFalse(requirement.TryGetProperty("defaultTarget", out _));
            Assert.DoesNotContain("reasoning", profile.Descriptor!.Value.GetRawText());
            Assert.AreEqual("Edited portable definition", profile.Resources[0].Manifest.GetProperty("definition").GetProperty("description").GetString());

            var error = await Assert.ThrowsExactlyAsync<PackValidationException>(() => authoring.PreviewBuildAsync(project.Value.Uid, build.Value.Uid, default));
            Assert.AreEqual("pack_profile_requires_bootstrap", error.Code);
            error = await Assert.ThrowsExactlyAsync<PackValidationException>(() => authoring.InstallBuildAsync(project.Value.Uid, build.Value.Uid, default));
            Assert.AreEqual("pack_profile_requires_bootstrap", error.Code);
            Assert.IsEmpty(await store.ListAllAsync<InstalledPackResource>(PackKinds.InstalledPack, default));
        });
    }

    [TestMethod]
    [DataRow("missing-flow", "pack_portable_dependency_not_selected")]
    [DataRow("no-workspace", "pack_portable_workspace_required")]
    [DataRow("other-workspace", "pack_portable_definition_outside_workspace")]
    [DataRow("target-uid", "pack_portable_definition_target_bound")]
    [DataRow("literal-credential", "pack_portable_definition_credential")]
    public async Task PortableCompositionRefusesUnsafeOrUnavailableDefinitions(string scenario, string expected)
    {
        await RunPortableFixtureAsync(new CatalogStub(scenario), async (service, _, store) =>
        {
            PackCompositionResourceKey[] selection = scenario == "missing-flow"
                ? [CatalogStub.Entry] : [CatalogStub.Entry, CatalogStub.Agent, CatalogStub.Flow];
            var preview = await service.PreviewAsync(new(selection) { PortableProfile = true }, default);
            Assert.IsFalse(preview.CanCreate);
            Assert.Contains(issue => issue.Code == expected, preview.Issues);
            Assert.DoesNotContain("fixture-credential", string.Join(" ", preview.Issues.Select(issue => issue.Message)));
            var error = await Assert.ThrowsExactlyAsync<PackValidationException>(() => service.CreateProjectAsync(PortableCommand(selection), default));
            Assert.AreEqual(expected, error.Code);
            Assert.IsEmpty(await store.ListAllAsync<PackProjectResource>(PackAuthoringKinds.PackProject, default));
        }, expectNoArtifact: true);
    }

    [TestMethod]
    public async Task PortableRoleDoesNotChangeWhenTheExternalModelIsRenamed()
    {
        var resources = new[] { CatalogStub.Agent };
        var preview = await new PackCompositionService(null!, null!, null!, new CatalogStub(), TimeProvider.System)
            .PreviewAsync(new(resources) { PortableProfile = true }, default);
        var renamed = await new PackCompositionService(null!, null!, null!, new CatalogStub("renamed-model"), TimeProvider.System)
            .PreviewAsync(new(resources) { PortableProfile = true }, default);
        Assert.IsTrue(preview.CanCreate);
        Assert.IsTrue(renamed.CanCreate);
        Assert.AreEqual(preview.Bindings.Single().Name, renamed.Bindings.Single().Name);
        Assert.AreNotEqual(preview.Bindings.Single().WorkspaceResource, renamed.Bindings.Single().WorkspaceResource);
    }

    private static CreatePackProjectFromWorkspaceCommand PortableCommand(IReadOnlyList<PackCompositionResourceKey> selection) => new()
    {
        Publisher = "local",
        Name = "workspace-assistant",
        Version = "0.1.0",
        Resources = selection,
        PortableProfile = true
    };

    private static async Task RunPortableFixtureAsync(CatalogStub catalog,
        Func<PackCompositionService, PackAuthoringService, IResourceStore, Task> test, bool expectNoArtifact = false)
    {
        var directory = Path.Combine(Path.GetTempPath(), "agentstration-portable-pack-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var artifactDirectory = Path.Combine(directory, "artifacts");
        try
        {
            var request = new CurrentRequestContext();
            var caller = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), CatalogStub.WorkspaceId);
            await using var provider = new ServiceCollection()
                .AddSingleton(TimeProvider.System)
                .AddSingleton<ICurrentRequestContext>(request)
                .AddSqliteControlPlane($"Data Source={Path.Combine(directory, "management.db")};Pooling=False")
                .BuildServiceProvider();
            var store = provider.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(default);
            var identity = provider.GetRequiredService<IIdentityStore>();
            var now = DateTimeOffset.UnixEpoch;
            await identity.AddTenantAsync(new(caller.TenantId, "tenant", "Tenant", TenantStatus.Active, now), default);
            await identity.AddWorkspaceAsync(new(caller.WorkspaceId, caller.TenantId, "fixture", "Fixture", WorkspaceStatus.Active, now), default);
            using var scope = request.Push(caller);
            var artifacts = new FileSystemPackArtifactStore(artifactDirectory);
            var reader = new ZipPackArchiveReader();
            await test(new(store, artifacts, reader, catalog, TimeProvider.System), new(store, artifacts, reader, null!, TimeProvider.System), store);
            if (expectNoArtifact && Directory.Exists(artifactDirectory))
                Assert.IsEmpty(Directory.EnumerateFiles(artifactDirectory, "*", SearchOption.AllDirectories));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class CatalogStub : IPackWorkspaceResourceCatalog
    {
        public static readonly PackCompositionResourceKey Entry = new(EntryResourceKinds.Entry, "main-entry");
        public static readonly PackCompositionResourceKey Flow = new(FlowResourceKinds.Flow, "main-flow");
        public static readonly PackCompositionResourceKey Agent = new(AgentResourceKinds.Agent, "concierge");
        public static readonly Guid WorkspaceId = Guid.Parse("04df5a56-16ce-47b6-870b-58f8bf621529");
        public static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(WorkspaceId);
        private readonly PackCompositionResourceKey model;
        private readonly string? scenario;
        private readonly IReadOnlyDictionary<ResourceAddress, PackCompositionResourceSnapshot> values;

        public CatalogStub(string? scenario = null)
        {
            this.scenario = scenario;
            model = new(ModelResourceKinds.ModelProfile, scenario == "renamed-model" ? "summarizer" : "reasoning");
            var entry = Snapshot(Entry, "Main Entry", [Include(Flow, "flow")]);
            if (scenario == "other-workspace")
                entry = entry with { Resource = entry.Resource with { Owner = ResourceScopeRef.Workspace(Guid.NewGuid()) } };
            values = new Dictionary<ResourceAddress, PackCompositionResourceSnapshot>
            {
                [Entry.Address] = entry,
                [Flow.Address] = Snapshot(Flow, "Main Flow", [Include(Agent, "agent")]),
                [Agent.Address] = Snapshot(Agent, "Concierge", [new() { Target = model, Relationship = "modelProfile", Mode = PackCompositionDependencyMode.Binding, BindingTargetKind = PackBindingTargetKind.ModelProfile }]),
                [model.Address] = new(new() { Resource = model, DisplayName = "Reasoning", Owner = ResourceScopeRef.Instance, Availability = PackCompositionAvailability.BindingOnly }, [])
            };
        }

        public ResourceScopeRef? WorkspaceScope => scenario == "no-workspace" ? null : Scope;

        public Task<IReadOnlyList<PackCompositionCatalogItem>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PackCompositionCatalogItem>>(values.Values.Select(value => value.Resource).ToArray());

        public Task<PackCompositionResourceSnapshot?> GetAsync(PackCompositionResourceKey resource, CancellationToken cancellationToken) =>
            Task.FromResult(values.GetValueOrDefault(resource.Address));

        public Task<JsonElement> ExportAsync(PackCompositionResourceKey resource, IReadOnlyDictionary<PackCompositionResourceKey, string> bindings, CancellationToken cancellationToken)
        {
            object manifest = resource.Kind switch
            {
                AgentResourceKinds.Agent => new { apiVersion = ResourceApiVersions.CoreV1, kind = AgentResourceKinds.Agent, metadata = new { name = resource.Name }, uid = Guid.NewGuid(), scopeRef = Scope.Value, status = "Running", definition = AgentDefinition(bindings[model]) },
                _ => new { apiVersion = ResourceApiVersions.CoreV1, kind = resource.Kind, metadata = new { name = resource.Name }, definition = new { } }
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(manifest));
        }

        private JsonObject AgentDefinition(string binding)
        {
            var definition = new JsonObject
            {
                ["modelProfile"] = new JsonObject { ["binding"] = binding },
                ["inputSchema"] = JsonNode.Parse("""{"type":"object","properties":{"uid":{"type":"string"}}}""")
            };
            if (scenario == "target-uid") definition["targetUid"] = Guid.NewGuid();
            if (scenario == "literal-credential") definition["apiKey"] = "fixture-credential";
            return definition;
        }

        private static PackCompositionResourceSnapshot Snapshot(PackCompositionResourceKey key, string displayName, IReadOnlyList<PackCompositionDependency> dependencies) =>
            new(new() { Resource = key, DisplayName = displayName, DependencyCount = dependencies.Count, Owner = Scope }, dependencies);
        private static PackCompositionDependency Include(PackCompositionResourceKey target, string relationship) => new() { Target = target, Relationship = relationship };
    }
}
