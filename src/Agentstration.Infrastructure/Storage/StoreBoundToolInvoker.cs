using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Asc.Abstractions;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;

namespace Agentstration.Infrastructure.Storage;

internal sealed record StoreToolContract(StoreProfileVersionReference Profile, StoreOperationRequirement Operation,
    string MappingDigest, JsonElement CallerSchema, AepStorageOperationBinding Mapping, ToolResource Tool, ToolProviderResource Provider);

internal interface IStoreToolActivationContractReader
{
    Task<StoreToolContract> DescribeForActivationAsync(StoreProfileVersionReference profile, StoreOperationRequirement operation,
        StorageResolutionContext consumer, CancellationToken ct);
}

internal sealed class StoreBoundToolInvoker(IResourceStore resources, IResourceAccessPolicyService access,
    IInstallationIdentity installation, StoreService stores, StoreProfileManagementService profiles, IStorageResolver storages,
    StoreProfileImplementationResolver implementations, StoreRetirementService retirement, StoreAllocationAdapter allocation,
    StorageAscRemoteAdapter remote, TimeProvider clock, Lazy<StoreReadToolExecution>? reads = null) : IRuntimeBoundToolInvoker, IStoreToolActivationContractReader
{
    internal Task<StoreToolContract> DescribeAsync(StoreProfileVersionReference profile, StoreOperationRequirement operation,
        StorageResolutionContext consumer, CancellationToken ct) => DescribeAsync(profile, operation, consumer, null, ct);

    public Task<StoreToolContract> DescribeForActivationAsync(StoreProfileVersionReference profile, StoreOperationRequirement operation,
        StorageResolutionContext consumer, CancellationToken ct) => DescribeAsync(profile, operation, consumer, null, ct, requireEnabled: false);

    private async Task<StoreToolContract> DescribeAsync(StoreProfileVersionReference profile, StoreOperationRequirement operation,
        StorageResolutionContext consumer, ResourceScopeRef? approvedToolScope, CancellationToken ct, bool requireEnabled = true)
    {
        if (AscStoreLifecycle.IsOperation(operation.Operation) || operation.Profile == AscStoreLifecycle.Profile)
            throw Unavailable("store_lifecycle_forbidden");
        var snapshot = (await profiles.ResolveAsync(profile, consumer, ct)).Snapshot;
        if (!snapshot.Implementation.Operations.Contains(operation))
            throw Unavailable("store_tool_not_supported");
        if (snapshot.Implementation.Extension is not { } exact)
        {
            if (reads is not null && StoreReadTool.LocalDefinition(operation, snapshot.Implementation.Operations) is { } definition
                && (snapshot.StoreType == StoreProfileImplementationResolver.Local || snapshot.StoreType == StoreProfileImplementationResolver.RetirableLocal))
                return await DescribeCoreReadAsync(profile, operation, definition, consumer, approvedToolScope, ct);
            throw Unavailable("store_tool_not_supported");
        }
        var storage = await storages.ResolveAsync(snapshot.Storage, consumer, ct);
        var (_, backend, manifest) = await implementations.DiscoverBackendAsync(storage, ct);
        var type = manifest?.Contributions.StoreTypes?.SingleOrDefault(item => item.Id == snapshot.StoreType.ContributionId)?
            .Versions.SingleOrDefault(version => version.Version == snapshot.StoreType.Version);
        if (type is null || type.Deprecated || AepStoreTypeProtocol.Digest(type) != snapshot.StoreType.Digest
            || backend.Contribution != exact || !type.Supports(new(exact.ContributionId, exact.Version, exact.Digest)))
            throw Unavailable("store_tool_provider_stale");
        var mapping = operation.Profile is { } profileName
            ? type.FindOperation(profileName, operation.ProfileVersion!, operation.Operation)
            : type.NativeOperations.SingleOrDefault(item => item.Operation == operation.Operation);
        if (mapping is null || mapping.ProtectedInputs.Any(input => input is not { Role: "target", Kind: StoreResourceKinds.Store }))
            throw Unavailable("store_tool_mapping_unavailable");
        var contributions = (manifest!.Contributions.Tools ?? []).Where(item => item.Mcp == mapping.Mcp).Take(2).ToArray();
        if (contributions.Length == 0 && reads is not null && operation == StoreReadTool.DocumentQuery
            && manifest.Extension.Id == "agentstration.extensions.postgresql" && exact.ContributionId == "postgresql.jsonb"
            && AscSchemas.MatchesOperation(AscDocuments.Profile, operation.Operation, mapping.Input.Schema, mapping.Output.Schema)
            && reads.Value.SupportsDocumentQuery(snapshot, ct))
            return await DescribeCoreReadAsync(profile, operation, StoreReadTool.QueryDefinition, consumer, approvedToolScope, ct);
        if (contributions is not [var declared])
            throw Unavailable("store_tool_source_unavailable");
        var providerAddress = new ScopedResourceAddress(exact.Provider.ScopeRef, exact.Provider.Namespace, ToolResourceKinds.ToolProvider, exact.Provider.Name);
        var expectedExtension = new ResourceReference(exact.Provider.Name, exact.Provider.ScopeRef, exact.Provider.Namespace);
        var provider = (await resources.GetExactAsync<ToolProviderResource>(providerAddress, ct))?.Value;
        if (provider is null || !provider.Definition.Enabled || provider.Definition.ProviderType != ToolProviderType.Aep
            || provider.Definition.Aep?.Extension != expectedExtension)
            throw Unavailable("store_tool_source_unavailable");
        var toolAddress = new ScopedResourceAddress(exact.Provider.ScopeRef, exact.Provider.Namespace, ToolResourceKinds.Tool,
            ToolManagementService.ToolResourceName(provider.Name, declared.Id));
        var tool = (await resources.GetExactAsync<ToolResource>(toolAddress, ct))?.Value;
        if (tool is null || (requireEnabled && !tool.Definition.Enabled) || tool.Definition.Discovery?.Available != true || tool.Definition.ExternalId != declared.Id
            || tool.Definition.Provider != new ResourceReference(provider.Name, provider.ScopeRef, provider.Namespace)
            || tool.Definition.Schema is not { Output: { } output } schema || !JsonElement.DeepEquals(schema.Input, mapping.Input.Schema)
            || !JsonElement.DeepEquals(output, mapping.Output.Schema))
            throw Unavailable("store_tool_source_unavailable");
        await RequireUseAsync(tool, consumer.ConsumerScopeRef, ct);
        await RequireUseAsync(provider, consumer.ConsumerScopeRef, ct);
        return new(profile, operation, AepStoreTypeDescriptorValidator.DigestOperation(operation.Profile, mapping),
            BoundToolArguments.PublicSchema(mapping.Input.Schema, Inputs(mapping)), mapping, tool, provider);
    }

    private async Task<StoreToolContract> DescribeCoreReadAsync(StoreProfileVersionReference profile, StoreOperationRequirement operation,
        InternalMcpToolDefinition definition, StorageResolutionContext consumer, ResourceScopeRef? approvedToolScope, CancellationToken ct)
    {
        // An inherited offer pins the publisher's Core Tool. Authorize the consumer on that exact source.
        var scope = approvedToolScope ?? (consumer.ConsumerScopeRef.Kind == ResourceScopeKind.Workspace
            ? consumer.ConsumerScopeRef : ResourceScopeRef.Instance);
        var provider = (await resources.GetExactAsync<ToolProviderResource>(
            new(scope, ResourceNamespace.Default, ToolResourceKinds.ToolProvider, AgentstrationToolProvider.Name), ct))?.Value;
        var tool = (await resources.GetExactAsync<ToolResource>(new(scope, ResourceNamespace.Default, ToolResourceKinds.Tool,
            AgentstrationToolProvider.ToolResourceName(definition.Name)), ct))?.Value;
        var mapping = StoreReadTool.Mapping(operation, definition);
        if (provider?.Definition is not { Enabled: true, Mcp.Internal: true }
            || provider.Governance.ManagedBy is not { Kind: ResourceManagementAuthorityKind.Core, Reference: "tools.internal-mcp" }
            || tool?.Definition is not { Enabled: true, Discovery.Available: true, Schema: { Output: { } output } schema }
            || tool.Governance.ManagedBy is not { Kind: ResourceManagementAuthorityKind.Core, Reference: "tools.internal-mcp" }
            || tool.Definition.Provider != new ResourceReference(provider.Name, scope, ResourceNamespace.Default)
            || tool.Definition.ExternalId != definition.Name || !JsonElement.DeepEquals(schema.Input, mapping.Input.Schema)
            || !JsonElement.DeepEquals(output, mapping.Output.Schema))
            throw Unavailable("store_tool_source_unavailable");
        await RequireUseAsync(tool, consumer.ConsumerScopeRef, ct);
        await RequireUseAsync(provider, consumer.ConsumerScopeRef, ct);
        return new(profile, operation, AepStoreTypeDescriptorValidator.DigestOperation(operation.Profile, mapping),
            BoundToolArguments.PublicSchema(mapping.Input.Schema, Inputs(mapping)), mapping, tool, provider);
    }

    public async Task ValidateAsync(ToolExecutionContext context, CancellationToken cancellationToken) =>
        _ = await PrepareAsync(context, cancellationToken);

    internal async Task<StoreResource> ValidateRetainedAsync(RuntimeBoundToolExposure proof,
        RuntimeExecutionToolMaterial tool, string canonicalId, CancellationToken ct)
    {
        var store = await RequireReadyTargetAsync(proof, ct);
        var profile = new StoreProfileVersionReference(proof.Contract.Address, proof.Contract.Uid, proof.Contract.Digest);
        var operation = new StoreOperationRequirement(proof.Operation, proof.Profile, proof.ProfileVersion);
        var described = await DescribeAsync(profile, operation, new(proof.Scope, store.Address), tool.ScopeRef, ct);
        if (described.MappingDigest != proof.MappingDigest || described.Tool.Name != canonicalId
            || described.Tool.Uid != tool.Uid || described.Tool.Generation != tool.Generation
            || described.Provider.Uid != tool.ProviderUid || described.Provider.Generation != tool.ProviderGeneration)
            throw Unavailable("store_tool_evidence_changed");
        return store;
    }

    public async Task<JsonElement> InvokeAsync(ToolExecutionContext context, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        var (consumer, store, profile, described, arguments) = await PrepareAsync(context, cancellationToken);
        var storeRef = new BorrowedStoreReference(Exact(store), store.Uid);
        var now = clock.GetUtcNow();
        if (deadline <= now) throw Unavailable("store_tool_deadline_elapsed");
        // The remote call is bounded independently. Allow the provider lease to
        // expire before a Store can be retired if delivery was interrupted.
        var lease = new StoreUseLease(Guid.NewGuid(), now.AddMinutes(1));
        var continuation = context.BoundExposure?.AssignmentId is { } assignment && context.ScopeRef is { } executionScope
            ? new StoreUseLease(assignment, null) { ExecutionScope = executionScope } : null;
        await retirement.AcquireUseAsync(storeRef, consumer.ConsumerScopeRef, lease, continuation, cancellationToken);
        var completed = false;
        try
        {
            using var timeout = new CancellationTokenSource(deadline - now, clock);
            using var call = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
            JsonElement result;
            if (described.Provider.Definition.Mcp?.Internal == true)
            {
                var execute = reads?.Value ?? throw Unavailable("store_tool_not_supported");
                store = await RequireReadyTargetAsync(context.BoundExposure!, call.Token);
                result = await execute.InvokeAsync(described.Tool.Definition.ExternalId!, store, profile, consumer, arguments, lease.GrantUid, call.Token);
                StorageAscRemoteAdapter.ValidateNativePayload(result, described.Mapping.Output.Schema, described.Mapping.MaximumResultBytes, "invalid_result");
            }
            else
            {
                var target = await allocation.ReadReadyTargetAsync(await installation.ReadAsync(call.Token), store, profile, call.Token);
                var type = profile.StoreType;
                var operation = described.Operation;
                var operationUid = new Guid(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                    new { target.InstallationUid, target.StoreUid, context.BoundInvocationId, context.ToolCallId, operation })).AsSpan(0, 16));
                result = await remote.InvokeStoreOperationAsync(profile.Storage, consumer, new(type.ContributionId, type.Version, type.Digest),
                    target, operation.Operation, operation.Profile, operation.ProfileVersion, described.MappingDigest, arguments, call.Token, operationUid);
            }
            completed = true;
            return result;
        }
        finally
        {
            if (completed)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2), clock);
                try { await retirement.ReleaseUseAsync(storeRef, lease.GrantUid, cleanup.Token); }
                catch (Exception exception) when (exception is ResourceConcurrencyException or OperationCanceledException) { }
            }
        }
    }

    private async Task<(StorageResolutionContext Consumer, StoreResource Store, StoreProfileSnapshot Profile,
        StoreToolContract Contract, JsonElement Arguments)> PrepareAsync(ToolExecutionContext context, CancellationToken ct)
    {
        var proof = context.BoundExposure;
        if (proof is not { Kind: StoreResourceKinds.Store } || proof.Scope != (context.BoundConsumerScope ?? context.ScopeRef) || proof.RunId != context.RunId
            || proof.InvocationId != context.BoundInvocationId || proof.ParticipantId != context.BoundParticipantId
            || string.IsNullOrWhiteSpace(proof.ParticipantId) || proof.BindingUid == Guid.Empty || context.SecretInputs.Count != 0)
            throw Unavailable("store_tool_binding_invalid");
        var store = await RequireReadyTargetAsync(proof, ct);
        var adoption = new StoreProfileVersionReference(proof.Contract.Address, proof.Contract.Uid, proof.Contract.Digest);
        var consumer = new StorageResolutionContext(proof.Scope, context.AgentId is { } agent && Guid.TryParse(agent, out var identity)
            ? new ResourceAddress(ResourceNamespace.Default, "Agent", identity.ToString("N")) : store.Address);
        var operation = new StoreOperationRequirement(proof.Operation, proof.Profile, proof.ProfileVersion);
        var described = await DescribeAsync(adoption, operation, consumer, context.ToolScopeRef, ct);
        if (described.MappingDigest != proof.MappingDigest || described.Tool.Name != context.ToolId
            || described.Tool.Uid != context.ToolUid || described.Tool.Generation != context.ToolGeneration
            || described.Tool.ScopeRef != context.ToolScopeRef || described.Tool.Namespace != context.ToolNamespace
            || described.Provider.Name != context.ToolProviderId || described.Provider.Uid != context.ToolProviderUid
            || described.Provider.Generation != context.ToolProviderGeneration || described.Provider.ScopeRef != context.ToolProviderScopeRef
            || described.Provider.Namespace != context.ToolProviderNamespace || described.Tool.Definition.ExternalId != context.ExternalToolId)
            throw Unavailable("store_tool_evidence_changed");
        var roles = proof.Resources.ToDictionary(role => role.Key, role => new ToolBoundResource(role.Value.Address, role.Value.Uid), StringComparer.Ordinal);
        var arguments = BoundToolArguments.Bind(context.Arguments ?? JsonSerializer.SerializeToElement(new { }), described.Mapping.Input.Schema,
            Inputs(described.Mapping), roles);
        if (described.Provider.Definition.Mcp?.Internal == true)
            StorageAscRemoteAdapter.ValidateNativePayload(arguments, described.Mapping.Input.Schema, described.Mapping.MaximumArgumentBytes, "invalid_request");
        var profile = (await profiles.ResolveAsync(adoption, consumer, ct)).Snapshot;
        return (consumer, store, profile, described, arguments);
    }

    internal async Task<StoreResource> RequireReadyTargetAsync(RuntimeBoundToolExposure proof, CancellationToken ct)
    {
        if (!proof.Resources.TryGetValue("target", out var target) || target.Address.Kind != StoreResourceKinds.Store)
            throw Unavailable("store_tool_binding_invalid");
        var store = (await stores.GetAsync(target.Address.ScopeRef, target.Address.Namespace, target.Address.Name, ct)).Value;
        var adoption = new StoreProfileVersionReference(proof.Contract.Address, proof.Contract.Uid, proof.Contract.Digest);
        if (store.Uid != target.Uid || store.Definition.ProfileVersion != adoption || !store.Definition.Enabled
            || store.Status.ProvisioningState != ProvisioningState.Succeeded)
            throw Unavailable("store_tool_target_unavailable");
        await RequireUseAsync(store, proof.Scope, ct);
        return store;
    }

    private async Task RequireUseAsync(Resource resource, ResourceScopeRef consumer, CancellationToken ct)
    {
        var permission = await access.EvaluateAsync(new(resource.Uid, resource.ScopeRef!.Value, resource.Namespace, resource.Kind, resource.Generation),
            consumer, ResourceAccessAction.Use, ct);
        if (!permission.Allowed) throw Unavailable("store_tool_access_denied");
    }

    private static ToolResourceInput[] Inputs(AepStorageOperationBinding mapping) => mapping.ProtectedInputs
        .Select(input => new ToolResourceInput(input.InputPath, input.Role, input.Kind)).ToArray();

    private static ScopedResourceAddress Exact(Resource item) => new(item.ScopeRef!.Value, item.Namespace, item.Kind, item.Name);

    private static ToolResolutionException Unavailable(string code) =>
        new(code, "The exact, authorized Store Tool operation is unavailable.");
}
