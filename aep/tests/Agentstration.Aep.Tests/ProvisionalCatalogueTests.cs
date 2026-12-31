using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Aep.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Aep.Tests;

[TestClass]
public sealed class ProvisionalCatalogueTests
{
    [TestMethod]
    [DataRow("cancelled")]
    [DataRow("expired")]
    [DataRow("authority restarted")]
    [DataRow("extension restarted")]
    [DataRow("approved")]
    public async Task PairingGrantReadsOnlyTheCatalogueUntilAnExactApprovedTransition(string disposition)
    {
        var state = Directory.CreateTempSubdirectory("aep-provisional-");
        try
        {
            var clock = new FixtureTimeProvider();
            var authority = new CatalogueAuthority(clock.GetUtcNow());
            var statePath = Path.Combine(state.FullName, "pairing.json");
            await using var extension = Extension(statePath, authority, clock);
            using var http = extension.CreateClient();
            using var form = new FormUrlEncodedContent([new("code", "123456789")]);
            using var paired = await http.PostAsync(AepEnrollmentProtocol.PairingPath, form);
            paired.EnsureSuccessStatusCode();
            Assert.Contains("AEP catalogue available", await paired.Content.ReadAsStringAsync());
            var catalogues = new AepClient(http, new StaticAepAccessTokenProvider(authority.Grant.ReadToken));
            Assert.AreEqual("released", (await catalogues.GetDeclarativeCataloguesAsync())!.Catalogues.Single().Namespace);
            Assert.AreEqual(HttpStatusCode.Unauthorized, await GetStatusAsync(http, AepProtocol.HealthPath, authority.Grant.ReadToken));

            using (var document = JsonDocument.Parse(await File.ReadAllTextAsync(statePath)))
                Assert.AreEqual("unpaired", document.RootElement.GetProperty("Status").GetString());

            switch (disposition)
            {
                case "cancelled":
                case "authority restarted":
                    authority.Status = new(false, false);
                    break;
                case "expired":
                    clock.Now = authority.Grant.ExpiresAt;
                    break;
                case "extension restarted":
                    await using (var restarted = Extension(statePath, authority, clock))
                    using (var restartedHttp = restarted.CreateClient())
                        Assert.AreEqual(HttpStatusCode.Unauthorized, await GetStatusAsync(restartedHttp,
                            AepDeclarativeCatalogueProtocol.Path, authority.Grant.ReadToken));
                    return;
                case "approved":
                    var permanent = AepStaticBearerCredentials.Generate(authority.Grant.ClientId);
                    var activation = new AepProvisionalCatalogueActivation(authority.Grant.StageId, authority.InstanceId,
                        permanent.ClientId, authority.Grant.ActivationProof, permanent.AccessToken);
                    using (var withheld = await http.PostAsJsonAsync(AepEnrollmentProtocol.CatalogueActivationPath, activation, AepProtocol.JsonOptions))
                        Assert.AreEqual(HttpStatusCode.Unauthorized, withheld.StatusCode);
                    authority.Status = new(true, true);
                    using (var accepted = await http.PostAsJsonAsync(AepEnrollmentProtocol.CatalogueActivationPath, activation, AepProtocol.JsonOptions))
                        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
                    Assert.AreEqual(HttpStatusCode.OK, await GetStatusAsync(http, AepProtocol.HealthPath, permanent.AccessToken));
                    break;
            }
            Assert.AreEqual(HttpStatusCode.Unauthorized, await GetStatusAsync(http,
                AepDeclarativeCatalogueProtocol.Path, authority.Grant.ReadToken));
        }
        finally { state.Delete(recursive: true); }
    }

    private static async Task<HttpStatusCode> GetStatusAsync(HttpClient client, string path, string credential)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static WebApplicationFactory<global::Program> Extension(string statePath, CatalogueAuthority authority, TimeProvider time)
    {
        var values = new Dictionary<string, string?>
        {
            ["Aep:EnrollmentMode"] = "PairingCode",
            ["Aep:PairingCode:AuthorityUrl"] = "https://authority.example/",
            ["Aep:PairingCode:PublicEndpoint"] = "https://extension.example/",
            ["Aep:PairingCode:StateFile"] = statePath
        };
        return new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(values));
            builder.ConfigureServices((context, services) =>
            {
                services.AddSingleton(time);
                services.AddAepEnrollmentAuthentication(context.Configuration);
                services.AddDeclarativeCatalogue(new AepDeclarativeCataloguePublication("released", "1.0.0"));
                services.AddHttpClient("aep-enrollment-authority").ConfigurePrimaryHttpMessageHandler(() => authority);
                services.AddHttpClient("aep-catalogue-enrollment-authority").ConfigurePrimaryHttpMessageHandler(() => authority);
            });
        });
    }

    private sealed class FixtureTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CatalogueAuthority(DateTimeOffset now) : HttpMessageHandler
    {
        private const string ClientId = "agentstration:catalogue-fixture";
        public AepProvisionalCatalogueGrant Grant { get; } = new(Guid.NewGuid(), ClientId,
            AepStaticBearerCredentials.Generate(ClientId).AccessToken,
            AepStaticBearerCredentials.Generate(ClientId).AccessToken,
            AepStaticBearerCredentials.Generate(ClientId).AccessToken, now.AddMinutes(10));
        public Guid InstanceId { get; private set; }
        public AepProvisionalCatalogueLeaseStatus Status { get; set; } = new(true, false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case AepEnrollmentProtocol.AnnouncementPath:
                    var announcement = (await request.Content!.ReadFromJsonAsync<AepEnrollmentAnnouncement>(AepProtocol.JsonOptions, cancellationToken))!;
                    Assert.IsTrue(announcement.SupportsProvisionalCatalogue);
                    return Json(new AepEnrollmentAnnouncementResponse(announcement.InstanceId, "pending"));
                case AepEnrollmentProtocol.ClaimPath:
                    return Json(new { error = new AepEnrollmentError(AepEnrollmentProtocol.CatalogueClaimRequiredCode, "Catalogue staging selected.") }, HttpStatusCode.Conflict);
                case AepEnrollmentProtocol.CatalogueClaimPath:
                    var claim = (await request.Content!.ReadFromJsonAsync<AepEnrollmentClaim>(AepProtocol.JsonOptions, cancellationToken))!;
                    InstanceId = claim.InstanceId;
                    return Json(Grant);
                case AepEnrollmentProtocol.CatalogueReadyPath:
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case AepEnrollmentProtocol.CatalogueLeasePath:
                    var proof = (await request.Content!.ReadFromJsonAsync<AepProvisionalCatalogueLease>(AepProtocol.JsonOptions, cancellationToken))!;
                    return Json(proof.StageId == Grant.StageId && proof.InstanceId == InstanceId && proof.LeaseProof == Grant.LeaseProof
                        ? Status : new(false, false));
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static HttpResponseMessage Json<T>(T payload, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        {
            Content = JsonContent.Create(payload, options: AepProtocol.JsonOptions)
        };
    }
}
