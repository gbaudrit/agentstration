using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Secrets.Abstractions;
using Agentstration.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Agentstration.Tools.Mcp;

public interface IToolProviderEnvironmentResolver
{
    IReadOnlyDictionary<string, string?> Resolve(IReadOnlyDictionary<string, string> references);
}

public sealed class ConfigurationToolProviderEnvironmentResolver(IConfiguration configuration) : IToolProviderEnvironmentResolver
{
    public IReadOnlyDictionary<string, string?> Resolve(IReadOnlyDictionary<string, string> references)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var pair in references)
            values[pair.Key] = configuration[pair.Value] ?? throw new ToolResolutionException("secret_reference_unresolved", $"Configuration reference '{pair.Value}' for environment variable '{pair.Key}' is unavailable.");
        return values;
    }
}

public sealed class ToolProviderAdapter(
    IAepExtensionRegistrationResolver extensionRegistrations,
    IToolProviderEnvironmentResolver environments,
    IHttpMessageHandlerFactory httpMessageHandlerFactory,
    ILoggerFactory loggerFactory,
    AepMcpTransport? sharedAepTransport = null) : IToolProviderDiscovery, IExactAepToolDiscovery
{
    private readonly AepMcpTransport aepTransport = sharedAepTransport
        ?? new AepMcpTransport(httpMessageHandlerFactory, loggerFactory);

    public bool Supports(ToolProviderType providerType) => providerType is ToolProviderType.Aep or ToolProviderType.Mcp;

    public async Task<ExactAepToolDiscovery> DiscoverToolAsync(ToolProviderResource provider, AepToolDiscoveryInstallation installation,
        string contributionId, CancellationToken cancellationToken)
    {
        const int maximumPages = 8;
        const int maximumTools = 512;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var extension = await extensionRegistrations.ResolveAsync(provider, ct);
        var registration = extension.Registration;
        if (registration.ScopeRef != installation.Registration.ScopeRef || registration.Address != installation.Registration.Address
            || registration.Uid != installation.RegistrationUid || registration.Generation != installation.RegistrationGeneration
            || registration.ETag != installation.RegistrationETag || registration.Definition.ExpectedExtensionId != installation.ExtensionId
            || extension.AccessTokenProvider is null)
            throw new ToolResolutionException("extension_identity_mismatch", "The AEP Tool registration differs from the exact selected installation.");

        var manifest = await aepTransport.DiscoverAsync(extension, installation.ExtensionId, ct);
        if (manifest.Extension.Id != installation.ExtensionId || manifest.Extension.Version != installation.ExtensionVersion)
            throw new ToolResolutionException("extension_identity_mismatch", "The AEP Tool is advertised by a different extension release.");
        var contribution = manifest.Contributions.Tools?.SingleOrDefault(item => item.Id == contributionId)
            ?? throw new ToolResolutionException("aep_tool_unavailable", "The selected AEP Tool contribution is unavailable.");
        var server = manifest.Mcp?.Servers.SingleOrDefault(item => item.Id == contribution.Mcp.Server)
            ?? throw new ToolResolutionException("aep_tool_unavailable", "The selected AEP Tool server is unavailable.");
        await using var client = await ConnectHttpAsync(AepDescriptorValidator.ResolveMcpEndpoint(registration.Definition.Endpoint, server),
            server.Id, extension.AccessTokenProvider, ct);

        Tool? selected = null;
        string? cursor = null;
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var count = 0;
        for (var index = 0; index < maximumPages; index++)
        {
            var page = await client.ListToolsAsync(new ListToolsRequestParams { Cursor = cursor }, ct);
            count += page.Tools.Count;
            if (count > maximumTools) break;
            foreach (var tool in page.Tools.Where(item => item.Name == contribution.Mcp.Tool))
            {
                if (selected is not null)
                    throw new ToolResolutionException("aep_tool_ambiguous", "The selected MCP Tool was advertised more than once.");
                selected = tool;
            }
            cursor = page.NextCursor;
            if (cursor is null)
            {
                if (selected is null)
                    throw new ToolResolutionException("aep_tool_unavailable", "The selected MCP Tool is unavailable.");
                var mapping = JsonSerializer.SerializeToUtf8Bytes(new { server, contribution.Mcp }, JsonSerializerOptions.Web);
                var digest = $"sha256:{Convert.ToHexStringLower(SHA256.HashData(mapping))}";
                var requiresStoreProfile = (manifest.Contributions.StoreTypes ?? []).SelectMany(type => type.Versions)
                    .Any(version => version.NativeOperations.Any(operation => operation.Mcp == contribution.Mcp)
                        || version.Profiles.Any(profile => profile.Operations.Any(operation => operation.Mcp == contribution.Mcp)));
                return new(new(contribution.Id, contribution.DisplayName, contribution.Description ?? selected.Description,
                    selected.InputSchema.Clone(), selected.OutputSchema?.Clone(), contribution.Metadata ?? new Dictionary<string, JsonElement>()), digest)
                {
                    RequiresStoreProfile = requiresStoreProfile
                };
            }
            if (cursor.Length > 1024 || !cursors.Add(cursor)) break;
        }
        throw new ToolResolutionException("aep_tool_discovery_limit", "The selected MCP Tool list did not complete within its bounds.");
    }

    public async Task<ToolProviderDiscoveryResult> DiscoverAsync(ToolProviderResource provider, CancellationToken cancellationToken)
    {
        if (provider.Definition.ProviderType == ToolProviderType.Mcp)
        {
            await using var client = await ConnectMcpAsync(provider, cancellationToken);
            return Result(await client.ListToolsAsync(cancellationToken: cancellationToken), client);
        }

        var (descriptor, extension) = await DiscoverAepAsync(provider, cancellationToken);
        var discovered = new List<DiscoveredToolDescriptor>();
        IReadOnlyDictionary<string, bool> capabilities = new Dictionary<string, bool>();
        IReadOnlyDictionary<string, string> serverMetadata = new Dictionary<string, string>();
        foreach (var server in descriptor.Mcp?.Servers ?? [])
        {
            await using var client = await ConnectHttpAsync(
                AepDescriptorValidator.ResolveMcpEndpoint(extension.Registration.Definition.Endpoint, server),
                server.Id,
                extension.AccessTokenProvider,
                cancellationToken);
            var tools = await client.ListToolsAsync(cancellationToken: cancellationToken);
            capabilities = Capabilities(client);
            serverMetadata = ServerMetadata(client);
            foreach (var contribution in (descriptor.Contributions.Tools ?? []).Where(value => value.Mcp.Server == server.Id))
            {
                var native = tools.FirstOrDefault(value => value.ProtocolTool.Name == contribution.Mcp.Tool)
                    ?? throw new ToolResolutionException("mcp_tool_not_found", $"AEP contribution '{contribution.Id}' maps to missing MCP tool '{contribution.Mcp.Tool}'.");
                discovered.Add(ToDescriptor(contribution.Id, contribution.DisplayName, contribution.Description ?? native.Description, native, contribution.Metadata));
            }
        }
        return new ToolProviderDiscoveryResult(discovered, capabilities, serverMetadata);
    }

    public async Task<IReadOnlyCollection<IAgentTool>> ResolveAsync(ToolProviderResource provider, IReadOnlyCollection<ToolResource> tools, CancellationToken cancellationToken)
    {
        if (provider.Definition.ProviderType == ToolProviderType.Mcp)
        {
            await using var client = await ConnectMcpAsync(provider, cancellationToken);
            var native = await client.ListToolsAsync(cancellationToken: cancellationToken);
            return tools.Select(tool => Wrap(tool, native.FirstOrDefault(value => value.ProtocolTool.Name == tool.Definition.ExternalId)
                ?? throw new ToolResolutionException("mcp_tool_not_found", $"Provider '{provider.Metadata.Name}' no longer exposes tool '{tool.Definition.ExternalId}'."))).ToArray();
        }

        var (descriptor, extension) = await DiscoverAepAsync(provider, cancellationToken);
        var result = new List<IAgentTool>();
        foreach (var group in tools.GroupBy(tool => (descriptor.Contributions.Tools ?? []).First(value => value.Id == tool.Definition.ExternalId).Mcp.Server, StringComparer.Ordinal))
        {
            var server = descriptor.Mcp!.Servers.First(value => value.Id == group.Key);
            await using var client = await ConnectHttpAsync(
                AepDescriptorValidator.ResolveMcpEndpoint(extension.Registration.Definition.Endpoint, server),
                server.Id,
                extension.AccessTokenProvider,
                cancellationToken);
            var native = await client.ListToolsAsync(cancellationToken: cancellationToken);
            foreach (var tool in group)
            {
                var mapping = descriptor.Contributions.Tools!.First(value => value.Id == tool.Definition.ExternalId);
                result.Add(Wrap(tool, native.FirstOrDefault(value => value.ProtocolTool.Name == mapping.Mcp.Tool)
                    ?? throw new ToolResolutionException("mcp_tool_not_found", $"AEP contribution '{mapping.Id}' maps to missing MCP tool '{mapping.Mcp.Tool}'.")));
            }
        }
        return result;
    }

    private async Task<(AepManifest Descriptor, ResolvedAepExtension Extension)> DiscoverAepAsync(ToolProviderResource provider, CancellationToken cancellationToken)
    {
        var extension = await extensionRegistrations.ResolveAsync(provider, cancellationToken);
        var extensionId = extension.Registration.Definition.ExpectedExtensionId!;
        AepManifest descriptor;
        try
        {
            descriptor = await aepTransport.DiscoverAsync(extension, extensionId, cancellationToken);
        }
        catch (AepProtocolException exception) when (exception.Code == "aep_descriptor_invalid")
        {
            throw new ToolResolutionException(exception.Code, exception.Message, exception);
        }
        if (descriptor.Extension.Id != extensionId) throw new ToolResolutionException("extension_identity_mismatch", $"Expected extension '{extensionId}' but discovered '{descriptor.Extension.Id}'.");
        return (descriptor, extension);
    }

    private Task<McpClient> ConnectMcpAsync(ToolProviderResource provider, CancellationToken cancellationToken, bool governedInvocation = false)
    {
        var mcp = provider.Definition.Mcp!;
        if (mcp.Transport == McpToolProviderTransport.StreamableHttp)
            return ConnectHttpAsync(mcp.Endpoint!, provider.Metadata.Name, null, cancellationToken, governedInvocation);
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = provider.Metadata.Name,
            Command = mcp.Command!,
            Arguments = [.. mcp.Arguments],
            WorkingDirectory = mcp.WorkingDirectory,
            InheritEnvironmentVariables = true,
            EnvironmentVariables = environments.Resolve(mcp.EnvironmentReferences).ToDictionary()
        }, loggerFactory);
        return McpClient.CreateAsync(transport, loggerFactory: loggerFactory, cancellationToken: cancellationToken);
    }

    private Task<McpClient> ConnectHttpAsync(
        Uri endpoint,
        string name,
        IAepAccessTokenProvider? accessTokenProvider,
        CancellationToken cancellationToken,
        bool governedInvocation = false)
    {
        return aepTransport.ConnectAsync(endpoint, name, accessTokenProvider, cancellationToken,
            transportTimeout: governedInvocation ? Timeout.InfiniteTimeSpan : null);
    }

    private static ToolProviderDiscoveryResult Result(IList<McpClientTool> tools, McpClient client) =>
        new(tools.Select(tool => ToDescriptor(tool.ProtocolTool.Name, tool.Title ?? tool.Name, tool.Description, tool, null)).ToArray(), Capabilities(client), ServerMetadata(client));

    private static DiscoveredToolDescriptor ToDescriptor(string id, string displayName, string? description, McpClientTool tool, IReadOnlyDictionary<string, JsonElement>? metadata) =>
        new(id, displayName, description, tool.JsonSchema.Clone(), tool.ReturnJsonSchema?.Clone(), metadata ?? new Dictionary<string, JsonElement>());

    private static IReadOnlyDictionary<string, bool> Capabilities(McpClient client) => new Dictionary<string, bool>
    {
        ["tools"] = client.ServerCapabilities.Tools is not null,
        ["resources"] = client.ServerCapabilities.Resources is not null,
        ["prompts"] = client.ServerCapabilities.Prompts is not null
    };

    private static IReadOnlyDictionary<string, string> ServerMetadata(McpClient client) => new Dictionary<string, string>
    {
        ["name"] = client.ServerInfo.Name,
        ["version"] = client.ServerInfo.Version
    };

    private static IAgentTool Wrap(ToolResource resource, McpClientTool native)
    {
        if (!string.IsNullOrWhiteSpace(resource.Definition.Description)) native = native.WithDescription(resource.Definition.Description);
        return new McpAgentTool(
            resource.Metadata.Name,
            native.Name,
            resource.Definition.Description ?? native.Description,
            resource.Definition.Provider?.Name,
            resource.Namespace,
            resource.Definition.Provider?.Namespace ?? resource.Namespace,
            resource.Definition.ExternalId,
            native.JsonSchema.Clone(),
            native.ReturnJsonSchema?.Clone(),
            resource.Definition.RequiresApproval);
    }

    public async ValueTask<JsonElement?> InvokeAsync(
        ToolProviderResource provider,
        ToolResource tool,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpClient client;
        string externalId;
        if (provider.Definition.ProviderType == ToolProviderType.Mcp)
        {
            client = await ConnectMcpAsync(provider, cancellationToken, governedInvocation: true);
            externalId = tool.Definition.ExternalId
                ?? throw new ToolResolutionException("tool_mapping_invalid", $"Tool resource '{tool.Metadata.Name}' has no external Tool identity.");
        }
        else
        {
            var (descriptor, extension) = await DiscoverAepAsync(provider, cancellationToken);
            var mapping = (descriptor.Contributions.Tools ?? []).FirstOrDefault(value => value.Id == tool.Definition.ExternalId)
                ?? throw new ToolResolutionException("aep_tool_not_found", $"AEP contribution '{tool.Definition.ExternalId}' was not found.");
            if ((descriptor.Contributions.StoreTypes ?? []).SelectMany(type => type.Versions)
                .SelectMany(version => version.NativeOperations.Concat(version.Profiles.SelectMany(profile => profile.Operations)))
                .Any(operation => operation.Mcp == mapping.Mcp))
                throw new ToolResolutionException("store_tool_binding_required", "This Store operation requires an admitted Store binding.");
            var server = descriptor.Mcp?.Servers.FirstOrDefault(value => value.Id == mapping.Mcp.Server)
                ?? throw new ToolResolutionException("aep_mcp_server_not_found", $"AEP MCP server '{mapping.Mcp.Server}' was not found.");
            client = await ConnectHttpAsync(
                AepDescriptorValidator.ResolveMcpEndpoint(extension.Registration.Definition.Endpoint, server),
                server.Id,
                extension.AccessTokenProvider,
                cancellationToken, governedInvocation: true);
            externalId = mapping.Mcp.Tool;
        }

        await using (client)
        {
            var native = (await client.ListToolsAsync(cancellationToken: cancellationToken))
                .FirstOrDefault(value => value.ProtocolTool.Name == externalId)
                ?? throw new ToolResolutionException("mcp_tool_not_found", $"Provider '{provider.Metadata.Name}' no longer exposes tool '{externalId}'.");
            var values = arguments is { ValueKind: JsonValueKind.Object }
                ? arguments.Value.EnumerateObject().ToDictionary(value => value.Name, value => (object?)value.Value.Clone(), StringComparer.Ordinal)
                : new Dictionary<string, object?>();
            JsonElement result;
            try
            {
                result = JsonSerializer.SerializeToElement(
                    await native.InvokeAsync(new Microsoft.Extensions.AI.AIFunctionArguments(values), cancellationToken));
            }
            catch (HttpRequestException exception) when ((int?)exception.StatusCode == 499 && cancellationToken.IsCancellationRequested)
            {
                // Streamable HTTP can return the server's cancellation response before the client observes its cancelled token.
                throw new OperationCanceledException("The governed Tool invocation was cancelled.", exception, cancellationToken);
            }
            if (result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("isError", out var isError)
                && isError.ValueKind == JsonValueKind.True)
                throw new ToolResolutionException("mcp_tool_failed", McpErrorMessage(result));
            return result;
        }
    }

    private static string McpErrorMessage(JsonElement result)
    {
        if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("text", out var text)
                    && text.ValueKind == JsonValueKind.String
                    && text.GetString() is { Length: > 0 } message)
                    return message[..Math.Min(message.Length, 512)];
            }
        }
        return "The MCP Tool reported an execution failure.";
    }
}

public sealed class McpToolCatalog(IResourceStore store, ToolProviderAdapter providers) : IToolCatalog
{
    public async ValueTask<IReadOnlyCollection<IAgentTool>> ResolveAsync(IEnumerable<string> toolIds, CancellationToken cancellationToken = default)
    {
        var resources = new List<ToolResource>();
        foreach (var id in toolIds.Distinct(StringComparer.Ordinal))
        {
            var identity = ToolResourceIdentity.ParseCatalogId(id);
            var tool = await store.GetAsync<ToolResource>(new ResourceKey(ToolResourceKinds.Tool, identity.Name, identity.Namespace), cancellationToken) ?? throw new ToolResolutionException("tool_not_found", $"Tool resource '{id}' was not found.");
            if (!tool.Value.Definition.Enabled) throw new ToolResolutionException("tool_disabled", $"Tool resource '{id}' is disabled.");
            if (tool.Value.Definition.Discovery?.Available != true) throw new ToolResolutionException("tool_unavailable", $"Tool resource '{id}' is no longer available from its provider.");
            if (tool.Value.Definition.Provider is null) throw new ToolResolutionException("tool_mapping_invalid", $"Tool resource '{id}' has no ToolProvider mapping.");
            resources.Add(tool.Value);
        }

        return await ResolveAsync(resources, cancellationToken);
    }

    public async ValueTask<IReadOnlyCollection<IAgentTool>> ResolveAsync(
        IEnumerable<RuntimeToolReference> tools,
        CancellationToken cancellationToken = default)
    {
        var resources = new List<ToolResource>();
        foreach (var reference in tools.DistinctBy(value => value.Uid))
        {
            var tool = await store.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(
                reference.ScopeRef, reference.Namespace, ToolResourceKinds.Tool,
                ToolResourceIdentity.ParseCatalogId(reference.Id).Name), cancellationToken)
                ?? throw new ToolResolutionException("tool_not_found", $"Tool resource '{reference.Id}' was not found.");
            if (tool.Value.Uid != reference.Uid || tool.Value.Generation != reference.Generation)
                throw new ToolResolutionException("tool_stale", $"Tool resource '{reference.Id}' no longer matches the Agent revision.");
            if (!tool.Value.Definition.Enabled) throw new ToolResolutionException("tool_disabled", $"Tool resource '{reference.Id}' is disabled.");
            if (tool.Value.Definition.Discovery?.Available != true) throw new ToolResolutionException("tool_unavailable", $"Tool resource '{reference.Id}' is no longer available from its provider.");
            if (tool.Value.Definition.Provider is null) throw new ToolResolutionException("tool_mapping_invalid", $"Tool resource '{reference.Id}' has no ToolProvider mapping.");
            resources.Add(tool.Value);
        }

        return await ResolveAsync(resources, cancellationToken);
    }

    private async ValueTask<IReadOnlyCollection<IAgentTool>> ResolveAsync(
        IReadOnlyCollection<ToolResource> resources,
        CancellationToken cancellationToken)
    {
        var mappings = new List<(ToolResource Tool, ToolProviderResource Provider)>();
        foreach (var tool in resources)
        {
            var providerReference = tool.Definition.Provider!;
            var providerAddress = providerReference.Resolve(tool.Namespace, ToolResourceKinds.ToolProvider);
            var provider = providerReference.ScopeRef is { } providerScopeRef
                ? await store.GetExactAsync<ToolProviderResource>(ScopedResourceAddress.Create(
                    providerScopeRef, providerAddress.Namespace, ToolResourceKinds.ToolProvider,
                    providerAddress.Name), cancellationToken)
                : await store.GetAsync<ToolProviderResource>(new ResourceKey(
                    ToolResourceKinds.ToolProvider, providerAddress.Name, providerAddress.Namespace), cancellationToken);
            if (provider is null) throw new ToolResolutionException("tool_provider_not_found", $"ToolProvider '{providerAddress.Name}' was not found.");
            if (!provider.Value.Definition.Enabled) throw new ToolResolutionException("tool_provider_disabled", $"ToolProvider '{provider.Value.Metadata.Name}' is disabled.");
            mappings.Add((tool, provider.Value));
        }

        var resolved = new List<IAgentTool>();
        foreach (var group in mappings.GroupBy(value => value.Provider.Uid))
        {
            var provider = group.First().Provider;
            if (provider.Definition.Mcp?.Internal == true)
                resolved.AddRange(group.Select(value => Tool(value.Tool, provider)));
            else
                resolved.AddRange((await providers.ResolveAsync(provider, group.Select(value => value.Tool).ToArray(), cancellationToken))
                    .Select(value => new ExactAgentTool(value, group.Single(mapping =>
                        mapping.Tool.Name == value.Id && mapping.Tool.Namespace == value.Namespace).Tool, provider)));
        }
        return resolved;
    }

    private static IAgentTool Tool(ToolResource resource, ToolProviderResource provider) => new McpAgentTool(
        resource.Name,
        resource.Definition.ExternalId ?? resource.Name,
        resource.Definition.Description,
        resource.Definition.Provider?.Name,
        resource.Namespace,
        resource.Definition.Provider?.Namespace ?? resource.Namespace,
        resource.Definition.ExternalId,
        resource.Definition.Schema?.Input ?? JsonSerializer.SerializeToElement(new { type = "object" }),
        resource.Definition.Schema?.Output,
        resource.Definition.RequiresApproval)
    {
        ScopeRef = resource.ScopeRef,
        Uid = resource.Uid,
        Generation = resource.Generation,
        ProviderScopeRef = provider.ScopeRef,
        ProviderUid = provider.Uid,
        ProviderGeneration = provider.Generation,
        Execution = McpAgentTool.ExecutionPolicy(resource.Definition.Execution)
    };
}

internal sealed record McpAgentTool(
    string Id,
    string Name,
    string? Description,
    string? ProviderId,
    ResourceNamespace? Namespace,
    ResourceNamespace? ProviderNamespace,
    string? ExternalId,
    JsonElement InputSchema,
    JsonElement? OutputSchema,
    bool RequiresApproval) : IAgentTool
{
    public ResourceScopeRef? ScopeRef { get; init; }
    public Guid? Uid { get; init; }
    public long? Generation { get; init; }
    public ResourceScopeRef? ProviderScopeRef { get; init; }
    public Guid? ProviderUid { get; init; }
    public long? ProviderGeneration { get; init; }
    public RuntimeToolExecutionPolicy? Execution { get; init; }

    internal static RuntimeToolExecutionPolicy ExecutionPolicy(ToolExecutionPolicy policy) =>
        new(policy.Mode == ToolExecutionMode.Deferred, policy.AttemptTimeout, policy.TotalTimeout)
        { ModelCorrection = policy.ModelCorrection, TechnicalRetry = policy.TechnicalRetry };
}

internal sealed record ExactAgentTool(IAgentTool Inner, ToolResource Tool, ToolProviderResource Provider) : IAgentTool
{
    public string Id => Inner.Id;
    public string Name => Inner.Name;
    public string? Description => Inner.Description;
    public string? ProviderId => Inner.ProviderId;
    public ResourceNamespace? Namespace => Inner.Namespace;
    public ResourceNamespace? ProviderNamespace => Inner.ProviderNamespace;
    public string? ExternalId => Inner.ExternalId;
    public JsonElement InputSchema => Inner.InputSchema;
    public JsonElement? OutputSchema => Inner.OutputSchema;
    public bool RequiresApproval => Inner.RequiresApproval;
    public RuntimeToolExecutionPolicy Execution => McpAgentTool.ExecutionPolicy(Tool.Definition.Execution);
    public ResourceScopeRef? ScopeRef => Tool.ScopeRef;
    public Guid? Uid => Tool.Uid;
    public long? Generation => Tool.Generation;
    public ResourceScopeRef? ProviderScopeRef => Provider.ScopeRef;
    public Guid? ProviderUid => Provider.Uid;
    public long? ProviderGeneration => Provider.Generation;
}

public sealed class McpToolInvoker(
    IResourceStore store,
    ToolProviderAdapter providers,
    IRequestContextScopeFactory? requestScopes = null,
    Lazy<IToolDefinitionExecutor>? internalTools = null,
    Lazy<IEnumerable<IInternalMcpToolHandler>>? builtInTools = null,
    ICurrentRequestContext? requestContext = null,
    Lazy<ISecretInputResolver>? secretInputs = null,
    AepMcpTransport? aepTransport = null,
    TimeProvider? timeProvider = null,
    IRuntimeBoundToolInvoker? boundTools = null,
    Lazy<IRuntimeKnowledgeToolAcquisition>? knowledgeAcquisition = null) : IToolInvoker
{
    public async ValueTask<JsonElement?> InvokeAsync(ToolExecutionContext context, CancellationToken cancellationToken = default) =>
        (await InvokeDetailedAsync(context, cancellationToken)).Output;

    public async ValueTask ValidateAsync(ToolExecutionContext context, CancellationToken cancellationToken = default)
    {
        using var discovery = aepTransport?.BeginDiscoveryOperation(cancellationToken);
        var (tool, provider) = await ResolveAsync(context, cancellationToken);
        if (context.BoundExposure is not null)
        {
            await BoundTools().ValidateAsync(context, cancellationToken);
            return;
        }
        using var resolved = await ResolveInputsAsync(context, cancellationToken);
        await ValidateInputsAsync(tool, provider, context, resolved.Value, cancellationToken);
    }

    private async ValueTask ValidateInputsAsync(ToolResource tool, ToolProviderResource provider, ToolExecutionContext context,
        JsonElement arguments, CancellationToken cancellationToken)
    {
        ToolInputSchemaValidator.Validate(tool.Definition.Schema?.Input, arguments);
        var externalId = tool.Definition.ExternalId ?? tool.Name;
        if (provider.Definition.Mcp?.Internal == true && internalTools is not null
            && builtInTools?.Value.Any(value => value.Definition.Name == externalId) != true)
        {
            if (context.TenantId is not { } tenant || context.WorkspaceId is not { } workspace || context.PrincipalId is not { } principal)
                throw new ToolResolutionException("tool_execution_scope_required", "Trusted execution scope is required.");
            _ = await internalTools.Value.SimulateAsync(new(tenant, workspace, principal, tool.Namespace, externalId,
                context.ToolCallId, context.CorrelationId, context.Arguments ?? JsonSerializer.SerializeToElement(new { }),
                CallerKind(context), ExecutionContext: InvocationContext(context))
            { DefinitionScopeRef = tool.ScopeRef }, cancellationToken);
        }
    }

    public async ValueTask<ToolInvocationResult> InvokeDetailedAsync(ToolExecutionContext context, CancellationToken cancellationToken = default)
    {
        using var discovery = aepTransport?.BeginDiscoveryOperation(cancellationToken);
        try { return await InvokeCoreAsync(context, cancellationToken); }
        catch (Exception exception) when (exception is not OperationCanceledException && context.SecretInputs.Count > 0)
        {
            var code = exception switch
            {
                ToolDefinitionInvocationException invocation => invocation.Code,
                ToolResolutionException resolution => resolution.Code,
                ToolExecutionDeniedException denied => denied.Code,
                ToolInputValidationException => "tool_definition_binding_invalid",
                _ => "tool_definition_execution_failed"
            };
            throw new ToolDefinitionInvocationException(code, "The Tool invocation with protected inputs could not be completed.");
        }
    }

    private async ValueTask<ToolInvocationResult> InvokeCoreAsync(ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var admittedAt = clock.GetTimestamp();
        var (tool, provider) = await ResolveAsync(context, cancellationToken);
        var policy = tool.Definition.Execution;
        if (policy.Mode == ToolExecutionMode.Deferred && (!context.UsesAuthorityAttemptBudget || context.InvocationOwner is null))
            throw new ToolResolutionException("deferred_tool_admission_required", "This published Tool requires durable dispatch.");

        if (context.UsesAuthorityAttemptBudget && context.InvocationOwner is { } owner)
            return await ExecuteAuthorizedAsync(tool, provider, context, owner.ExpiresAt, cancellationToken);

        return await policy.ExecuteWithinBudgetAsync(clock, admittedAt, context.RunDeadline,
            (deadline, token) => ExecuteAuthorizedAsync(tool, provider, context, deadline, token), cancellationToken);
    }

    private async ValueTask<ToolInvocationResult> ExecuteAuthorizedAsync(ToolResource tool, ToolProviderResource provider,
        ToolExecutionContext context, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.BoundExposure is not null)
            return new ToolInvocationResult(await BoundTools().InvokeAsync(context, deadline, cancellationToken), null);
        using var resolved = await ResolveInputsAsync(context, cancellationToken);
        if (context.KnowledgeDataSource is not null)
        {
            if (!context.UsesAuthorityAttemptBudget || knowledgeAcquisition is null || provider.Definition.Mcp?.Internal != true
                || context.TenantId is null || context.WorkspaceId is null || context.PrincipalId is null)
                throw new ToolDefinitionInvocationException("knowledge_acquisition_unavailable", "The Knowledge Tool requires governed acquisition dispatch.");
            await ValidateInputsAsync(tool, provider, context, resolved.Value, cancellationToken);
            if (context.KnowledgeDataSource.Operation == "acquire")
                return new ToolInvocationResult(resolved.Protect(await knowledgeAcquisition.Value.AcquireAsync(context, cancellationToken)), null);
            if (context.KnowledgeDataSource.SnapshotRelease is null)
                await knowledgeAcquisition.Value.PrepareAsync(context, cancellationToken);
        }
        else ToolInputSchemaValidator.Validate(tool.Definition.Schema?.Input, resolved.Value);
        if (provider.Definition.Mcp?.Internal == true)
        {
            if (context.TenantId is not { } tenantId || context.WorkspaceId is not { } workspaceId || context.PrincipalId is not { } principalId)
                throw new ToolResolutionException("tool_execution_scope_required", "An internal Tool invocation requires trusted Tenant, Workspace, and Principal scope.");
            var externalId = tool.Definition.ExternalId ?? tool.Name;
            var callerKind = CallerKind(context);
            var callerId = context.AgentId is not null ? $"agent:{context.AgentId}" : context.RunId is not null ? $"flow:{context.RunId}" : context.OwnerKind == ToolExecutionOwnerKind.Console ? $"console:{principalId:D}" : null;
            var builtIn = builtInTools?.Value.SingleOrDefault(value => string.Equals(value.Definition.Name, externalId, StringComparison.Ordinal));
            if (builtIn is not null)
                return new ToolInvocationResult(resolved.Protect(await builtIn.ExecuteAsync(new InternalMcpToolInvocation(
                    tenantId,
                    workspaceId,
                    principalId,
                    context.ToolCallId,
                    context.CorrelationId,
                    resolved.Value,
                    callerKind,
                    callerId,
                    context.RunId,
                    context.FlowStepId)
                {
                    ExposedTools = context.ExposedTools,
                    CallerDisplayName = context.AgentName,
                    QueryDispatch = context.QueryDispatch,
                    ContextPreparationId = context.ContextPreparationId,
                    ExecutionScopeRef = context.ScopeRef,
                    ExecutionInvocationId = context.InvocationId,
                    VerifiedOrigin = context.VerifiedOrigin
                }, cancellationToken)), null);
            if (internalTools is null) throw new ToolResolutionException("internal_tool_executor_unavailable", "The Agentstration ToolDefinition executor is unavailable.");
            var result = await internalTools.Value.ExecuteAsync(new ToolDefinitionInvocation(
                tenantId,
                workspaceId,
                principalId,
                tool.Namespace,
                externalId,
                context.ToolCallId,
                context.CorrelationId,
                context.Arguments ?? JsonSerializer.SerializeToElement(new { }),
                callerKind,
                callerId,
                InvocationContext(context) with { ExecutionDeadline = deadline })
            { DefinitionScopeRef = tool.ScopeRef }, cancellationToken);
            var receipt = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["correlationId"] = result.Receipt.CorrelationId
            };
            if (result.Receipt.FlowRunId is { } flowRunId) receipt["flowRunId"] = flowRunId;
            if (result.Receipt.WorkItemId is { } workItemId)
                receipt["workItemId"] = workItemId;
            if (result.Receipt.Relay is { } relay)
            {
                receipt["relay.publicationUid"] = relay.PublicationUid.ToString("D");
                receipt["relay.version"] = relay.RelayVersion;
                receipt["relay.sourceTool"] = relay.SourceToolName;
                receipt["relay.sourceScope"] = relay.SourceScopeRef.Value;
                receipt["relay.sourceUid"] = relay.SourceToolUid.ToString("D");
                receipt["relay.sourceGeneration"] = relay.SourceGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (relay.SourceVersion is { } sourceVersion) receipt["relay.sourceVersion"] = sourceVersion;
            }
            return new ToolInvocationResult(resolved.Protect(result.Output), receipt);
        }
        return new ToolInvocationResult(resolved.Protect(await providers.InvokeAsync(provider, tool, resolved.Value, cancellationToken)), null);
    }

    public async ValueTask<ToolInvocationResult> SimulateDetailedAsync(ToolExecutionContext context, CancellationToken cancellationToken = default)
    {
        if (context.BoundExposure is not null)
            throw new ToolResolutionException("bound_tool_simulation_unavailable", "A bound Tool requires admitted execution.");
        var (tool, provider) = await ResolveAsync(context, cancellationToken);
        var arguments = context.Arguments ?? JsonSerializer.SerializeToElement(new { });
        if (provider.Definition.Mcp?.Internal != true)
            return await InvokeCoreAsync(context, cancellationToken);
        using var resolved = await ResolveInputsAsync(context, cancellationToken);
        ToolInputSchemaValidator.Validate(tool.Definition.Schema?.Input, resolved.Value);
        if (context.TenantId is not { } tenantId || context.WorkspaceId is not { } workspaceId || context.PrincipalId is not { } principalId)
            throw new ToolResolutionException("tool_execution_scope_required", "An internal Tool invocation requires trusted Tenant, Workspace, and Principal scope.");
        var externalId = tool.Definition.ExternalId ?? tool.Name;
        var callerKind = CallerKind(context);
        var callerId = context.AgentId is not null ? $"agent:{context.AgentId}" : context.RunId is not null ? $"flow:{context.RunId}" : context.OwnerKind == ToolExecutionOwnerKind.Console ? $"console:{principalId:D}" : null;
        var invocation = new InternalMcpToolInvocation(tenantId, workspaceId, principalId, context.ToolCallId, context.CorrelationId,
            resolved.Value, callerKind, callerId, context.RunId, context.FlowStepId)
        { ExposedTools = context.ExposedTools, CallerDisplayName = context.AgentName, Simulation = true, VerifiedOrigin = context.VerifiedOrigin };
        var builtIn = builtInTools?.Value.SingleOrDefault(value => string.Equals(value.Definition.Name, externalId, StringComparison.Ordinal));
        if (builtIn is not null)
            return new ToolInvocationResult(resolved.Protect(await builtIn.ExecuteAsync(invocation, cancellationToken)), null);
        if (internalTools is null)
            throw new ToolResolutionException("internal_tool_executor_unavailable", "The Agentstration ToolDefinition executor is unavailable.");
        return new ToolInvocationResult(await internalTools.Value.SimulateAsync(new ToolDefinitionInvocation(
            tenantId, workspaceId, principalId, tool.Namespace, externalId, context.ToolCallId, context.CorrelationId,
            arguments, callerKind, callerId, InvocationContext(context))
        { DefinitionScopeRef = tool.ScopeRef }, cancellationToken), null);
    }

    private IRuntimeBoundToolInvoker BoundTools() => boundTools
        ?? throw new ToolResolutionException("bound_tool_unavailable", "The protected Tool operation is unavailable.");

    private Task<ResolvedSecretInputs> ResolveInputsAsync(ToolExecutionContext context, CancellationToken cancellationToken)
    {
        var arguments = context.Arguments ?? JsonSerializer.SerializeToElement(new { });
        if (secretInputs is not null) return secretInputs.Value.ResolveAsync(arguments, context.SecretInputs, cancellationToken);
        if (context.SecretInputs.Count > 0)
            throw new ToolResolutionException("secret_input_resolver_unavailable", "Protected input resolution is unavailable.");
        return Task.FromResult(new ResolvedSecretInputs(arguments, new Dictionary<string, string>()));
    }

    private async ValueTask<(ToolResource Tool, ToolProviderResource Provider)> ResolveAsync(
        ToolExecutionContext context,
        CancellationToken cancellationToken)
    {
        using var exactResolutionScope = ExactResolutionScope(context);
        var toolNamespace = context.ToolNamespace ?? default;
        var tool = context.ToolScopeRef is { } toolScopeRef
            ? await store.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(
                toolScopeRef, toolNamespace, ToolResourceKinds.Tool, context.ToolId), cancellationToken)
            : await store.GetAsync<ToolResource>(new ResourceKey(ToolResourceKinds.Tool, context.ToolId, toolNamespace), cancellationToken);
        if (tool is null)
            throw new ToolResolutionException("tool_not_found", $"Tool resource '{context.ToolId}' was not found.");
        if (context.ToolUid is { } toolUid && tool.Value.Uid != toolUid
            || context.ToolGeneration is { } toolGeneration && tool.Value.Generation != toolGeneration)
            throw new ToolResolutionException("tool_stale", $"Tool resource '{context.ToolId}' no longer matches the resolved execution material.");
        if (!tool.Value.Definition.Enabled) throw new ToolResolutionException("tool_disabled", $"Tool resource '{context.ToolId}' is disabled.");
        if (tool.Value.Definition.Discovery?.Available != true) throw new ToolResolutionException("tool_unavailable", $"Tool resource '{context.ToolId}' is no longer available from its provider.");
        var providerId = tool.Value.Definition.Provider?.Name
            ?? throw new ToolResolutionException("tool_mapping_invalid", $"Tool resource '{context.ToolId}' has no ToolProvider mapping.");
        if (context.ToolProviderId is not null && !string.Equals(context.ToolProviderId, providerId, StringComparison.Ordinal))
            throw new ToolResolutionException("tool_provider_mismatch", $"Tool resource '{context.ToolId}' no longer maps to provider '{context.ToolProviderId}'.");
        if (context.ExternalToolId is not null && !string.Equals(context.ExternalToolId, tool.Value.Definition.ExternalId, StringComparison.Ordinal))
            throw new ToolResolutionException("external_tool_mismatch", $"Tool resource '{context.ToolId}' no longer maps to external Tool '{context.ExternalToolId}'.");
        var providerNamespace = context.ToolProviderNamespace ?? default;
        var provider = context.ToolProviderScopeRef is { } providerScopeRef
            ? await store.GetExactAsync<ToolProviderResource>(ScopedResourceAddress.Create(
                providerScopeRef, providerNamespace, ToolResourceKinds.ToolProvider, providerId), cancellationToken)
            : await store.GetAsync<ToolProviderResource>(new ResourceKey(ToolResourceKinds.ToolProvider, providerId, providerNamespace), cancellationToken);
        if (provider is null)
            throw new ToolResolutionException("tool_provider_not_found", $"ToolProvider '{providerId}' was not found.");
        if (context.ToolProviderUid is { } providerUid && provider.Value.Uid != providerUid
            || context.ToolProviderGeneration is { } providerGeneration && provider.Value.Generation != providerGeneration)
            throw new ToolResolutionException("tool_provider_stale", $"ToolProvider '{providerId}' no longer matches the resolved execution material.");
        if (!provider.Value.Definition.Enabled) throw new ToolResolutionException("tool_provider_disabled", $"ToolProvider '{providerId}' is disabled.");
        return (tool.Value, provider.Value);
    }

    private IDisposable? ExactResolutionScope(ToolExecutionContext context)
    {
        if (requestScopes is null || context.ToolScopeRef is not { } scopeRef
            || context.PrincipalId is not { } principalId || context.ToolUid is null
            || context.ToolGeneration is null)
            return null;
        if (scopeRef.Kind == ResourceScopeKind.Workspace
            && requestContext is { AccessMode: ControlPlaneAccessMode.Instance or ControlPlaneAccessMode.TenantAdministration })
        {
            var current = requestContext.Current;
            if (current.PrincipalId == principalId && current.TenantId == context.TenantId
                && current.WorkspaceId == scopeRef.TargetId && current.WorkspaceId == context.WorkspaceId?.Value)
                return requestScopes.Push(current);
        }
        var operational = new RequestContext(
            principalId,
            context.TenantId ?? Guid.Empty,
            context.WorkspaceId?.Value ?? Guid.Empty);
        return scopeRef.Kind switch
        {
            ResourceScopeKind.Instance => requestScopes.PushInstance(operational),
            ResourceScopeKind.Tenant when scopeRef.TargetId == context.TenantId =>
                requestScopes.PushTenantAdministration(operational),
            _ => null
        };
    }

    private static ToolDefinitionInvocationContext InvocationContext(ToolExecutionContext context) => new(
        context.AgentId,
        context.AgentRevisionId,
        context.OwnerKind == ToolExecutionOwnerKind.RuntimeRun ? context.RunId : null,
        context.OwnerKind == ToolExecutionOwnerKind.FlowRun ? context.RunId : null,
        context.FlowStepId,
        context.InvocationId, context.AgentVersion, context.AgentGeneration, context.HasSensitiveArguments)
    {
        SecretInputs = context.SecretInputs,
        VerifiedOrigin = context.VerifiedOrigin,
        QueryDispatch = context.QueryDispatch,
        ContextPreparationId = context.ContextPreparationId,
        ExecutionScopeRef = context.ScopeRef ?? context.InvocationOwner?.AssignmentScope,
        TransientPayloads = context.TransientPayloads,
        ExposedTools = context.ExposedTools,
        InvocationOwner = context.InvocationOwner
    };

    private static ToolDefinitionCallerKind CallerKind(ToolExecutionContext context) => context.OwnerKind switch
    {
        ToolExecutionOwnerKind.Console => ToolDefinitionCallerKind.Console,
        ToolExecutionOwnerKind.Mcp => ToolDefinitionCallerKind.Mcp,
        ToolExecutionOwnerKind.FlowRun => ToolDefinitionCallerKind.Flow,
        _ when context.AgentId is not null => ToolDefinitionCallerKind.Agent,
        _ => ToolDefinitionCallerKind.Agent
    };
}

public sealed class ToolResolutionException(string code, string message, Exception? innerException = null) : Exception(message, innerException) { public string Code { get; } = code; }

public static class McpToolServiceCollectionExtensions
{
    internal const string AepClientName = "agentstration-aep-tools";
    internal const string AepMcpClientName = "agentstration-aep-mcp-tools";
    internal const string McpClientName = "agentstration-mcp-tools";
    public static IServiceCollection AddAgentstrationMcpTools(this IServiceCollection services)
    {
        services.TryAddSingleton<IConfiguration>(_ => new ConfigurationBuilder().Build());
        services.TryAddSingleton(new AepTransportSecurityOptions());
        services.AddHttpClient(AepClientName, client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(provider =>
                AepSecureHttpMessageHandler.Create(provider.GetRequiredService<AepTransportSecurityOptions>()));
        services.AddHttpClient(AepMcpClientName, client => client.Timeout = TimeSpan.FromSeconds(90))
            .ConfigurePrimaryHttpMessageHandler(provider =>
                AepSecureHttpMessageHandler.Create(provider.GetRequiredService<AepTransportSecurityOptions>()));
        services.AddHttpClient(McpClientName, client => client.Timeout = TimeSpan.FromSeconds(90))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton<IAepExtensionRegistrationResolver, ResourceAepExtensionRegistrationResolver>();
        services.AddSingleton<AepMcpTransport>();
        services.AddSingleton<IToolProviderEnvironmentResolver, ConfigurationToolProviderEnvironmentResolver>();
        services.AddSingleton<ToolProviderAdapter>();
        services.AddSingleton<ToolRunnerService>();
        services.AddSingleton<IToolProviderDiscovery>(provider => provider.GetRequiredService<ToolProviderAdapter>());
        services.AddSingleton<IToolCatalog, McpToolCatalog>();
        services.AddSingleton<IToolInvoker, McpToolInvoker>();
        return services;
    }
}
