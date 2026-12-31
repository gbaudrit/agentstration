using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Knowledge;

public sealed partial class KnowledgeSourceToolExposureService
{
    public async Task<KnowledgeSourceToolProposal> ProposeAsync(ProjectionId id, CancellationToken ct)
    {
        var scope = KnowledgeOperationalRead.AdministrativeScope(requestContext) ?? CurrentWorkspaceScope();
        var source = (await sources.ResolveForUseAsync(id, scope, ct)).Value;
        var readiness = await sources.GetReadinessForUseAsync(id, scope, ct);
        var previous = (await GetAsync(id, ct))?.Value;
        KnowledgeSnapshotView? active = null;
        try { if (snapshots is not null) active = await snapshots.GetActiveAsync(id, ct); }
        catch (Agentstration.Identity.Contracts.AuthorizationDeniedException) { /* Configuration remains inspectable without Snapshot metadata permission. */ }
        var currentSnapshot = active?.Snapshot.KnowledgeSourceGeneration == source.Generation ? active.Snapshot : null;
        var canProduceSnapshot = source.CanProduceSnapshot;
        var tools = new List<KnowledgeToolProposal>();
        Add(KnowledgeSourceOperation.Describe, null, source.Definition.DisplayName, source.Definition.Description, null);
        Add(KnowledgeSourceOperation.GetStatus, null, source.Definition.DisplayName, source.Definition.Description, null);
        foreach (var binding in source.Definition.DataSources)
        {
            var pin = source.Composition?.DataSources.SingleOrDefault(b => b.BindingName == binding.Name);
            var selection = new KnowledgeContributionSelection(binding.Name, pin?.DataSourceUid ?? Guid.Empty);
            var business = metadata is null ? binding.Description : (await metadata.DescriptionAsync(source, selection, binding.Description, ct)).Description;
            var state = pin is null ? null : readiness.DataSources?.SingleOrDefault(b => b.Name == binding.Name);
            var detail = state?.Issue is null ? null : state.IssueDetail ?? new("knowledge_source_dependency_stale");
            await AddAccessAsync(selection, binding.Name, business,
                pin is null ? "knowledge_contribution_unresolved" : state?.Issue, detail);
        }
        // A post-aggregation transformation may create a new ensemble rather than preserving input identities.
        if (source.Definition.Transformations.Count > 0 || source.Definition.ProjectionFlow is { Name: not "knowledge-projection-builtin" })
            await AddAccessAsync(new("derived", source.Uid), source.Definition.DisplayName, source.Definition.Description, null);
        var issues = readiness.Issues.ToList();
        var issueDetails = readiness.IssueDetails.ToList();
        void AddConflict(string code)
        {
            issues.Add(code);
            issueDetails.Add(new(code));
        }

        var existingSet = await toolSets.GetExactAsync(scope, source.Namespace, source.Name + ".access", ct);
        if (existingSet is not null && !IsOwnedBy(existingSet.Value.Metadata, source.Uid))
            AddConflict("knowledge_source_tool_set_conflict");
        for (var index = 0; index < tools.Count; index++)
        {
            var candidate = tools[index];
            var definition = await store.GetExactAsync<Agentstration.Tools.ToolDefinitionResource>(new(scope, source.Namespace,
                Agentstration.Tools.ToolResourceKinds.ToolDefinition, candidate.DefinitionName), ct);
            if (definition is not null && !IsOwnedBy(definition.Value.Metadata, source.Uid))
            {
                const string conflict = "knowledge_source_tool_definition_conflict";
                tools[index] = candidate with { Issue = conflict, IssueDetail = new(conflict) };
                AddConflict(conflict);
            }
        }
        var current = previous?.Operations.ToDictionary(o => o.Route, StringComparer.Ordinal)
            ?? new Dictionary<string, KnowledgeSourceToolOperationExposure>(StringComparer.Ordinal);
        tools = tools.Select(t => t with
        {
            Change = t.Issue is not null ? "unavailable" : !current.TryGetValue(t.Route, out var old) ? "added"
                : old.Proposal?.ContractDigest == t.ContractDigest ? "unchanged" : "modified"
        }).ToList();
        foreach (var old in current.Values.Where(o => tools.All(t => t.Route != o.Route)))
            tools.Add(old.Proposal is { } proposal ? proposal with { Change = "removed", IssueDetail = null }
                : new()
                {
                    Route = old.Route,
                    DefinitionName = old.Tool.Name,
                    Operation = old.Operation,
                    DisplayName = old.Route,
                    Description = old.Route,
                    InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }),
                    ContractDigest = string.Empty,
                    Change = "removed"
                });
        var digest = Digest(new
        {
            source.Uid,
            source.Generation,
            Definition = KnowledgeDefinitionSemantics.ExecutionDefinition(source.Definition),
            source.Composition,
            readiness.Ready,
            Issues = issues,
            Tools = tools.Where(t => t.Change != "removed").Select(t => new { t.ContractDigest, t.Issue, t.ContentEvidence }).ToArray()
        });
        return new()
        {
            SourceUid = source.Uid,
            SourceGeneration = source.Generation,
            Digest = digest,
            ToolSetName = source.Name + ".access",
            PublishedVersion = previous?.ToolSetVersion,
            Ready = readiness.Ready && issues.Count == 0,
            Issues = issues,
            IssueDetails = issueDetails,
            Tools = tools
        };

        async Task AddAccessAsync(KnowledgeContributionSelection selection, string name, string? businessDescription,
            string? issue, KnowledgeProposalIssue? detail = null)
        {
            StorageDocumentDescription? description = null;
            string? capabilityIssue = null;
            if (structured is not null && KnowledgeAccessService.ContributionModel(source, selection) is { } model)
            {
                try { description = await structured.DescribeModelAsync(model.Space, model.Set, new(scope, source.Address), ct); }
                catch (StoreException error) { capabilityIssue = error.Code; }
            }
            Add(KnowledgeSourceOperation.Describe, selection, name, businessDescription, issue, description, detail);
            var members = currentSnapshot?.Artifacts.Where(a => KnowledgeContributions.FromSnapshot(currentSnapshot, a) == selection).ToArray();
            if (currentSnapshot?.Artifacts.Any(a => KnowledgeContributions.FromSnapshot(currentSnapshot, a) is null) == true)
                issue ??= "knowledge_contribution_evidence_unavailable";
            if (members is { Length: 0 })
                issue ??= "knowledge_contribution_no_published_members";
            var hasText = members is not { Length: > 0 } || members.Any(a => a.MediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
                || a.MediaType.Contains("json", StringComparison.OrdinalIgnoreCase) || a.MediaType.Contains("xml", StringComparison.OrdinalIgnoreCase)
                || a.MediaType.Contains("yaml", StringComparison.OrdinalIgnoreCase));
            var readIssue = issue ?? (!hasText ? "knowledge_contribution_text_unsupported" : null)
                ?? (source.Definition.Output?.Rule.Read == false ? "knowledge_read_unsupported" : null);
            if (canProduceSnapshot)
            {
                Add(KnowledgeSourceOperation.Read, selection, name, businessDescription, readIssue, detail: detail);
                Add(KnowledgeSourceOperation.SearchRegex, selection, name, businessDescription, readIssue, detail: detail);
            }
            if (description is not null || capabilityIssue is not null)
                Add(KnowledgeSourceOperation.StructuredQuery, selection, name, businessDescription,
                    issue ?? capabilityIssue ?? (description is not { Policy.Query: true, Capabilities.ImmutablePublications: true }
                        || description.QueryProfiles.Count == 0 ? "knowledge_contribution_query_unsupported" : null), description, detail);
        }
        void Add(KnowledgeSourceOperation operation, KnowledgeContributionSelection? selection, string name, string? businessDescription,
            string? issue, StorageDocumentDescription? description = null, KnowledgeProposalIssue? detail = null)
        {
            var route = selection is null ? KnowledgeAccessSchemas.Route(operation)
                : ContributionRoute(selection) + "." + KnowledgeAccessSchemas.Route(operation);
            var profile = operation == KnowledgeSourceOperation.StructuredQuery ? description?.QueryProfiles.FirstOrDefault() : null;
            var help = operation switch
            {
                KnowledgeSourceOperation.Describe when selection is not null => "Describe this fixed input's schemas and access contracts with {}. The input is fixed by this Tool; do not supply input. Optionally reuse an exact snapshotId. Metadata only: no content reads or preparation.",
                KnowledgeSourceOperation.Describe => "Discover the available inputs with {} before accessing Knowledge data. Use each returned describeTool and describeArguments for detailed input contracts. Metadata only: no content reads or preparation.",
                KnowledgeSourceOperation.GetStatus => "Inspect recorded Snapshot status and input freshness without reading content or starting preparation. Accepts {}.",
                KnowledgeSourceOperation.Read => "Read bounded Unicode chunks of text-readable content in this contribution only. Binary documents require a configured text transformation. Reuse the snapshotId, documentId and readRange from its search. Without snapshotId, prepare current data if needed. Continue with cursor only.",
                KnowledgeSourceOperation.SearchRegex => "Search text-readable content in this contribution only with a bounded .NET non-backtracking regular expression (no lookarounds/backreferences). Returns exact snapshotId, documentId and ranges for read. Continue with cursor only.",
                _ => "Query this contribution's immutable structured records only using the profile of the exact adopted model. Start with query. If preparing, wait for the stated delay and retry with preparationId and the original arguments. If a page supplies nextCursor, send cursor only. Ready and empty both refer to an exact snapshot."
            };
            if (profile is { Id: "odata/4.01" })
                help += " Query encoding: odata-options+json, e.g. query: {}. Supports the reviewed $filter/$select/$orderby and simple $apply aggregate/groupby subset on declared fields. Use pageSize for pages. Omit unused options. Compare with field eq value. For recent records, order by a declared date field desc. $top, $skip, joins and expansion are unsupported.";
            var input = JsonNode.Parse(KnowledgeAccessSchemas.Input(operation).GetRawText())!.AsObject();
            var properties = input["properties"]!.AsObject();
            properties.Remove("contribution"); properties.Remove("profile"); properties.Remove("exposure"); properties.Remove("exposureScope");
            if (operation == KnowledgeSourceOperation.Describe && selection is not null) properties.Remove("input");
            var schema = JsonSerializer.SerializeToElement(input);
            var proposal = new KnowledgeToolProposal
            {
                Route = route,
                DefinitionName = source.Name + ".access." + route.Replace('_', '-'),
                Operation = operation,
                Contribution = selection,
                DisplayName = name + " · " + KnowledgeAccessSchemas.Route(operation),
                Description = KnowledgeToolMetadataService.Format(name, businessDescription, help, profile, flatArguments: true),
                BusinessDescription = businessDescription,
                Usage = help,
                InputSchema = schema,
                OutputSchema = KnowledgeAccessSchemas.Output(operation),
                DataSchema = null,
                ContentEvidence = currentSnapshot is not null ? "published_metadata" : description is null ? "not_checked" : "declared_json",
                Profile = profile,
                Issue = issue,
                ContractDigest = ""
            };
            var contract = proposal with { DisplayName = "", Description = "", BusinessDescription = null, ContentEvidence = "not_checked", Issue = null };
            var execution = ExecutionFor(operation);
            // Default policies keep the previous contract identity of existing metadata Tools.
            var contractDigest = execution == ImmediateExecution ? Digest(contract) : Digest(new { Contract = contract, Execution = execution });
            // Diagnostics do not participate in the published Tool contract identity.
            tools.Add(proposal with
            {
                ContractDigest = contractDigest,
                IssueDetail = issue is null ? null : detail ?? new(issue)
            });
        }
    }

    private static string ContributionRoute(KnowledgeContributionSelection selection)
    {
        var label = new string(selection.BindingName.Take(40).Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-').ToArray()).Trim('-');
        return (label.Length == 0 ? "contribution" : label) + "-" + Digest(selection)[..8];
    }

    private static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, Json)));
}
