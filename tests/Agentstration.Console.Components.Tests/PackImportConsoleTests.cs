using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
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

    [TestMethod]
    public async Task AvailableVersionOpensTheExactImportedProfileInTheSharedBootstrapPreview()
    {
        using var culture = new TestCultureScope("en-US");
        using var handler = new AvailableHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        using var context = Context(http, authorized: true, workspace: true);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/packs/available?publisher=fixture&packName=sample");
        var available = context.Render<PackAvailableVersions>();
        var row = available.Find("[data-testid=pack-available-version]");
        Assert.Contains("1.0.0", row.TextContent);
        Assert.Contains("1.1.0", row.TextContent);
        Assert.Contains("Newer version available", row.TextContent);
        Assert.Contains("fr-FR", row.TextContent);
        navigation.NavigateTo(row.QuerySelector("[data-testid=configure-pack-profile]")!.GetAttribute("href")!);

        var wizard = context.Render<BootstrapProfiles>();
        wizard.WaitForElement("[data-target-profile='onboarding']");
        await wizard.InvokeAsync(() => wizard.Find("[data-target-profile='onboarding']")
            .ChangeAsync(new() { Value = AvailableHandler.Workspace.ToString("D") }));
        await wizard.InvokeAsync(() => wizard.FindAll("button").Single(button => button.TextContent == "Preview application").ClickAsync(new()));

        var selection = handler.Preview?.Composition?.Profiles.Single();
        Assert.AreEqual(AvailableHandler.CatalogueUid, selection?.Pack?.Imported?.CatalogueUid);
        Assert.AreEqual(AvailableHandler.Version.Archive, selection?.Pack?.Selection.Archive);
        Assert.AreEqual(AvailableHandler.Profile.Identity, selection?.Pack?.Selection.Identity);
        Assert.AreEqual(AvailableHandler.Profile.Path, selection?.Pack?.Selection.Path);
        Assert.AreEqual(AvailableHandler.Profile.Digest, selection?.Digest);
        Assert.AreEqual(AvailableHandler.Workspace, handler.Preview?.Target?.WorkspaceId);
        Assert.IsNotNull(handler.Preview?.DeclarativePlanOptions);
        Assert.IsEmpty(wizard.FindAll("button").Where(button => button.TextContent == "Apply preview"));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task WorkspaceApprovalSubmitsOnlyThePreviewFingerprintAndBindsOnlyAMatchingReceipt(bool planned, bool validReceipt)
    {
        using var culture = new TestCultureScope("en-US");
        using var handler = new AvailableHandler { ReturnAuthoritativePlan = true, ValidWorkspaceReceipt = validReceipt };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        using var context = Context(http, authorized: true, workspace: true);
        var available = context.Render<PackAvailableVersions>();
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(available.Find("[data-testid=configure-pack-profile]")
            .GetAttribute("href")!);
        var wizard = context.Render<BootstrapProfiles>();
        wizard.WaitForElement("[data-target-profile='onboarding']");
        if (planned)
        {
            await wizard.Find("[data-testid=bootstrap-workspace-destination-open]").ClickAsync(new());
            await wizard.Find("[data-testid=bootstrap-workspace-destination-tenant]").ChangeAsync(new() { Value = AvailableHandler.Tenant.ToString("D") });
            wizard.Find("[data-testid=bootstrap-workspace-destination-name]").Input("future");
            wizard.Find("[data-testid=bootstrap-workspace-destination-display-name]").Input("Future Workspace");
            await wizard.Find("[data-testid=bootstrap-workspace-destination-check]").ClickAsync(new());
            wizard.WaitForElement("[data-testid=bootstrap-workspace-destination-summary]");
        }
        else
            await wizard.InvokeAsync(() => wizard.Find("[data-target-profile='onboarding']")
                .ChangeAsync(new() { Value = AvailableHandler.Workspace.ToString("D") }));

        await wizard.InvokeAsync(() => wizard.FindAll("button").Single(button => button.TextContent == "Preview application").ClickAsync(new()));
        var button = wizard.WaitForElement("[data-testid=bootstrap-workspace-approval-open]");
        var label = planned ? "Create Workspace and apply" : "Apply to Workspace";
        Assert.AreEqual(label, button.TextContent.Trim());
        Assert.IsNull(handler.Admission);
        await button.ClickAsync(new());
        Assert.Contains(handler.Fingerprint, wizard.Find("dialog").TextContent);
        Assert.IsNull(handler.Admission);
        await wizard.Find("dialog button.button-secondary").ClickAsync(new());
        await wizard.Find("[data-testid=bootstrap-workspace-approval-open]").ClickAsync(new());
        await wizard.Find("dialog button.button-primary").ClickAsync(new());

        Assert.IsNotNull(handler.Admission);
        Assert.IsNotNull(handler.Admission.RequestId);
        Assert.IsTrue(string.Equals(handler.Fingerprint, handler.Admission.ExpectedDigest, StringComparison.Ordinal));
        Assert.AreEqual(BootstrapDeclarativeSelectionMode.Explicit, handler.Admission.DeclarativePlanOptions?.Mode);
        Assert.AreEqual(512, handler.Admission.DeclarativePlanOptions?.MaximumEffects);
        if (planned) Assert.AreEqual(AvailableHandler.Tenant, handler.Admission.DeclarativePlanOptions?.PlannedWorkspace?.TenantId);
        Assert.AreEqual(AvailableHandler.CatalogueUid, handler.Admission.Composition?.Profiles.Single().Pack?.Imported?.CatalogueUid);
        Assert.AreEqual(1, handler.Admissions);
        if (planned)
        {
            Assert.IsNull(handler.Admission.Target);
            Assert.AreEqual(validReceipt, wizard.FindAll("[data-workspace-id]").Count == 1);
            if (validReceipt) Assert.AreEqual(AvailableHandler.FutureWorkspace.ToString("D"), wizard.Find("[data-workspace-id]").GetAttribute("data-workspace-id"));
            else Assert.Contains("Pending Workspace creation", wizard.Markup);
        }
        else Assert.AreEqual(AvailableHandler.Workspace, handler.Admission.Target?.WorkspaceId);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void AgentCatalogueLinkKeepsTheExactArchiveAndReturnContext(bool archiveMatches)
    {
        using var culture = new TestCultureScope("en-US");
        using var handler = new AvailableHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        using var context = Context(http, authorized: true, workspace: true);
        var archive = AvailableHandler.Version.Archive;
        var owner = ResourceScopeRef.Workspace(AvailableHandler.Workspace);
        var returnUrl = ConsoleResourceUrls.Agent(archive.Identity.Namespace, "concierge", owner, owner) + "#definition/identity";
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(PackProfileNavigation.ForRetained(archive.Identity, archive.Version,
            archiveMatches ? archive.ArchiveDigest : "sha256:" + new string('f', 64), returnUrl));

        var available = context.Render<PackAvailableVersions>();
        Assert.HasCount(archiveMatches ? 1 : 0, available.FindAll("[data-testid=pack-available-version]"));
        Assert.AreEqual(returnUrl, available.Find("[data-testid=pack-catalogue-back]").GetAttribute("href"));
        Assert.Contains("version=" + archive.Version, handler.LastCatalogueRequest!);
    }

    [TestMethod]
    public void BuildProfilesPreserveTheExactWorkspaceAndBuildCoordinates()
    {
        using var handler = new AvailableHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        using var context = Context(http, authorized: true);
        var origin = new BootstrapPackBuildOrigin(ResourceScopeRef.Workspace(AvailableHandler.Workspace), Guid.NewGuid(), Guid.NewGuid());
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(PackProfileNavigation.ForBuild(origin, AvailableHandler.Version.Archive));
        var page = context.Render<PackAvailableVersions>(parameters => parameters.Add(value => value.ProjectId, origin.ProjectUid)
            .Add(value => value.BuildId, origin.BuildUid));

        var target = new Uri("https://example.test" + page.Find("[data-testid=configure-pack-profile]").GetAttribute("href"));
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(target.Query);
        var selected = PackProfileNavigation.Read(query["packProfile"].ToString());
        Assert.AreEqual(origin, selected?.Pack?.Build);
        Assert.IsNull(selected?.Pack?.Imported);
        Assert.AreEqual(AvailableHandler.Version.Archive, selected?.Pack?.Selection.Archive);
        Assert.Contains($"/pack-projects/{origin.ProjectUid:D}/builds/{origin.BuildUid:D}/profiles", handler.LastBuildRequest!);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, true)]
    public async Task AvailableVersionsRespectAccessAndApplyExactIdentityFilters(bool authorized, bool filter)
    {
        using var culture = new TestCultureScope("en-US");
        using var handler = new AvailableHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        using var context = Context(http, authorized);
        var page = context.Render<PackAvailableVersions>();
        if (filter)
        {
            var query = new CollectionQuery().WithFilter("publisher", new("fixture")).WithFilter("packName", new("absent"));
            await page.InvokeAsync(() => page.FindComponent<ResourceCollectionTemplate<PackAvailableVersion>>().Instance.QueryChanged.InvokeAsync(query));
            Assert.AreEqual("/api/pack-imports/catalogue?limit=20&publisher=fixture&name=absent", handler.LastCatalogueRequest);
            Assert.AreEqual("No matching results", page.Find(".empty-state h2").TextContent);
        }
        else Assert.IsNull(handler.LastCatalogueRequest);
        Assert.IsEmpty(page.FindAll("[data-testid=configure-pack-profile]"));
    }

    private static BunitContext Context(HttpClient http, bool authorized, bool workspace = false)
    {
        var context = new BunitContext().WithCollectionPresentation();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IPacksClient>(new PacksApiClient(http));
        context.Services.AddSingleton<IBootstrapProfilesApiClient>(new BootstrapProfilesApiClient(http));
        context.Services.AddSingleton<IConsoleContextProvider>(new ContextProvider(authorized, workspace));
        context.Services.AddSingleton<ConsoleContextState>();
        return context;
    }

    private sealed class AvailableHandler : HttpMessageHandler
    {
        internal static readonly Guid CatalogueUid = Guid.Parse("ec8d5fa7-1295-45eb-997e-7dc5cbeee7e4");
        internal static readonly Guid Workspace = Guid.Parse("b7da994e-1238-4662-8615-31cb70e8c934");
        internal static readonly Guid Tenant = Guid.Parse("16026dd6-b305-4c79-9d6f-155f74f48713");
        internal static readonly PackAvailableProfile Profile = new(new(new("fixture.sample"), "onboarding", "2.0.0", "fr-FR"),
            "profile.yaml", new string('b', 64), 1);
        internal static readonly PackAvailableVersion Version = new(ImportHandler.Proof.Archive, [Profile], CatalogueUid, new("1.0.0", new string('c', 64)));
        private static readonly BootstrapProfileSummary Summary = new("onboarding", "Fixture onboarding", null, BootstrapProfileScope.Workspace,
            1, 1, Profile.Digest, [])
        { Version = Profile.Identity.Version };
        internal string? LastCatalogueRequest { get; private set; }
        internal string? LastBuildRequest { get; private set; }
        internal BootstrapProfilePreviewRequest? Preview { get; private set; }
        internal bool ReturnAuthoritativePlan { get; init; }
        internal bool ValidWorkspaceReceipt { get; init; }
        internal string Fingerprint { get; } = "sha256:" + new string('f', 64);
        internal ApplyBootstrapProfilesRequest? Admission { get; private set; }
        internal int Admissions { get; private set; }
        internal static readonly Guid FutureWorkspace = Guid.Parse("ccc28303-7d86-482f-9198-52b0fa11969c");
        private BootstrapDeclarativePlan? approved;
        private BootstrapApplicationResource? application;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/api/pack-imports/catalogue")
            {
                LastCatalogueRequest = uri.PathAndQuery;
                if (uri.Query.Contains("scopeRef=", StringComparison.Ordinal))
                    Assert.AreEqual(ResourceScopeRef.Workspace(Workspace).Value, request.Headers.GetValues("X-Agentstration-Context").Single());
                return Ok(new PackAvailableVersionPage(uri.Query.Contains("name=absent", StringComparison.Ordinal) ? [] : [Version], null));
            }
            if (uri.AbsolutePath.StartsWith("/api/pack-projects/", StringComparison.Ordinal))
            {
                LastBuildRequest = uri.PathAndQuery;
                Assert.AreEqual(ResourceScopeRef.Workspace(Workspace).Value, request.Headers.GetValues("X-Agentstration-Context").Single());
                return Ok(Version with { ImportCatalogueUid = null });
            }
            if (uri.AbsolutePath == "/api/bootstrap/profiles")
                return Ok(new BootstrapManagementView(new(null, false, [], []), [new(Tenant, "tenant", "Tenant")],
                    [new(Tenant, "tenant", "Tenant", Workspace, "workspace", "Workspace")], []));
            if (uri.AbsolutePath == "/api/bootstrap/pack-profile")
            {
                var selection = await request.Content!.ReadFromJsonAsync<BootstrapPinnedProfile>(cancellationToken);
                Assert.AreEqual(CatalogueUid, selection?.Pack?.Imported?.CatalogueUid);
                Assert.AreEqual(Version.Archive, selection?.Pack?.Selection.Archive);
                return Ok(Summary);
            }
            if (uri.AbsolutePath == "/api/bootstrap/workspace-destination/preview")
            {
                var destination = await request.Content!.ReadFromJsonAsync<BootstrapWorkspaceDestinationRequest>(cancellationToken);
                return Ok(new BootstrapWorkspaceDestination(Tenant, "Tenant", new("tenant", destination!.Name), destination.DisplayName, []));
            }
            if (uri.AbsolutePath == "/api/bootstrap/applications")
            {
                Admissions++;
                Admission = await request.Content!.ReadFromJsonAsync<ApplyBootstrapProfilesRequest>(cancellationToken);
                var plan = approved!;
                var id = Guid.NewGuid();
                var future = plan.Target.PlannedWorkspace;
                BootstrapApplicationTarget? created = future is null ? null : new(Tenant, FutureWorkspace);
                BootstrapDeclarativeStep[] steps = future is null ? []
                    : [new(plan.Actions.Single().Id, "create-key", BootstrapDeclarativeStepState.Committed, 1,
                        Receipt: new("create-key", null, null, created, WorkspaceName: ValidWorkspaceReceipt ? future.Name : "different"))];
                application = new()
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = BootstrapKinds.BootstrapApplication,
                    Metadata = new() { Name = id.ToString("N") },
                    ScopeRef = future is null ? ResourceScopeRef.Workspace(Workspace) : ResourceScopeRef.Tenant(Tenant),
                    Definition = new()
                    {
                        Status = BootstrapApplicationStatus.Succeeded,
                        Scope = BootstrapProfileScope.Workspace,
                        Digest = plan.Fingerprint,
                        Target = created ?? Admission?.Target,
                        DeclarativeExecution = new(id, plan, steps, CreatedWorkspace: created, ReservedWorkspaceUid: created?.WorkspaceId)
                    }
                };
                return Ok(application);
            }
            if (uri.AbsolutePath.StartsWith("/api/bootstrap/applications/", StringComparison.Ordinal)) return Ok(application);
            Assert.AreEqual("/api/bootstrap/profiles/preview", uri.AbsolutePath);
            Preview = await request.Content!.ReadFromJsonAsync<BootstrapProfilePreviewRequest>(cancellationToken);
            if (!ReturnAuthoritativePlan)
                return Ok(new BootstrapCompositionPreview([Summary], BootstrapProfileScope.Workspace, new(Tenant, Workspace), [],
                    new string('a', 64), []));

            var planned = Preview!.DeclarativePlanOptions?.PlannedWorkspace;
            var target = new BootstrapDeclarativePlanTarget(BootstrapProfileScope.Workspace,
                planned is null ? ResourceScopeRef.Workspace(Workspace) : null, planned);
            BootstrapDeclarativePlanAction[] actions = planned is null ? [] : [new("create", BootstrapDeclarativeActionKind.CreateWorkspace,
                null, ResourceScopeRef.Tenant(Tenant), null, null, null, [], ["target"])];
            approved = new("agentstration-bootstrap-application-plan-v1", Fingerprint, Guid.NewGuid(),
                BootstrapDeclarativeSelectionMode.Explicit, target, null, 2, [], actions, []);
            return Ok(new BootstrapCompositionPreview([Summary], BootstrapProfileScope.Workspace, Preview.Target, [], Fingerprint, [])
            { DeclarativePlan = approved });
        }

        private static HttpResponseMessage Ok<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }

    private sealed class ContextProvider(bool authorized, bool workspace) : IConsoleContextProvider
    {
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(new ConsoleContextSnapshot(
            Guid.NewGuid(), "Reviewer", workspace ? ResourceScopeRef.Workspace(AvailableHandler.Workspace).Value : "/instance",
            workspace ? ConsoleContextKind.Workspace : ConsoleContextKind.Instance, workspace ? AvailableHandler.Tenant : Guid.Empty, "tenant", "Tenant",
            workspace ? AvailableHandler.Workspace : Guid.Empty, "workspace", "Workspace", authorized ? new HashSet<string> { "resources/read" } : new HashSet<string>(), [],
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
