using System.Text.Json;
using Agentstration.Application.Work;
using Agentstration.Coding.Contracts;
using Agentstration.Work;

namespace Agentstration.Application.Tests;

public sealed partial class WorkPlanTests
{
    [TestMethod]
    public async Task CodingConcurrentIssueClaimsPublishOnePlanBeforeAcknowledgingTheTracker()
    {
        await using var left = await Fixture.CreateAsync();
        await using var right = await Fixture.CreateAsync();
        var shared = new SharingProvider();
        var native = new IssueProvider();
        native.Put("1", labels: ["unrelated"]);
        var portable = new WorkSharingProjectId(Guid.NewGuid());
        var lp = await IssueProjectAsync(left, shared, native, portable);
        var rp = await IssueProjectAsync(right, shared, native, portable);
        var one = await IssuePlanAsync(left, lp.Id, "1");
        var two = await IssuePlanAsync(right, rp.Id, "1");
        var lc = await IssueCommandAsync(left, lp.Id, one, "1");
        var rc = await IssueCommandAsync(right, rp.Id, two, "1");
        shared.Concurrent = new();

        var results = await Task.WhenAll(
            Issues(left, shared, native).AcknowledgeAsync(left.Workspace, lp.Id, lc, default),
            Issues(right, shared, native).AcknowledgeAsync(right.Workspace, rp.Id, rc, default));

        Assert.IsTrue(results.All(result => result.IsSuccess));
        Assert.AreEqual(1, results.Count(result => result.Value!.Status == CodingIssueIntakeStatus.Confirmed));
        Assert.AreEqual(1, results.Count(result => result.Value!.Status == CodingIssueIntakeStatus.Conflict));
        var winner = results.Single(result => result.Value!.Status == CodingIssueIntakeStatus.Confirmed).Value!;
        var records = (await SharingService(left, shared).PullAsync(left.Workspace, lp.Id, null, default)).Value!.Records;
        var associated = records.Single(record => record.Key.Domain == WorkSharingDomain.Plan).Content.Deserialize<WorkSharingPlan>(SharingJson)!;
        Assert.AreEqual(winner.PlanId, associated.PlanId.Value);
        Assert.AreEqual(1, native.Writes);
        CollectionAssert.AreEquivalent(new[] { "unrelated", "agentstration:plan:" + associated.PlanId,
            "agentstration:instance:" + (winner.ProjectId == lp.Id.Value ? lp : rp).Definition.Sharing!.ParticipantId }, native.Tasks["1"].Labels.ToArray());
    }

    [TestMethod]
    public async Task CodingWaitsRetainQualifiedIdentityAndNeverBorrowAnotherTargetsPlan()
    {
        await using var fixture = await Fixture.CreateAsync();
        var shared = new SharingProvider();
        var native = new IssueProvider();
        native.Put("1");
        native.Put("2", relations: [new("blocked-by", "fixture/repository", "1")]);
        var project = await IssueProjectAsync(fixture, shared, native, new(Guid.NewGuid()));
        var upstream = await IssuePlanAsync(fixture, project.Id, "1");
        var downstream = await IssuePlanAsync(fixture, project.Id, "2");
        var service = Issues(fixture, shared, native);
        var first = await IssueCommandAsync(fixture, project.Id, upstream, "1");
        Assert.AreEqual(CodingIssueIntakeStatus.Confirmed, (await service.AcknowledgeAsync(fixture.Workspace, project.Id,
            first with { Repository = "fixture/renamed" }, default)).Value!.Status);
        Assert.AreEqual(CodingIssueIntakeStatus.Confirmed, (await service.AcknowledgeAsync(fixture.Workspace, project.Id,
            await IssueCommandAsync(fixture, project.Id, downstream, "2"), default)).Value!.Status);
        var ready = (await service.ReadinessAsync(fixture.Workspace, project.Id, downstream.Plan.Id, default)).Value!;
        var identity = new WorkTrackingItem("fixture", "repository", "1");
        Assert.AreEqual(new WorkTrackingItem("fixture", "repository", "2"), ready.Tracking);
        Assert.AreEqual("fixture/renamed", ready.Waits.Single().Repository);
        Assert.AreEqual(identity, ready.Waits.Single().Tracking);
        Assert.AreEqual(identity, ready.Prerequisites.Single().Tracking);

        var foreign = new WorkTrackingItem("another-authority", "another-target", "1");
        native.TrackingRelations["2"] = [new(WorkTrackingRelationKind.BlockedBy, foreign)];
        ready = (await service.ReadinessAsync(fixture.Workspace, project.Id, downstream.Plan.Id, default)).Value!;
        Assert.IsFalse(ready.Eligible);
        Assert.AreEqual("upstream_plan_missing", ready.Waits.Single().Reason);
        Assert.AreEqual(foreign, ready.Waits.Single().Tracking);
        Assert.IsNull(ready.Waits.Single().PlanId);
        Assert.AreEqual("", ready.Waits.Single().Repository);
        Assert.IsEmpty(ready.Prerequisites);
        Assert.AreEqual(2, native.Writes);
    }

    [TestMethod]
    public async Task CodingConfirmedIntakeCannotBecomeTrackerlessByRemovingSharing()
    {
        await using var fixture = await Fixture.CreateAsync();
        var shared = new SharingProvider();
        var native = new IssueProvider();
        native.Put("1");
        var project = await IssueProjectAsync(fixture, shared, native, new(Guid.NewGuid()));
        var plan = await IssuePlanAsync(fixture, project.Id, "1");
        var local = await IssuePlanAsync(fixture, project.Id, "local");
        var service = Issues(fixture, shared, native);
        var intake = await service.AcknowledgeAsync(fixture.Workspace, project.Id,
            await IssueCommandAsync(fixture, project.Id, plan, "1"), default);
        Assert.AreEqual(CodingIssueIntakeStatus.Confirmed, intake.Value!.Status);
        project = ProjectSuccess(await ProjectService(fixture).GetAsync(fixture.Workspace, project.Id, default));
        var connection = project.Definition.Sharing;
        project = ProjectSuccess(await ProjectService(fixture).UpdateAsync(fixture.Workspace, project.Id,
            new(Guid.NewGuid(), project.Version, project.Definition with { Sharing = null }), default));

        await fixture.ReopenAsync();
        service = Issues(fixture, shared, native);
        var blocked = (await service.ReadinessAsync(fixture.Workspace, project.Id, plan.Plan.Id, default)).Value!;
        Assert.IsFalse(blocked.Eligible);
        Assert.AreEqual("sharing_connection_required", blocked.Waits.Single().Reason);
        Assert.AreEqual(plan.Plan.Id.Value, blocked.Waits.Single().PlanId);
        Assert.IsTrue((await service.ReadinessAsync(fixture.Workspace, project.Id, local.Plan.Id, default)).Value!.Eligible);
        var retained = await SharingService(fixture, shared).GetPlanOperationAsync(fixture.Workspace, project.Id, plan.Plan.Id, default);
        Assert.AreEqual(intake.Value.IssueOperationId, retained.Value!.OperationId.Value);

        ProjectSuccess(await ProjectService(fixture).UpdateAsync(fixture.Workspace, project.Id,
            new(Guid.NewGuid(), project.Version, project.Definition with { Sharing = connection }), default));
        Assert.IsTrue((await service.ReadinessAsync(fixture.Workspace, project.Id, plan.Plan.Id, default)).Value!.Eligible);
        Assert.AreEqual(1, native.Writes);
    }

    [TestMethod]
    public async Task CodingEpicMovesPreserveIssueClaimsReceiptsAndNativeReadiness()
    {
        await using var fixture = await Fixture.CreateAsync();
        var shared = new SharingProvider();
        var native = new IssueProvider();
        native.Put("1");
        native.Put("2", relations: [new("blocked-by", "fixture/repository", "1")]);
        var project = await IssueProjectAsync(fixture, shared, native, new(Guid.NewGuid()));
        var upstream = await IssuePlanAsync(fixture, project.Id, "1");
        var downstream = await IssuePlanAsync(fixture, project.Id, "2");
        var service = Issues(fixture, shared, native);
        foreach (var (plan, issue) in new[] { (upstream, "1"), (downstream, "2") })
            Assert.AreEqual(CodingIssueIntakeStatus.Confirmed, (await service.AcknowledgeAsync(fixture.Workspace, project.Id,
                await IssueCommandAsync(fixture, project.Id, plan, issue), default)).Value!.Status);
        downstream = Success(await fixture.Plans().TransitionAsync(fixture.Workspace, downstream.Plan.Id, Phase(downstream, WorkPlanAction.Validate), default));
        downstream = Success(await fixture.Plans().TransitionAsync(fixture.Workspace, downstream.Plan.Id, Phase(downstream, WorkPlanAction.Activate), default));
        var sharing = SharingService(fixture, shared);
        var baseline = JsonSerializer.Serialize((await sharing.PullAsync(fixture.Workspace, project.Id, null, default)).Value!.Records);
        var receipts = new[]
        {
            (await sharing.GetPlanOperationAsync(fixture.Workspace, project.Id, upstream.Plan.Id, default)).Value,
            (await sharing.GetPlanOperationAsync(fixture.Workspace, project.Id, downstream.Plan.Id, default)).Value
        };
        var epic = new WorkEpicId(Guid.NewGuid());
        var organization = OrganizationService(fixture, remote: shared);
        var version = 0L;
        foreach (var definition in new WorkOrganizationDefinition[]
        {
            new([new(epic, "Together", null, [upstream.Plan.Id, downstream.Plan.Id])]),
            new([new(epic, "Together", null, [upstream.Plan.Id]), new(new(Guid.NewGuid()), "Moved", null, [downstream.Plan.Id])]),
            new([])
        })
        {
            var grouped = await organization.UpdateAsync(fixture.Workspace, project.Id, new(Guid.NewGuid(), version, definition), default);
            Assert.IsTrue(grouped.IsSuccess, grouped.ErrorCode);
            version = grouped.Value!.Version;
            Assert.AreEqual(baseline, JsonSerializer.Serialize((await sharing.PullAsync(fixture.Workspace, project.Id, null, default)).Value!.Records));
            Assert.IsTrue((await service.ReadinessAsync(fixture.Workspace, project.Id, upstream.Plan.Id, default)).Value!.Eligible);
            var wait = (await service.ReadinessAsync(fixture.Workspace, project.Id, downstream.Plan.Id, default)).Value!.Waits.Single();
            Assert.AreEqual(upstream.Plan.Id.Value, wait.PlanId);
            Assert.AreEqual("upstream_issue_open", wait.Reason);
            var current = Success(await fixture.Plans().GetAsync(fixture.Workspace, downstream.Plan.Id, default));
            Assert.AreEqual(downstream.Plan.Version, current.Plan.Version);
            Assert.AreEqual(downstream.Revision.Digest, current.Revision.Digest);
            Assert.AreEqual(WorkPlanStatus.Active, current.Plan.Status);
        }
        native.Tasks["1"] = native.Tasks["1"] with { State = "closed", CompletionReason = "not_planned" };
        Assert.IsFalse((await service.ReadinessAsync(fixture.Workspace, project.Id, downstream.Plan.Id, default)).Value!.Eligible);
        native.Tasks["1"] = native.Tasks["1"] with { CompletionReason = "completed" };
        Assert.IsTrue((await service.ReadinessAsync(fixture.Workspace, project.Id, downstream.Plan.Id, default)).Value!.Eligible);
        Assert.AreEqual(receipts[0], (await sharing.GetPlanOperationAsync(fixture.Workspace, project.Id, upstream.Plan.Id, default)).Value);
        Assert.AreEqual(receipts[1], (await sharing.GetPlanOperationAsync(fixture.Workspace, project.Id, downstream.Plan.Id, default)).Value);
        Assert.AreEqual(2, native.Writes);
        Assert.HasCount(0, native.Tasks["1"].Relations);
        Assert.HasCount(1, native.Tasks["2"].Relations);
    }
}
