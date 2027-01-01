using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.ModelProviders;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.Extensions.AI;

namespace Agentstration.Runtime.Tests;

public sealed partial class AgentFrameworkRuntimeFactoryTests
{
    private static readonly WorkspaceId TestWorkspaceId = new(Guid.Parse("22222222-2222-2222-2222-222222222222"));

    private static ExecutableAgentDefinition Definition(string agentKey = "sql-expert") => new()
    {
        AgentId = Guid.NewGuid(),
        AgentKey = agentKey,
        DisplayName = "SQL Expert",
        Description = "SQL specialist",
        AgentVersion = 1,
        EffectiveInstructions = "Focus on SQL Server.",
        ModelProfileName = "reasoning-default",
        RuntimeProfileName = "maf-builtin",
        EffectiveToolNames = [],
        MiddlewareIds = [],
        ContextProviderIds = [],
        Capabilities = [],
        Handler = "prompt-agent",
        DefinitionHash = "hash"
    };

    private sealed class RecordingAgentResolver(
        IReadOnlyCollection<string>? effectiveToolNames = null,
        Func<string, string>? instructions = null,
        Func<string, JsonElement?>? outputSchema = null) : IRuntimeAgentResolver
    {
        private readonly Dictionary<string, Guid> agentIds = new(StringComparer.Ordinal);
        public List<ResourceNamespace> ResolvedNamespaces { get; } = [];

        public Task<ResolvedRuntimeAgent> ResolveAsync(RuntimeAgentReference reference, CancellationToken cancellationToken) =>
            ResolveLatestAsync(reference.ResourceId, reference.Namespace, cancellationToken);

        public Task<ResolvedRuntimeAgent> ResolveLatestAsync(string resourceId, CancellationToken cancellationToken)
            => ResolveLatestAsync(resourceId, ResourceNamespace.Default, cancellationToken);

        public Task<ResolvedRuntimeAgent> ResolveLatestAsync(string resourceId, ResourceNamespace @namespace, CancellationToken cancellationToken)
        {
            ResolvedNamespaces.Add(@namespace);
            if (!agentIds.TryGetValue(resourceId, out var agentId))
            {
                agentId = Guid.NewGuid();
                agentIds.Add(resourceId, agentId);
            }
            var baseDefinition = Definition(resourceId);
            var definition = baseDefinition with
            {
                AgentId = agentId,
                EffectiveToolNames = effectiveToolNames ?? [],
                EffectiveInstructions = instructions?.Invoke(resourceId) ?? baseDefinition.EffectiveInstructions,
                OutputSchema = outputSchema?.Invoke(resourceId)
            };
            return Task.FromResult(new ResolvedRuntimeAgent(
                definition.AgentId,
                resourceId,
                1,
                $"deployment-{resourceId}",
                $"revision-{resourceId}",
                definition.RuntimeProfileName,
                definition.ModelProfileName,
                definition,
                true,
                "Ready",
                null));
        }
    }

    private sealed class RecordingToolExecutionPipeline(
        Func<ToolExecutionContext, CancellationToken, ValueTask<JsonElement?>>? execute = null) : IToolExecutionPipeline
    {
        public List<ToolExecutionContext> Contexts { get; } = [];

        public ValueTask<JsonElement?> ExecuteAsync(
            ToolExecutionContext context,
            CancellationToken cancellationToken = default)
        {
            Contexts.Add(context);
            return execute?.Invoke(context, cancellationToken)
                ?? ValueTask.FromResult<JsonElement?>(JsonSerializer.SerializeToElement("tool-result"));
        }
    }

    private sealed class RecordingResolver(IChatClient client) : IChatClientResolver
    {
        public string? RequestedProfile { get; private set; }
        public ResourceNamespace? RequestedNamespace { get; private set; }
        public IChatClient Client { get; set; } = client;
        public int ResolutionCount { get; private set; }

        public ValueTask<IChatClient> ResolveAsync(string modelProfileResourceId, CancellationToken cancellationToken = default)
        {
            RequestedProfile = modelProfileResourceId;
            ResolutionCount++;
            return ValueTask.FromResult(Client);
        }

        public ValueTask<IChatClient> ResolveAsync(
            ResourceNamespace @namespace,
            string modelProfileResourceId,
            CancellationToken cancellationToken = default)
        {
            RequestedNamespace = @namespace;
            return ResolveAsync(modelProfileResourceId, cancellationToken);
        }
    }

    private sealed class RecordingChatClient : IChatClient
    {
        public Func<int, IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse>? ResponseFactory { get; init; }
        public List<IReadOnlyList<ChatMessage>> Calls { get; } = [];
        public List<ChatOptions> CallOptions { get; } = [];
        public IReadOnlyList<ChatMessage> Messages { get; private set; } = [];
        public ChatOptions? Options { get; private set; }
        public ModelChatClientMetadata? Metadata { get; init; }
        public int StreamingCalls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Messages = messages.ToArray();
            Calls.Add(Messages);
            Options = options;
            CallOptions.Add(options ?? new ChatOptions());
            return Task.FromResult(ResponseFactory?.Invoke(Calls.Count, Messages, options)
                ?? new ChatResponse(new ChatMessage(ChatRole.Assistant, "OK")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamingCalls++;
            var response = await GetResponseAsync(messages, options, cancellationToken);
            foreach (var update in response.ToChatResponseUpdates()) yield return update;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => serviceType == typeof(ModelChatClientMetadata) ? Metadata : serviceType.IsInstanceOfType(this) ? this : null;
        public void Dispose() { }
    }
}
