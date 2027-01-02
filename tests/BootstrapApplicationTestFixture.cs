using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Agentstration.Management.Tests;

internal static class BootstrapApplicationTestFixture
{
    internal static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Agentstration.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("The Agentstration repository root could not be located.");
    }

    internal static WebApplicationFactory<Program> LoadTestFactory(LoadTestGate? gate = null, string? catalogPath = null) =>
        new BootstrapApiOnlyWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Agentstration:Authentication:Mode", "Development");
            builder.UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "true");
            builder.UseSetting("Agentstration:Bootstrap:Path", catalogPath ?? Path.Combine(FindRepositoryRoot(), "deploy", "bootstrap", "profiles"));
            builder.UseSetting("Agentstration:Bootstrap:InitialBootstrapEnabled", "false");
            builder.ConfigureServices(services =>
            {
                if (gate is not null)
                {
                    foreach (var descriptor in services.Where(value => value.ServiceType == typeof(IBootstrapResourceHandler)
                                 && value.ImplementationType == typeof(ParameterBootstrapResourceHandler)).ToArray()) services.Remove(descriptor);
                    services.AddScoped<IBootstrapResourceHandler>(provider => new GatedBootstrapResourceHandler(
                        ActivatorUtilities.CreateInstance<ParameterBootstrapResourceHandler>(provider), gate));
                }
            });
        });

    internal static async Task<BootstrapApplicationResource> WaitForApplicationAsync(HttpClient client, string id)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var processed = 0;
        while (true)
        {
            var application = (await client.GetFromJsonAsync<BootstrapApplicationResource>($"/api/bootstrap/applications/{id}", timeout.Token))!;
            Assert.IsTrue(application.Definition.Resources.Count >= processed, "Persisted progress must never go backwards.");
            processed = application.Definition.Resources.Count;
            if (application.Definition.Status != BootstrapApplicationStatus.Running) return application;
            await Task.Delay(50, timeout.Token);
        }
    }

    internal static async Task<ScopedBootstrapApplication[]> HistoryAsync(HttpClient client, string profileId, string version, ResourceScopeRef scope) =>
        (await client.GetFromJsonAsync<ScopedBootstrapApplication[]>(
            $"/api/bootstrap/applied-profiles/{profileId}/versions/{version}/applications?scope={Uri.EscapeDataString(scope.Value)}"))!;

    internal sealed class LoadTestGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string ResourceName { get; init; } = "bootstrap-load-test-002";
        public bool Fail { get; init; }
        public bool FailPlanning { get; init; }
    }

    internal sealed class GatedBootstrapResourceHandler(IBootstrapResourceHandler inner, LoadTestGate gate) : IBootstrapResourceHandler
    {
        public IReadOnlyList<string> ExtensionReferencePaths => inner.ExtensionReferencePaths;
        public string Kind => inner.Kind;
        public BootstrapProfileScope Scope => inner.Scope;
        public bool SupportsProfileScope(BootstrapProfileScope profileScope) => inner.SupportsProfileScope(profileScope);
        public Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation,
            BootstrapPlanningContext planning, CancellationToken cancellationToken)
        {
            if (gate.FailPlanning) throw new InvalidOperationException("synthetic-sensitive-content");
            return inner.PlanAsync(resource, operation, planning, cancellationToken);
        }
        public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation,
            CancellationToken cancellationToken)
        {
            if (resource.Metadata.Name == gate.ResourceName)
            {
                gate.Entered.TrySetResult();
                await gate.Release.Task.WaitAsync(cancellationToken);
                if (gate.Fail) throw new InvalidOperationException("Synthetic load-test failure.");
            }
            return await inner.ApplyAsync(resource, operation, cancellationToken);
        }
    }

    internal static WebApplicationFactory<Program> PlanFactory(PlanCatalog catalog, LoadTestGate? gate = null) =>
        LoadTestFactory(gate).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Agentstration:Bootstrap:Path", catalog.Path);
            builder.ConfigureServices(services => services.AddScoped<IBootstrapResourceHandler>(_ => new PlanProbeHandler(catalog)));
        });

    private sealed class PlanProbeHandler(PlanCatalog catalog) : IBootstrapResourceHandler
    {
        public string Kind => "PlanProbe";
        public BootstrapProfileScope Scope => BootstrapProfileScope.Workspace;
        public Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken cancellationToken) => Task.FromResult(new BootstrapResourcePlanResult(BootstrapResourceDisposition.Create));
        public Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation, CancellationToken cancellationToken)
        {
            Assert.IsTrue(operation.WaitForDependencies, "Manual plans must use the existing model dependency barrier.");
            catalog.Reference = resource.Definition.GetProperty("reference").Clone();
            return Task.FromResult(BootstrapResourceApplyResult.Created);
        }
    }

    internal static BootstrapProfileApplication[] FuturePlan() =>
    [
        new("workspace", Bindings: [new("workspace", "origin", new("plan-origin"), TargetProfile: "tenant")], PlannedTarget: new("plan-tenant", "plan-workspace")),
        new("tenant", PlannedTarget: new("plan-tenant")),
        new("instance")
    ];

    internal sealed class PlanCatalog : IDisposable
    {
        public JsonElement? Reference { get; set; }
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "agentstration-plan-" + Guid.NewGuid().ToString("N"));
        public async Task ProfileAsync(string name, string scope, string content, string bindings = "", string version = "1.0.0")
        {
            var directory = System.IO.Path.Combine(Path, name);
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(System.IO.Path.Combine(directory, "profile.yaml"), $"apiVersion: agentstration.io/v1\nkind: BootstrapProfile\nmetadata: {{ name: {name} }}\ndefinition:\n  displayName: {name}\n  version: {version}\n  targetScope: {scope}\n{bindings}");
            await File.WriteAllTextAsync(System.IO.Path.Combine(directory, "10.yaml"), content);
        }
        public async Task WriteAsync()
        {
            await ProfileAsync("instance", "instance", "apiVersion: agentstration.io/v1\nkind: Tenant\nmetadata: { name: plan-tenant }\ndefinition: { displayName: Plan Tenant }\n");
            await ProfileAsync("tenant", "tenant", "apiVersion: agentstration.io/v1\nkind: Workspace\nmetadata: { name: plan-workspace }\ndefinition: { displayName: Plan Workspace }\n---\napiVersion: agentstration.io/v1\nkind: Parameter\nmetadata: { name: plan-origin }\ndefinition: { displayName: Plan origin, valueType: integer, value: 42 }\n");
            var root = System.IO.Path.Combine(FindRepositoryRoot(), "deploy", "bootstrap", "profiles", "bootstrap-workspace-example");
            await ProfileAsync("workspace", "workspace", await File.ReadAllTextAsync(System.IO.Path.Combine(root, "10-flow.yaml")), "  bindings:\n    - { name: origin, targetKind: parameter, required: true }\n");
            var directory = System.IO.Path.Combine(Path, "workspace");
            File.Copy(System.IO.Path.Combine(root, "20-entry.yaml"), System.IO.Path.Combine(directory, "20-entry.yaml"));
            await File.WriteAllTextAsync(System.IO.Path.Combine(directory, "30-parameter.yaml"), "apiVersion: agentstration.io/v1\nkind: PlanProbe\nmetadata: { name: plan-consumer }\ndefinition:\n  reference: { binding: origin }\n");
        }
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
