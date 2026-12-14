using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class SecurityApiTests
{
    [TestMethod]
    public async Task WorkspaceBootstrapStoresOneAgentCatalogTokenInTheVault()
    {
        await using var factory = Factory("Local", fullHost: true).WithWebHostBuilder(builder =>
            builder.UseSetting(SecretBootstrapResourceHandler.TrustedPatOriginKey, "http://localhost"));
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "bootstrap-pat-owner");
        var console = await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(console);
        var scope = ResourceScopeRef.Workspace(console.Context.WorkspaceId);
        await using var services = factory.Services.CreateAsyncScope();
        using var current = services.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().Push(console.Context);
        var secrets = services.ServiceProvider.GetRequiredService<SecretManagementService>();
        var tokens = services.ServiceProvider.GetRequiredService<IPersonalAccessTokenStore>();
        _ = await secrets.CreateVaultAsync(new VaultResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Vault,
            ScopeRef = scope,
            Metadata = new() { Name = "bootstrap-agents-vault" },
            Definition = new() { DisplayName = "Bootstrap agent catalog", ProviderType = "local" }
        }, default);
        var plan = new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Secret,
            Metadata = new() { Name = "bootstrap-agents-pat" },
            Definition = JsonSerializer.SerializeToElement(new
            {
                displayName = "Agent catalog token",
                key = "agent-catalog-token",
                vault = new { name = "bootstrap-agents-vault" },
                valueFrom = new { personalAccessToken = new { expiresInDays = 30 } }
            })
        };
        var operation = new BootstrapResourceOperationContext("agent-catalog", "", BootstrapProfileScope.Workspace,
            new(console.Context.TenantId, console.Context.WorkspaceId))
        { ActorPrincipalId = console.Context.PrincipalId };
        var handler = services.ServiceProvider.GetServices<IBootstrapResourceHandler>().OfType<SecretBootstrapResourceHandler>().Single();
        Assert.AreEqual(BootstrapResourceDisposition.Create, (await handler.PlanAsync(plan, operation, new(), default)).Disposition);
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await handler.ApplyAsync(plan, operation, default));
        Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await handler.ApplyAsync(plan, operation, default));
        var credentials = await tokens.ListAsync(console.Context.PrincipalId, default);
        Assert.HasCount(1, credentials);
        var provisioned = credentials.Single();
        Assert.IsTrue(provisioned.BootstrapManaged);
        CollectionAssert.AreEqual(new[] { "agents/list" }, provisioned.Permissions.ToArray());
        var accountPage = await owner.GetStringAsync("/account/pat");
        Assert.Contains("pat-revoke", accountPage, StringComparison.Ordinal);
        Assert.DoesNotContain("pat-rotate", accountPage, StringComparison.Ordinal);

        using var rotate = await owner.PostAsync($"/api/identity/pat/{provisioned.Id:D}/rotate", null);
        Assert.AreEqual(HttpStatusCode.Conflict, rotate.StatusCode);
        Assert.Contains("bootstrap_pat_rotation_requires_bootstrap", await rotate.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await handler.ApplyAsync(plan, operation, default));

        var reference = new SecretReference(new(ResourceNamespace.Default, SecretResourceKinds.Secret, "bootstrap-agents-pat"), scope);
        var consumer = new SecretResolutionContext(scope, new(ResourceNamespace.Default, "ConnectedService", "agent-catalog"));
        await Assert.ThrowsExactlyAsync<SecretAccessDeniedException>(() =>
            secrets.ResolveAsync(reference, consumer with { DestinationOrigin = "http://localhost:5000" }));
        _ = await secrets.CreateSecretAsync(new SecretResource
        {
            ApiVersion = plan.ApiVersion,
            Kind = plan.Kind,
            ScopeRef = scope,
            Metadata = new() { Name = "alias-for-agent-catalog" },
            Definition = new() { DisplayName = "Alias", Key = "agent-catalog-token", Vault = new ResourceReference("bootstrap-agents-vault") }
        }, default);
        var alias = new SecretReference(new(ResourceNamespace.Default, SecretResourceKinds.Secret, "alias-for-agent-catalog"), scope);
        await Assert.ThrowsExactlyAsync<SecretAccessDeniedException>(() =>
            secrets.ResolveAsync(alias, consumer with { DestinationOrigin = "https://localhost" }));
        using var secret = await secrets.ResolveAsync(reference, consumer with { DestinationOrigin = "http://localhost" });
        Assert.IsNotNull(secret);
        using var serviceClient = UnredirectedClient(factory);
        serviceClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Encoding.UTF8.GetString(secret.Value.AccessValue().Span));
        using var allowed = await serviceClient.GetAsync("/api/agents");
        Assert.AreEqual(HttpStatusCode.OK, allowed.StatusCode);
        using var denied = await serviceClient.GetAsync("/api/modelproviders");
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [TestMethod]
    [DataRow("http://api.example.test:8080/a", null)]
    [DataRow("https://api.example.test:8443/a", "https://api.example.test:8443")]
    [DataRow("http://localhost:8080/a", "http://localhost:8080")]
    [DataRow("http://127.0.0.1:8080/a", "http://127.0.0.1:8080")]
    [DataRow("https://name@api.example.test/a", null)]
    public void BootstrapSecretOriginRequiresTlsAwayFromLoopback(string destination, string? expected)
    {
        Assert.AreEqual(expected, OriginBoundSecret.Origin(destination));
    }

    [TestMethod]
    public async Task BootstrapVaultWriteFailureDoesNotIssueAnActiveToken()
    {
        await using var factory = Factory("Local");
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "bootstrap-pat-failure");
        var context = await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(context);
        using var current = factory.Services.GetRequiredService<IRequestContextScopeFactory>().Push(context.Context);
        var issuer = factory.Services.GetRequiredService<PersonalAccessTokenService>();
        var tokenStore = factory.Services.GetRequiredService<IPersonalAccessTokenStore>();
        var secretId = Guid.NewGuid();
        var material = new byte[32];
        var request = new CreatePersonalAccessToken("Retryable bootstrap token", context.Context.WorkspaceId,
            ["agents/list"], DateTimeOffset.UtcNow.AddDays(1));
        await Assert.ThrowsExactlyAsync<IOException>(() => issuer.EnsureProvisionedForSecretAsync(request, secretId, material,
            (_, _) => throw new IOException("Simulated vault write failure"), default));
        Assert.IsNull(await tokenStore.GetCredentialAsync(secretId, default));
        await issuer.EnsureProvisionedForSecretAsync(request, secretId, material, async (_, token) =>
            Assert.IsNull(await tokenStore.GetCredentialAsync(secretId, token)), default);
        Assert.IsNotNull(await tokenStore.GetCredentialAsync(secretId, default));
    }
}
