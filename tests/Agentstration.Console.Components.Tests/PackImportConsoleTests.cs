using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Agentstration.Packs.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
[DoNotParallelize]
public sealed class PackImportConsoleTests
{
    [TestMethod]
    [DataRow("en-US", "Review Pack", "The request could not be completed.", "already imported")]
    [DataRow("fr-FR", "Vérifier le Pack", "La demande n’a pas pu aboutir.", "déjà importée")]
    public async Task ReviewRetryAndReplayUseTheReviewedArchiveAndLocalizedStatus(string culture, string reviewLabel, string retry, string duplicate)
    {
        var original = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            using var handler = new ImportHandler();
            using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
            using var context = Context(http, authorized: true);
            var page = context.Render<PackImport>();
            var review = page.WaitForElement("[data-testid=pack-import-review]");
            Assert.AreEqual(reviewLabel, review.TextContent.Trim());
            Assert.IsTrue(review.HasAttribute("disabled"));
            page.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromBinary([1, 2, 3], "review.pack.zip", contentType: "application/zip"));
            Assert.AreEqual(0, handler.Previews);

            await page.Find("[data-testid=pack-import-review]").ClickAsync(new());
            StringAssert.Contains(page.Find("[role=alert]").TextContent, retry);
            Assert.IsEmpty(page.FindAll("[data-testid=pack-import-confirm]"));
            await page.Find("[data-testid=pack-import-review]").ClickAsync(new());
            StringAssert.Contains(page.Markup, "fixture");
            StringAssert.Contains(page.Markup, "review.pack.zip");
            StringAssert.Contains(page.Markup, "fr-FR");
            Assert.AreEqual(0, handler.Imports);

            await page.Find("[data-testid=pack-import-confirm]").ClickAsync(new());
            StringAssert.Contains(page.FindAll("[role=status]").Last().TextContent, duplicate);
            Assert.IsTrue(page.Find("[data-testid=pack-import-confirm]").HasAttribute("disabled"));
            Assert.AreEqual(1, handler.Imports);
            Assert.AreEqual(ImportHandler.Proof.Archive.ArchiveDigest, handler.SubmittedDigest);
        }
        finally { CultureInfo.CurrentUICulture = original; }
    }

    [TestMethod]
    public void MissingInstanceAccessHidesTheReviewAndFileControls()
    {
        using var handler = new ImportHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        using var context = Context(http, authorized: false);
        var page = context.Render<PackImport>();
        page.WaitForElement("[role=alert]");
        Assert.IsEmpty(page.FindAll("[data-testid=pack-import-review]"));
        Assert.AreEqual(0, handler.Previews);
        Assert.AreEqual(0, handler.Imports);
    }

    private static BunitContext Context(HttpClient http, bool authorized)
    {
        var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IPacksClient>(new PacksApiClient(http));
        context.Services.AddSingleton<IConsoleContextProvider>(new ContextProvider(authorized));
        context.Services.AddSingleton<ConsoleContextState>();
        return context;
    }

    private sealed class ContextProvider(bool authorized) : IConsoleContextProvider
    {
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(new ConsoleContextSnapshot(
            Guid.NewGuid(), "Reviewer", "/instance", ConsoleContextKind.Instance, Guid.Empty, "tenant", "Tenant",
            Guid.Empty, "workspace", "Workspace", new HashSet<string>(), [],
            authorized ? [new(ResourceScopeRef.Instance.Value, ConsoleContextKind.Instance, null, null, null, null, null, "Instance")] : []));
    }

    private sealed class ImportHandler : HttpMessageHandler
    {
        internal static readonly PackImportProof Proof = new(new(new("fixture", "sample"), "1.1.0", "sha256:" + new string('a', 64)));
        internal int Previews { get; private set; }
        internal int Imports { get; private set; }
        internal string? SubmittedDigest { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, await request.Content!.ReadAsByteArrayAsync(cancellationToken));
            if (request.RequestUri!.AbsolutePath == "/api/pack-imports/preview")
            {
                if (++Previews == 1) return new(HttpStatusCode.ServiceUnavailable);
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new PackImportPreview(
                    new() { Publisher = "fixture", Name = "sample", Version = "1.1.0" }, Proof, "review.pack.zip",
                    [new(new(new("fixture.sample"), "onboarding", "2.0.0", "fr-FR"), new("profile.yaml", "profile-digest"), [])], PackImportValidation.Ready))
                };
            }
            Assert.AreEqual("/api/pack-imports", request.RequestUri.AbsolutePath);
            Imports++;
            SubmittedDigest = request.Headers.GetValues("X-Pack-Archive-Digest").Single();
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new PackImportResult(Proof, "review.pack.zip", DateTimeOffset.UnixEpoch, true)) };
        }
    }
}
