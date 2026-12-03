using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Web.Components.State;
using Agentstration.Work;
using Agentstration.Work.Contracts;
using Agentstration.Workplace.Client;
using Agentstration.Workplace.Web.Components.Pages;
using Agentstration.Workplace.Web.Components.Planning;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Workplace.Web.Tests;

[TestClass]
public sealed class ProjectPlanningTests
{
    private static readonly Guid Workspace = Guid.Parse("01900000-0000-0000-0000-000000000001");
    private static readonly Guid ProjectId = Guid.Parse("01900000-0000-0000-0000-000000000002");
    private static readonly Guid PlanId = Guid.Parse("01900000-0000-0000-0000-000000000003");
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);

    [TestMethod]
    public void ReadOnlyProjectListHidesCreationAndClearsDataAfterWorkspaceDenial()
    {
        using var handler = new PlanningHandler { Access = new(true, false, false) };
        using var context = Context(handler);
        var page = context.Render<Projects>(parameters => parameters.Add(value => value.WorkspaceName, "personal"));
        page.WaitForAssertion(() => Assert.AreEqual(1, page.FindAll("[data-testid='workplace-project-row']").Count));
        Assert.IsFalse(page.FindAll("button").Any(button => button.TextContent.Contains("Create a project", StringComparison.Ordinal)));
        handler.Denied = true;
        page.Render(parameters => parameters.Add(value => value.WorkspaceName, "foreign"));
        page.WaitForAssertion(() => Assert.AreEqual(0, page.FindAll("[data-testid='workplace-project-row']").Count));
        Assert.IsFalse(page.Markup.Contains("Private project", StringComparison.Ordinal));
        Assert.IsTrue(page.Find("[role='alert']").TextContent.Contains("permission", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ProjectTabNavigationPreservesUnsavedOverviewAndDoesNotProbeConnectionsAutomatically()
    {
        using var handler = new PlanningHandler();
        using var context = Context(handler);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo($"w/personal/projects/{ProjectId}");
        var page = context.Render<ProjectDetails>(parameters => parameters.Add(value => value.WorkspaceName, "personal").Add(value => value.ProjectId, ProjectId));
        page.WaitForElement("#project-title").Change("Edited title");
        page.Find("#project-section-connections").Click();
        page.WaitForAssertion(() => Assert.AreEqual("true", page.Find("#project-section-connections").GetAttribute("aria-selected")));
        page.Find("#project-section-overview").Click();
        page.WaitForAssertion(() => Assert.AreEqual("Edited title", page.Find("#project-title").GetAttribute("value")));
        Assert.AreEqual(0, handler.ContextReads);
        page.Find("#project-section-connections").Click();
        page.FindAll("button").Single(button => button.TextContent == "Check connections").Click();
        page.WaitForAssertion(() => Assert.AreEqual("/api/workspaces/personal/projects/" + ProjectId + "/context", handler.LastPath));
        Assert.AreEqual(0, handler.Mutations.Count);
    }

    [TestMethod]
    public void CompositeCreationRetriesOriginalAssociationWithoutCreatingAnotherTreeOrPlan()
    {
        using var handler = new PlanningHandler { FailAssociationOnce = true };
        using var context = Context(handler);
        var page = context.Render<ProjectPlansPanel>(parameters => parameters.Add(value => value.WorkspaceName, "personal").Add(value => value.Project, Project()).Add(value => value.CanCreate, true).Add(value => value.CanExecute, true));
        page.WaitForAssertion(() => Assert.IsFalse(page.FindAll("button").Single(button => button.TextContent == "Create a plan").HasAttribute("disabled")));
        page.FindAll("button").Single(button => button.TextContent == "Create a plan").Click();
        page.Find("input[type=checkbox]").Change(true);
        page.Find("#plan-intent").Change("Review two steps");
        page.Find("#plan-task-title").Change("First");
        page.Find("#plan-instruction").Change("Do first");
        page.Find("#plan-composite-title").Change("Whole work");
        page.Find("#plan-second-title").Change("Second");
        page.Find("#plan-second-instruction").Change("Do second");
        page.Find("form").Submit();
        page.WaitForElement("[role=alert]");
        page.Find("form").Submit();
        page.WaitForAssertion(() => Assert.AreEqual(2, handler.Mutations.Count(item => item.Path.EndsWith($"/projects/{ProjectId}", StringComparison.Ordinal))));
        Assert.AreEqual(1, handler.Mutations.Count(item => item.Path.EndsWith("/tasks/tree", StringComparison.Ordinal)));
        Assert.AreEqual(1, handler.Mutations.Count(item => item.Path.EndsWith("/work-plans", StringComparison.Ordinal)));
        var requests = handler.Mutations.Where(item => item.Method == HttpMethod.Put).ToArray();
        Assert.AreEqual(requests[0].Body, requests[1].Body);
        var tree = JsonSerializer.Deserialize<CreateWorkTaskTreeRequest>(handler.Mutations[0].Body, Json);
        Assert.AreEqual(3, tree!.Tasks!.Count);
        Assert.AreEqual(2, tree.Tasks.Count(task => task!.ParentTaskId == tree.RootTaskId));
        var plan = JsonSerializer.Deserialize<CreateWorkPlanRequest>(handler.Mutations[1].Body, Json);
        Assert.AreEqual(1, plan!.Definition!.Dependencies!.Count);
    }

    [TestMethod]
    public void PlanValidationRetainsCommandIdentityAfterAmbiguousFailureAndNeverStartsExecution()
    {
        using var handler = new PlanningHandler { IncludePlan = true, FailValidationOnce = true };
        using var context = Context(handler);
        var page = context.Render<WorkPlanDetails>(parameters => parameters.Add(value => value.WorkspaceName, "personal").Add(value => value.ProjectId, ProjectId).Add(value => value.PlanId, PlanId));
        page.WaitForElement("[data-testid=workplace-plan-task]");
        page.FindAll("button").Single(button => button.TextContent == "Validate revision").Click();
        page.WaitForElement("[role=alert]");
        page.FindAll("button").Single(button => button.TextContent == "Retry the same request").Click();
        page.WaitForAssertion(() => Assert.AreEqual(2, handler.Mutations.Count));
        Assert.AreEqual(handler.Mutations[0].Body, handler.Mutations[1].Body);
        Assert.IsTrue(handler.Mutations.All(item => item.Path.EndsWith("/validate", StringComparison.Ordinal)));
        Assert.IsFalse(page.Markup.Contains("Record final outcome", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ProjectMembershipIsCheckedBeforeReadingAPlan()
    {
        using var handler = new PlanningHandler();
        using var context = Context(handler);
        var page = context.Render<WorkPlanDetails>(parameters => parameters.Add(value => value.WorkspaceName, "personal").Add(value => value.ProjectId, ProjectId).Add(value => value.PlanId, PlanId));
        page.WaitForElement("[role=alert]");
        Assert.AreEqual(0, handler.PlanReads);
        Assert.AreEqual(0, handler.Mutations.Count);
    }

    [TestMethod]
    public async Task PlanningClientKeepsProblemDetailsRedactedAndUsesWorkspaceQualifiedPaths()
    {
        using var handler = new PlanningHandler { Denied = true };
        using var http = new HttpClient(handler) { BaseAddress = new("http://localhost/") };
        var client = new WorkplaceApiClient(http);
        var failure = await Assert.ThrowsAsync<WorkplaceApiException>(() => client.GetProjectAsync("private space", ProjectId, default));
        Assert.AreEqual(HttpStatusCode.Forbidden, failure.StatusCode);
        Assert.AreEqual("access_denied", failure.Code);
        Assert.IsFalse(failure.Message.Contains("sensitive", StringComparison.Ordinal));
        Assert.AreEqual($"/api/workspaces/private%20space/projects/{ProjectId}", handler.LastPath);
    }

    [TestMethod]
    public void CodingDeliveryRequiresReviewAndExplicitConnectionsThenRetainsItsOriginalRequest()
    {
        var participant = new WorkParticipantId(Guid.NewGuid());
        var shared = new WorkSharingPlan(new(PlanId), new("Shared intent", [new(Guid.Empty)], []), [], [new(new(Guid.Empty), participant)])
        { Issue = new("fixture", "fixture/repository", "1", "plan:", "participant:") { ConnectionName = "issues" } };
        using var handler = new PlanningHandler { SharedWork = new(new(WorkSharingDomain.Plan, PlanId.ToString()), 3, JsonSerializer.SerializeToElement(shared, Json), new string('c', 64), participant, Now) };
        using var context = Context(handler);
        var reference = new WorkProjectResourceReference(ScopedResourceAddress.Create(ResourceScopeRef.Workspace(Workspace), ResourceNamespace.Default, "Tool", "fixture-tool"), Guid.NewGuid(), 1);
        var project = Project(true) with { Sharing = new(new(ProjectId), participant, "sharing", "fixture"),
            ConnectionRequirements = [new("issues", WorkProjectConnectionRules.Tracking, "1.0", ["read"]), new("forge", WorkProjectConnectionRules.Forge, "1.0", ["read"])],
            Bindings = [new("code", WorkProjectBindingPurpose.CodePublication, reference), new("sharing", WorkProjectBindingPurpose.Sharing, reference)] };
        var attemptId = Guid.NewGuid();
        var plan = Plan() with { Attempts = [new(attemptId, Guid.Empty, 1, new string('b', 64), 1, new string('a', 64), Guid.NewGuid(), "flowrun-fixture", new(new("fixture-flow")), [], WorkPlanAttemptStatus.Completed, false, Now, Now, null, [])] };
        var page = context.Render<PlanCodingPanel>(parameters => parameters.Add(value => value.WorkspaceName, "personal").Add(value => value.Project, project).Add(value => value.Plan, plan).Add(value => value.CanExecute, true));
        Assert.AreEqual(0, handler.Mutations.Count);
        page.FindAll("button").Single(button => button.TextContent == "Review shared plan").Click();
        page.WaitForElement("#delivery-attempt");
        Assert.AreEqual("", page.Find("#delivery-forge").GetAttribute("value") ?? "");
        Assert.AreEqual(0, handler.Mutations.Count(item => item.Path.EndsWith("/issues/acknowledge", StringComparison.Ordinal)));
        page.FindAll("input[type=checkbox]")[0].Change(true);
        page.Find("#delivery-attempt").Change(attemptId.ToString());
        page.Find("#delivery-forge").Change("forge"); page.Find("#delivery-code").Change("code"); page.Find("#delivery-sharing").Change("sharing");
        page.FindAll("input[type=checkbox]")[1].Change(true);
        page.Find("form").Submit(); page.WaitForElement("[role=alert]");
        page.Find("form").Submit();
        page.WaitForAssertion(() => Assert.AreEqual(2, handler.Mutations.Count(item => item.Path.EndsWith("/coding/deliveries/", StringComparison.Ordinal))));
        var requests = handler.Mutations.Where(item => item.Path.EndsWith("/coding/deliveries/", StringComparison.Ordinal)).ToArray();
        Assert.AreEqual(requests[0].Body, requests[1].Body);
        var request = JsonSerializer.Deserialize<Agentstration.Coding.Contracts.BeginCodingDeliveryRequest>(requests[0].Body, Json)!;
        Assert.AreEqual(attemptId, request.AttemptId); Assert.AreEqual(3, request.ExpectedSharedPlanVersion);
        Assert.AreEqual("issues", request.TrackingConnection); Assert.AreEqual("forge", request.ForgeConnection);
        Assert.AreEqual("code", request.CodePublicationConnection); Assert.AreEqual("sharing", request.SharingConnection);
    }

    [TestMethod]
    public async Task ExecutionOutputUsesTheExistingFlowRunsHttpRoute()
    {
        using var handler = new PlanningHandler { Denied = true };
        using var http = new HttpClient(handler) { BaseAddress = new("http://localhost/") };
        var client = new WorkplaceApiClient(http);
        await Assert.ThrowsAsync<WorkplaceApiException>(() => client.GetWorkFlowRunAsync("run-fixture", default));
        Assert.AreEqual("/api/flowRuns/run-fixture", handler.LastPath);
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static BunitContext Context(PlanningHandler handler)
    {
        var context = new BunitContext().WithCollectionPresentation();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IWorkplaceApiClient>(new WorkplaceApiClient(new HttpClient(handler) { BaseAddress = new("http://localhost/") }));
        context.Services.AddSingleton<WorkplaceContextState>();
        return context;
    }
    private static WorkProjectResponse Project(bool includePlan = false) => new(ProjectId, Workspace, "private-project", ResourceNamespace.Default, "Private project", "Notes", includePlan ? [PlanId] : [], [], 1, Now, Now);
    private static WorkPlanResponse Plan() => new(PlanId, Workspace, WorkPlanStatus.Draft, 1, 1, null, null, Now, Now,
        new(PlanId, 1, "A reviewed plan", [Guid.Empty], [], [new(Guid.Empty, new string('a', 64))], new string('b', 64), Now),
        [new(Guid.Empty, 1, WorkTaskOutcome.Pending, WorkPlanTaskReadiness.Blocked, ["plan_not_active"], [])]);
    private sealed class PlanningHandler : HttpMessageHandler
    {
        public WorkSharingRecord? SharedWork { get; set; }
        public WorkplaceWorkCapabilities Access { get; set; } = new(true, true, true);
        public bool Denied { get; set; }
        public bool IncludePlan { get; set; }
        public bool FailAssociationOnce { get; set; }
        public bool FailValidationOnce { get; set; }
        public int ContextReads { get; private set; }
        public int PlanReads { get; private set; }
        public string? LastPath { get; private set; }
        public List<(HttpMethod Method, string Path, string Body)> Mutations { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath; LastPath = path;
            if (Denied) return new(HttpStatusCode.Forbidden) { Content = JsonContent.Create(new { title = "access_denied", detail = "sensitive provider material" }) };
            if (request.Method != HttpMethod.Get)
            {
                var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(token);
                Mutations.Add((request.Method, path, body));
                if (path.EndsWith("/sharing/pull", StringComparison.Ordinal) && SharedWork is { } shared) return Ok(new WorkSharingStateResponse(ProjectId, 1, 1, "revision", new(new(ProjectId), []), [shared], Now));
                if (path.EndsWith("/coding/deliveries/", StringComparison.Ordinal)) return new(HttpStatusCode.ServiceUnavailable);
                if (request.Method == HttpMethod.Put && FailAssociationOnce) { FailAssociationOnce = false; return new(HttpStatusCode.ServiceUnavailable); }
                if (path.EndsWith("/validate", StringComparison.Ordinal) && FailValidationOnce) { FailValidationOnce = false; return new(HttpStatusCode.ServiceUnavailable); }
                if (path.EndsWith("/tasks/tree", StringComparison.Ordinal)) return Ok(new WorkTaskTreeResponse(Workspace, Guid.Empty, []));
                if (path.EndsWith("/work-plans", StringComparison.Ordinal) || path.EndsWith("/validate", StringComparison.Ordinal)) return Ok(Plan());
                return Ok(Project());
            }
            if (path.EndsWith("/work-capabilities", StringComparison.Ordinal)) return Ok(Access);
            if (path.EndsWith("/projects", StringComparison.Ordinal)) return Ok(new WorkProjectPageResponse([Project()], false, 0, 25));
            if (path.EndsWith($"/projects/{ProjectId}", StringComparison.Ordinal)) return Ok(Project(IncludePlan));
            if (path.EndsWith($"/work-plans/{PlanId}", StringComparison.Ordinal)) { PlanReads++; return Ok(Plan()); }
            if (path.EndsWith("/tree", StringComparison.Ordinal)) return Ok(new WorkTaskTreeResponse(Workspace, Guid.Empty, [new(Guid.Empty, WorkTaskKind.Atomic, null, "First task", "Read evidence", null, WorkItemStatus.Pending, 1, Now, Now)]));
            if (path.EndsWith("/context", StringComparison.Ordinal)) { ContextReads++; return Ok(new WorkProjectContextResponse(ProjectId, 1, [])); }
            return Ok(new WorkplaceWorkspaceResponse(Workspace, "personal", "Personal"));
        }
        private static HttpResponseMessage Ok<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
