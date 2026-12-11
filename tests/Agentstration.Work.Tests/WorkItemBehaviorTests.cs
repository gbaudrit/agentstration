using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Work;

namespace Agentstration.Work.Tests;

[TestClass]
public sealed class WorkItemBehaviorTests
{
    [TestMethod]
    [TestCategory("Unit")]
    public void WorkItemCreationValidatesRequiredData()
    {
        var item = CreatePending();

        Assert.AreEqual(WorkItemStatus.Pending, item.Status);
        Assert.AreEqual(1, item.Version);
        Assert.AreEqual("WorkItemSubmitted", item.History.Single().Type);
        Assert.AreEqual(OwnerPrincipalId, item.OwnerPrincipalId);
        Assert.Throws<WorkValidationException>(() => WorkItem.Create(WorkItemId.New(), WorkplaceId, OwnerPrincipalId, "", "instruction", Now));
        Assert.Throws<WorkValidationException>(() => WorkItem.Create(WorkItemId.New(), WorkplaceId, OwnerPrincipalId, "analysis", "", Now));
        Assert.Throws<WorkValidationException>(() => WorkItem.Create(new WorkItemId(Guid.Empty), WorkplaceId, OwnerPrincipalId, "analysis", "instruction", Now));
        Assert.Throws<WorkValidationException>(() => WorkItem.Create(WorkItemId.New(), WorkplaceId, Guid.Empty, "analysis", "instruction", Now));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void WorkplaceResourcesEnforcePrimaryEntryAndDeterministicFieldRules()
    {
        var entryId = new EntryId("request");
        var duplicatePrimary = new WorkplaceDashboard
        {
            Id = new DashboardId("home"),
            WorkspaceId = WorkplaceId,
            Name = "home",
            DisplayName = "Home",
            Entries =
            [
                new DashboardEntryReference { EntryResourceId = entryId, Role = DashboardItemRole.Primary },
                new DashboardEntryReference { EntryResourceId = new EntryId(entryId.Value + "-two"), Role = DashboardItemRole.Primary }
            ]
        };
        Assert.Throws<WorkValidationException>(() => WorkplaceValidation.Validate(duplicatePrimary));

        var entry = new EntryResource
        {
            WorkspaceId = WorkplaceId,
            Id = entryId,
            Name = "request",
            DisplayName = "Request",
            Presentation = new EntryPresentation
            {
                Kind = EntryPresentationKind.Form,
                Fields =
                [
                    new EntryFieldDefinition { Name = "request", Type = EntryFieldType.Prompt, Required = true, Validation = new EntryFieldValidation(3, 20), Role = EntryFieldRole.PrimaryInput },
                    new EntryFieldDefinition { Name = "detail", Type = EntryFieldType.Choice, Options = [new EntryFieldOption("standard", "Standard")] }
                ]
            },
            ResolvedTarget = new EntryResolvedTarget("router", "1.0.0")
        };
        WorkplaceValidation.Validate(entry);
        Assert.IsTrue(EntryExposurePolicy.Allows(entry.Exposure, EntryExposureSurface.Workplace, EntryWorkplacePlacement.OwningSpace));
        Assert.IsFalse(EntryExposurePolicy.Allows(entry.Exposure, EntryExposureSurface.Console));
        Assert.AreEqual(EntryParticipantVisibility.Hidden, entry.Presentation.Participants.Visibility);
        Assert.AreEqual(EntryProgressVisibility.Compact, entry.Presentation.Progress.Visibility);
        Assert.AreEqual(EntryTaskDisplay.Auto, entry.Presentation.Task.Display);
        Assert.AreEqual(EntryResultDisplay.Auto, entry.Presentation.Results.Display);
        Assert.Throws<WorkValidationException>(() => WorkplaceValidation.ValidateSubmission(entry, new Dictionary<string, System.Text.Json.JsonElement>()));
        Assert.Throws<WorkValidationException>(() => WorkplaceValidation.ValidateSubmission(entry, new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["request"] = System.Text.Json.JsonSerializer.SerializeToElement("valid request"),
            ["detail"] = System.Text.Json.JsonSerializer.SerializeToElement("unsupported")
        }));

        var draft = new EntryDraft
        {
            WorkspaceId = WorkplaceId,
            Id = entryId,
            Name = "request",
            DisplayName = "Request",
            Binding = new EntryBinding(EntryBindingKind.Flow, "router"),
            Presentation = entry.Presentation with
            {
                Fields =
                [
                    new EntryFieldDefinition { Name = "request", Type = EntryFieldType.Prompt, Required = true, Role = EntryFieldRole.PrimaryInput },
                    new EntryFieldDefinition { Name = "format", Type = EntryFieldType.Choice, Options = [new("short", "Short"), new("short", "Duplicate")] }
                ]
            }
        };
        var optionError = Assert.Throws<WorkValidationException>(() => WorkplaceValidation.Validate(draft));
        Assert.AreEqual("entry_field_options_invalid", optionError.Code);
        var presentationError = Assert.Throws<WorkValidationException>(() => WorkplaceValidation.Validate(entry with
        {
            Presentation = entry.Presentation with { Task = new((EntryTaskDisplay)99) }
        }));
        Assert.AreEqual("entry_execution_presentation_invalid", presentationError.Code);
        var primaryError = Assert.Throws<WorkValidationException>(() => WorkplaceValidation.Validate(draft with
        {
            Presentation = draft.Presentation with
            {
                Fields = draft.Presentation.Fields.Select(value => value with
                {
                    Role = EntryFieldRole.Standard,
                    Options = value.Type == EntryFieldType.Choice ? [new EntryFieldOption("short", "Short")] : value.Options
                }).ToArray()
            }
        }));
        Assert.AreEqual("entry_primary_input_required", primaryError.Code);
        var legacyBindingError = Assert.Throws<WorkValidationException>(() => WorkplaceValidation.ValidateBinding(
            new EntryBinding(EntryBindingKind.Flow, "legacy/router")));
        Assert.AreEqual("entry_binding_invalid", legacyBindingError.Code);
        var invalidExposure = Assert.Throws<WorkValidationException>(() => WorkplaceValidation.Validate(draft with
        {
            Exposure = new EntryExposure
            {
                Surfaces = [EntryExposureSurface.Console],
                WorkplacePlacements = [EntryWorkplacePlacement.OwningSpace]
            }
        }));
        Assert.AreEqual("entry_workplace_placements_not_allowed", invalidExposure.Code);
        var invalidConsoleRole = Assert.Throws<WorkValidationException>(() => WorkplaceValidation.Validate(draft with
        {
            Exposure = new EntryExposure
            {
                Surfaces = [EntryExposureSurface.Workplace],
                Console = new(EntryConsoleRole.Fallback)
            }
        }));
        Assert.AreEqual("entry_console_role_not_allowed", invalidConsoleRole.Code);
        Assert.IsFalse(EntryExposurePolicy.Allows(
            new EntryExposure { Version = EntryExposure.CurrentVersion + 1 },
            EntryExposureSurface.Workplace,
            EntryWorkplacePlacement.OwningSpace));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void DashboardValidationAllowsNoPrimaryAndNamespacedEntriesButRejectsDuplicates()
    {
        var packEntry = new EntryId("weather", new ResourceNamespace("daily-life"));
        var dashboard = new WorkplaceDashboard
        {
            Id = new("home"),
            WorkspaceId = WorkplaceId,
            Name = "home",
            DisplayName = "Home",
            IsDefault = true,
            Entries =
            [
                new() { EntryResourceId = packEntry, Role = DashboardItemRole.Featured },
                new() { EntryResourceId = new EntryId("summary"), Role = DashboardItemRole.Standard, Order = 10 }
            ]
        };

        WorkplaceValidation.Validate(dashboard);
        var iconError = Assert.Throws<WorkValidationException>(() => WorkplaceValidation.Validate(dashboard with { Icon = "Unsupported icon!" }));
        Assert.AreEqual("dashboard_icon_invalid", iconError.Code);
        var error = Assert.Throws<WorkValidationException>(() => WorkplaceValidation.Validate(dashboard with
        {
            Entries = [dashboard.Entries[0], dashboard.Entries[0] with { Order = 20 }]
        }));
        Assert.AreEqual("dashboard_entry_duplicate", error.Code);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void WorkItemSupportsInputAndApprovalLifecycle()
    {
        var item = CreatePending();
        var executionId = WorkExecutionId.New();
        item.MarkQueued(executionId, null, Guid.NewGuid(), Now.AddSeconds(1));
        Assert.AreEqual(WorkItemStatus.Queued, item.Status);
        item.ApplyRuntimeEvent(new WorkExecutionStarted(Guid.NewGuid(), item.WorkspaceId, item.Id, executionId, Now.AddSeconds(2), "sql-expert"));
        Assert.AreEqual(WorkItemStatus.Running, item.Status);
        item.ApplyRuntimeEvent(new WorkExecutionInputRequested(Guid.NewGuid(), item.WorkspaceId, item.Id, executionId, Now.AddSeconds(3), "Which database?"));
        Assert.AreEqual(WorkItemStatus.WaitingForInput, item.Status);
        item.ProvideInput(new WorkInput("SQL Server"), "requester-1", Guid.NewGuid(), Now.AddSeconds(4));
        Assert.AreEqual(WorkItemStatus.Running, item.Status);
        item.ApplyRuntimeEvent(new WorkExecutionApprovalRequested(Guid.NewGuid(), item.WorkspaceId, item.Id, executionId, Now.AddSeconds(5), "Apply the recommendation?"));
        Assert.AreEqual(WorkItemStatus.WaitingForApproval, item.Status);
        item.SubmitApproval(WorkApprovalDecision.Approved, "requester-1", "Approved", Guid.NewGuid(), Now.AddSeconds(6));
        Assert.AreEqual(WorkItemStatus.Running, item.Status);
        item.ApplyRuntimeEvent(new WorkExecutionCompleted(Guid.NewGuid(), item.WorkspaceId, item.Id, executionId, Now.AddSeconds(7), Result("Done")));
        Assert.AreEqual(WorkItemStatus.Completed, item.Status);
        Assert.AreEqual("Done", item.Result!.Contents.Single().Text);
        Assert.Throws<WorkTransitionException>(() => item.Cancel(null, Guid.NewGuid(), Now.AddSeconds(8)));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void WorkItemRejectsInvalidTransitionsAndTerminalMutations()
    {
        var pending = CreatePending();
        Assert.Throws<WorkTransitionException>(() => pending.ProvideInput(new WorkInput("unexpected"), null, Guid.NewGuid(), Now));
        Assert.Throws<WorkTransitionException>(() => pending.SubmitApproval(WorkApprovalDecision.Approved, null, null, Guid.NewGuid(), Now));

        pending.Cancel(null, Guid.NewGuid(), Now.AddSeconds(1));
        Assert.AreEqual(WorkItemStatus.Cancelled, pending.Status);
        Assert.Throws<WorkTransitionException>(() => pending.MarkQueued(WorkExecutionId.New(), null, Guid.NewGuid(), Now.AddSeconds(2)));

        var rejected = Running();
        rejected.ApplyRuntimeEvent(new WorkExecutionApprovalRequested(Guid.NewGuid(), rejected.WorkspaceId, rejected.Id, rejected.CurrentExecutionId!.Value, Now.AddSeconds(3), "Approve?"));
        rejected.SubmitApproval(WorkApprovalDecision.Rejected, "requester", "No", Guid.NewGuid(), Now.AddSeconds(4));
        Assert.AreEqual(WorkItemStatus.Failed, rejected.Status);
        Assert.AreEqual("approval_rejected", rejected.Error!.Code);

        var failed = Running();
        failed.ApplyRuntimeEvent(new WorkExecutionFailed(Guid.NewGuid(), failed.WorkspaceId, failed.Id, failed.CurrentExecutionId!.Value, Now.AddSeconds(3),
            new WorkError("model_timeout", "Timed out", WorkErrorCategory.Timeout, true, Now.AddSeconds(3), failed.CurrentExecutionId)));
        Assert.AreEqual(WorkItemStatus.Failed, failed.Status);
        Assert.Throws<WorkTransitionException>(() => failed.Cancel(null, Guid.NewGuid(), Now.AddSeconds(4)));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void DuplicateRuntimeEventIsIdempotent()
    {
        var item = Running();
        var completed = new WorkExecutionCompleted(Guid.NewGuid(), item.WorkspaceId, item.Id, item.CurrentExecutionId!.Value, Now.AddSeconds(3), Result("Once"));
        Assert.IsTrue(item.ApplyRuntimeEvent(completed));
        var version = item.Version;
        Assert.IsFalse(item.ApplyRuntimeEvent(completed));
        Assert.AreEqual(version, item.Version);
        Assert.AreEqual(1, item.History.Count(value => value.EventId == completed.EventId));
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void PauseAndResumeAreIdempotentAndPreserveExecutionCorrelation()
    {
        var item = Running();
        var executionId = item.CurrentExecutionId;

        Assert.IsTrue(item.Pause(Guid.NewGuid(), Now.AddSeconds(3)));
        Assert.AreEqual(WorkItemStatus.Paused, item.Status);
        Assert.IsFalse(item.Pause(Guid.NewGuid(), Now.AddSeconds(4)));
        Assert.AreEqual(executionId, item.CurrentExecutionId);

        Assert.IsTrue(item.Resume(Guid.NewGuid(), Now.AddSeconds(5)));
        Assert.AreEqual(WorkItemStatus.Running, item.Status);
        Assert.IsFalse(item.Resume(Guid.NewGuid(), Now.AddSeconds(6)));
        Assert.AreEqual(executionId, item.CurrentExecutionId);
        CollectionAssert.IsSubsetOf(new[] { "WorkItemPaused", "WorkItemResumed" }, item.History.Select(value => value.Type).ToArray());
    }

    private static readonly DateTimeOffset Now = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    private static readonly WorkspaceId WorkplaceId = new(Guid.Parse("22222222-2222-2222-2222-222222222222"));

    private static readonly Guid OwnerPrincipalId = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static WorkItem CreatePending(string type = "analysis", string? requester = "requester-1") =>
        WorkItem.Create(WorkItemId.New(), WorkplaceId, OwnerPrincipalId, type, "Perform the requested work", Now, requesterIdentity: requester);

    private static WorkItem Running()
    {
        var item = CreatePending();
        var executionId = WorkExecutionId.New();
        item.MarkQueued(executionId, null, Guid.NewGuid(), Now.AddSeconds(1));
        item.ApplyRuntimeEvent(new WorkExecutionStarted(Guid.NewGuid(), item.WorkspaceId, item.Id, executionId, Now.AddSeconds(2), "agent-1"));
        return item;
    }

    private static WorkResult Result(string text) => new([new WorkResultContent(text)], [], new Dictionary<string, string>(), Now);
}
