using System.Collections.Concurrent;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class KnowledgeMetadataTests
{
    [TestMethod]
    [TestCategory("Component")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CurrentPinsOneSnapshotAcrossConcurrentToolsAndGatewayRecoveryWithoutPinningTheMember(bool transient)
    {
        var f = new History();
        using var request = f.Core.Push();
        var release = await f.Releases.PublishAsync("1.0.0", additionalCurrent: true);
        var query = (await f.Core.Store.GetExactAsync<DataSourceQueryVersionResource>(new(f.Scope,
            release.Namespace, DataSourceResourceKinds.DataSourceQueryVersion,
            DataSourceSnapshotPolicy.VersionName("titles", release.Version)), default))!.Value;
        var first = f.Snapshot(release, "s1");
        var second = f.Snapshot(release, "s2") with
        {
            Artifacts = first.Artifacts.Select(item => item with
            {
                Content = item.Content! with
                {
                    Key = "next-" + item.Content.Key,
                    Version = "next-digest",
                    Store = item.Content.Store! with
                    { PublicationId = "next-" + item.Content.Key, PublicationDigest = "next-digest" }
                }
            }).ToArray()
        };
        void Publish(KnowledgeSnapshotResource snapshot)
        {
            f.Core.Store.Add(snapshot);
            f.Core.Store.Add(f.Core.Observed with
            {
                KnowledgeHeads = new Dictionary<string, KnowledgeSnapshotHead>
                { [KnowledgeSnapshotQueryService.HeadKey(release.KnowledgeUid, 1)] = new(snapshot.Name, snapshot.Uid) },
                ActiveSnapshotName = snapshot.Name,
                ActiveSnapshotUid = snapshot.Uid
            });
        }

        // Hold both conditional inserts until the first Tool has proposed S1 and the second has proposed S2.
        // Commit S1 first. The losing worker must reload the exact winner and select its own member there.
        var states = new Mock<IRuntimeExecutionStateStore>(MockBehavior.Strict);
        var saved = new ConcurrentDictionary<string, RuntimeExecutionState>();
        var proposed = new TaskCompletionSource<RuntimeExecutionState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var competing = new TaskCompletionSource<RuntimeExecutionState>(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        states.Setup(s => s.GetExactAsync(f.Scope, "run", "knowledge-current-snapshot", It.IsAny<string>(), default))
            .Returns((ResourceScopeRef _, string _, string _, string key, CancellationToken _) =>
                Task.FromResult(saved.GetValueOrDefault(key)));
        states.Setup(s => s.TryCreateAsync(It.IsAny<RuntimeExecutionState>(), default))
            .Returns(async (RuntimeExecutionState state, CancellationToken _) =>
            {
                if (proposed.TrySetResult(state))
                {
                    await competing.Task;
                    var won = saved.TryAdd(state.StateId, state);
                    committed.SetResult();
                    return won;
                }
                competing.TrySetResult(state);
                await committed.Task;
                return saved.TryAdd(state.StateId, state);
            });
        using var services = new ServiceCollection().AddSingleton(f.Reader()).AddSingleton(states.Object).BuildServiceProvider();
        var gateway = new PublishedSnapshotGateway(f.Definitions, services, f.Core.Context, f.Clock);
        var titles = new DataSourceSnapshotTool("SearchArticles1", release.Version, release.Version, ["json"], true, true);
        var counts = new DataSourceSnapshotTool("CountArticles1", release.Version, release.Version, ["other"], true, false);

        async Task<SnapshotTarget> Read(PublishedSnapshotGateway worker, DataSourceSnapshotTool tool,
            string? snapshot = null, string invocation = "invocation")
        {
            var caller = new SnapshotCaller("reviewed-" + tool.Name, "run", invocation, f.Scope, release.Version,
                Transient: transient, ToolVersion: tool.Version, ToolName: tool.Name);
            var admission = await worker.AuthorizeAsync(query, release.Version, tool, caller, f.Scope, default);
            return await worker.ResolveAsync(query, admission, caller, snapshot, null, null, f.Scope, default);
        }

        Publish(first);
        var a = Read(gateway, titles);
        await Task.WhenAny(a, proposed.Task);
        if (a.IsCompleted) await a;
        Assert.IsTrue(proposed.Task.IsCompletedSuccessfully);
        Publish(second);
        var b = Read(gateway, counts);
        await Task.WhenAny(b, competing.Task);
        if (b.IsCompleted) await b;
        Assert.IsTrue(competing.Task.IsCompletedSuccessfully);
        Assert.AreEqual(first.Name, (await proposed.Task).Payload.GetProperty("Name").GetString());
        Assert.AreEqual(second.Name, (await competing.Task).Payload.GetProperty("Name").GetString());
        var result = await Task.WhenAll(a, b);
        Assert.HasCount(1, saved);
        CollectionAssert.AreEqual(new[] { "s1", "s1" }, result.Select(item => item.Evidence.SnapshotId).ToArray());
        CollectionAssert.AreEqual(new[] { "json", "other" }, result.Select(item => item.Evidence.Contribution).ToArray());
        CollectionAssert.AreEqual(new[] { titles.Name, counts.Name }, result.Select(item => item.Evidence.Tool).ToArray());

        using var restartedServices = new ServiceCollection().AddSingleton(f.Reader()).AddSingleton(states.Object).BuildServiceProvider();
        var restarted = new PublishedSnapshotGateway(f.Definitions, restartedServices, f.Core.Context, f.Clock);
        var exact = await Read(restarted, titles, second.Name);
        Assert.AreEqual("s2", exact.Evidence.SnapshotId);
        Assert.AreEqual("next-publication-a", exact.Publication.PublicationId);
        var recovered = await Read(restarted, counts);
        Assert.AreEqual("s1", recovered.Evidence.SnapshotId);
        Assert.AreEqual("publication-1", recovered.Publication.PublicationId);
        Assert.HasCount(1, saved);
        Assert.AreEqual("s2", (await Read(restarted, counts, invocation: "new-invocation")).Evidence.SnapshotId);
        Assert.HasCount(2, saved);
        f.Denied.Add("json");
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Read(restarted, titles));
        Assert.AreEqual("s1", (await Read(restarted, counts)).Evidence.SnapshotId);
        f.Denied.Clear();
        f.Core.Store.Add(first with { Uid = Guid.NewGuid() });
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Read(restarted, counts));
        Assert.AreEqual("s2", (await Read(restarted, counts, invocation: "new-invocation")).Evidence.SnapshotId);
        Assert.HasCount(2, saved);
        using var participant = f.Core.Context.Push(f.Core.Caller with { PrincipalId = Guid.NewGuid() });
        Assert.AreEqual("s2", (await Read(restarted, counts)).Evidence.SnapshotId);
        Assert.HasCount(3, saved);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task GatewayIntersectsReviewedToolRightsAndReadsAcrossCompatibleReleasesInBothDirections()
    {
        var f = new History();
        using var request = f.Core.Push();
        using var services = new ServiceCollection().AddSingleton(f.Reader()).BuildServiceProvider();
        var gateway = new PublishedSnapshotGateway(f.Definitions, services, f.Core.Context, f.Clock);
        async Task<DataSourceQueryVersionResource> Query(string version) =>
            (await f.Core.Store.GetExactAsync<DataSourceQueryVersionResource>(new(f.Scope, f.Core.Source.Namespace,
                DataSourceResourceKinds.DataSourceQueryVersion, DataSourceSnapshotPolicy.VersionName("titles", version)), default))!.Value;
        var first = await f.Releases.PublishAsync("1.0.0");
        var anchor = await Query(first.Version);
        var follow = new DataSourceSnapshotTool("SearchArticles1", first.Version, first.Version, ["json"], true, true)
        { FieldRights = [new("title", true, true, true)] };
        var pinned = follow with { FollowMajor = false };
        var caller = new SnapshotCaller("reviewed", ToolName: follow.Name, ToolVersion: follow.Version);
        Task<SnapshotAdmission> Admit(DataSourceSnapshotTool tool, string? exact = null) =>
            gateway.AuthorizeAsync(anchor, exact, tool, caller, f.Scope, default);
        var original = await Admit(follow);
        Assert.AreEqual(first.Version, original.QueryVersion);
        Assert.IsFalse(original.Fields.Single().Sort);
        Assert.IsFalse(original.Fields.Single().Filter);
        var next = await f.Releases.PublishAsync("1.1.0", sort: true, filter: true, addTool: true);
        var latest = await Query(next.Version);
        var otherMajor = await f.Releases.PublishAsync("2.0.0");
        f.Core.Store.Add(f.Snapshot(first, "old"));
        f.Core.Store.Add(f.Snapshot(next, "new"));
        f.Core.Store.Add(f.Snapshot(otherMajor, "incompatible"));

        var advanced = await Admit(follow);
        Assert.AreEqual(next.Digest, advanced.ReleaseDigest);
        Assert.AreEqual(latest.Version, advanced.QueryVersion);
        Assert.IsTrue(advanced.Fields.Single().Sort);
        Assert.IsTrue(advanced.Fields.Single().Filter);
        var restricted = await Admit(follow with { FieldRights = [new("title", true, false, true)] });
        Assert.IsTrue(restricted.Fields.Single().Sort);
        Assert.IsFalse(restricted.Fields.Single().Filter);
        var retained = await Admit(pinned);
        Assert.AreEqual(first.Digest, retained.ReleaseDigest);
        Assert.IsFalse(retained.Fields.Single().Sort);
        Assert.IsFalse(retained.Fields.Single().Filter);
        Assert.AreEqual(first.Digest, (await Admit(follow, first.Version)).ReleaseDigest);
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Admit(pinned, next.Version));
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Admit(follow, otherMajor.Version));
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Admit(follow with { FieldRights = [new("another")] }));
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Admit(follow with { Name = "Additional" }));

        var newer = await gateway.ResolveAsync(latest, advanced, caller, "old", "json", null, f.Scope, default);
        Assert.AreEqual(next.Version, newer.Evidence.Release);
        Assert.AreEqual(first.Version, newer.Evidence.ProducingVersion);
        var older = await gateway.ResolveAsync(anchor, retained, caller, "new", "json", null, f.Scope, default);
        Assert.AreEqual(first.Version, older.Evidence.Release);
        Assert.AreEqual(next.Version, older.Evidence.ProducingVersion);
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            gateway.ResolveAsync(latest, advanced, caller, "incompatible", "json", null, f.Scope, default));
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            gateway.ResolveAsync(latest, advanced, caller, "old", "other", null, f.Scope, default));
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            gateway.ListAsync(latest, advanced, new(), f.Scope, default));

        var discovery = new DataSourceSnapshotTool("Discover1", first.Version, first.Version, ["json"], false, false)
        { Discovery = true };
        var discoveryCaller = caller with { Exposure = "reviewed-history", ToolName = discovery.Name };
        var listing = await gateway.AuthorizeAsync(anchor, null, discovery, discoveryCaller, f.Scope, default);
        Assert.IsTrue(listing.Discovery);
        Assert.IsFalse(listing.Exact);
        Assert.IsFalse(listing.Current);
        Assert.IsEmpty(listing.Fields);
        var history = await gateway.ListAsync(latest, listing, new(), f.Scope, default);
        Assert.AreEqual(2, history.GetProperty("items").GetArrayLength());
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            gateway.ResolveAsync(latest, listing, discoveryCaller, "old", "json", null, f.Scope, default));

        // Both approvals include every binding. A derived output even has a unique matching prepared input
        // here, so neither the selection nor a denied source can explain its exclusion.
        var mixed = f.Snapshot(next, "mixed");
        var direct = mixed.Artifacts[0];
        var derived = mixed.Artifacts[1] with { Contribution = new("derived", f.SourceUid) };
        var input = mixed.ProjectionInputs[0];
        var other = mixed.ProjectionInputs[1];
        f.Core.Store.Add(mixed with
        {
            Artifacts = [direct, derived],
            ProjectionInputs = [input, other with { BindingName = "derived" }]
        });
        var secondSource = other with
        {
            DataSourceUid = Guid.NewGuid(),
            DataSourceName = "more-news",
            PreparedArtifacts = input.PreparedArtifacts
        };
        f.Core.Store.Add(f.Snapshot(next, "multiple") with { Artifacts = [direct], ProjectionInputs = [input, secondSource] });
        f.Core.Store.Add(f.Snapshot(next, "unproven") with { Artifacts = [direct], ProjectionInputs = [other] });
        var members = latest.Definition.Snapshot!.Members;
        var queryGrant = await gateway.AuthorizeAsync(latest, next.Version, null, null, f.Scope, default);
        var currentOnly = await Admit(follow with { Exact = false });
        Assert.IsTrue(currentOnly.Current);
        Assert.IsFalse(currentOnly.Exact);
        var toolGrant = await Admit(follow with { Members = members, Current = false });
        Assert.IsFalse(toolGrant.Current);
        Assert.IsTrue(toolGrant.Exact);
        Assert.IsEmpty(f.Denied);
        (SnapshotAdmission, SnapshotCaller?)[] grants = [(queryGrant, null), (toolGrant, caller)];
        foreach (var (grant, identity) in grants)
        {
            Assert.AreEqual(next.Digest, grant.ReleaseDigest);
            CollectionAssert.AreEquivalent(new[] { "json", "other", "derived" }, grant.Members.ToArray());
            Task<SnapshotTarget> Select(string name, string? member = null, string? artifact = null) =>
                gateway.ResolveAsync(latest, grant, identity, name, member, artifact, f.Scope, default);
            var unique = await Select(mixed.Name);
            Assert.AreEqual("json", unique.Evidence.Contribution);
            Assert.AreEqual(direct.ArtifactId, unique.Evidence.ArtifactId);
            Assert.AreEqual("publication-a", unique.Publication.PublicationId);
            Assert.AreEqual(identity?.ToolName, unique.Evidence.Tool);
            var ambiguous = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Select("new"));
            Assert.AreEqual("knowledge_documents_selection_required", ambiguous.Code);
            foreach (var (name, member, artifact) in new[]
            {
                (mixed.Name, "derived", derived.ArtifactId),
                ("multiple", "json", direct.ArtifactId),
                ("unproven", "json", direct.ArtifactId)
            })
            {
                var denied = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Select(name, member, artifact));
                Assert.AreEqual("knowledge_snapshot_member_unavailable", denied.Code);
            }
        }
        Assert.IsEmpty(f.Core.Documents.Inspections);
        Assert.IsEmpty(f.Core.Documents.Queries);
        Assert.IsEmpty(f.Core.Publications.Reads);
        Assert.AreEqual(0, f.Core.Resolver.Calls);
    }
}
