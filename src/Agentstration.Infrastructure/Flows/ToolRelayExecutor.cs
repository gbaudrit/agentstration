using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Secrets.Abstractions;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;

namespace Agentstration.Infrastructure.Flows;

public sealed class ToolRelayExecutor(
    ToolDefinitionService definitions,
    IToolExecutionPipeline pipeline,
    IParameterResolver parameters,
    ICurrentRequestContext current)
{
    public async Task<ToolDefinitionInvocationResult> ExecuteAsync(ToolDefinitionResource definition,
        RelayToolDefinitionProperties relay, ToolDefinitionInvocation invocation, CancellationToken cancellationToken)
        => await ExecuteCoreAsync(definition, relay, invocation, false, cancellationToken);

    public Task<ToolDefinitionInvocationResult> SimulateAsync(ToolDefinitionResource definition,
        RelayToolDefinitionProperties relay, ToolDefinitionInvocation invocation, CancellationToken cancellationToken) =>
        ExecuteCoreAsync(definition, relay, invocation, true, cancellationToken);

    private async Task<ToolDefinitionInvocationResult> ExecuteCoreAsync(ToolDefinitionResource definition,
        RelayToolDefinitionProperties relay, ToolDefinitionInvocation invocation, bool simulate, CancellationToken cancellationToken)
    {
        if (current.AccessMode is not (ControlPlaneAccessMode.Workspace or ControlPlaneAccessMode.Instance or ControlPlaneAccessMode.TenantAdministration)
            || current.Current.TenantId == Guid.Empty || current.Current.WorkspaceId == Guid.Empty || current.Current.PrincipalId == Guid.Empty
            || current.Current.TenantId != invocation.TenantId
            || current.Current.WorkspaceId != invocation.WorkspaceId.Value || current.Current.PrincipalId != invocation.PrincipalId)
            throw Error("tool_definition_scope_mismatch", "A relay requires the current trusted invocation scope.");
        using var timeout = simulate ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        timeout?.CancelAfter(relay.Execution.AttemptTimeout);
        var token = timeout?.Token ?? cancellationToken;
        var sensitive = invocation.ExecutionContext?.HasSensitiveArguments == true || relay.Bindings.Any(binding =>
            binding is SecretToolArgumentBinding or SelectableToolArgumentBinding);
        try
        {
            ToolRelayArguments.ValidateCaller(invocation.Arguments, relay.Bindings, relay.InputEnvelope);
            var publication = await definitions.GetPublicationAsync(definition.Name, definition.Namespace,
                definition.ScopeRef!.Value, token)
                ?? throw Error("tool_definition_not_found", "The relay publication was not found.");
            var pinned = publication.Value.Source ?? throw Error("tool_definition_target_invalid", "The relay has no pinned source.");
            var source = await definitions.ResolveRelaySourceAsync(relay.Target, definition.ScopeRef.Value, token);
            if (source.Provider.Uid != pinned.Provider.Uid || source.Provider.Generation != pinned.Provider.Generation
                || source.Tool.Definition.ExternalId != pinned.Tool.Definition.ExternalId)
                throw Error("tool_definition_target_stale", "The source provider no longer matches its published revision.");
            var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            var protectedPaths = new HashSet<string>(StringComparer.Ordinal);
            var selectedParameters = new List<JsonElement>();
            var inherited = invocation.ExecutionContext?.SecretInputs ?? [];
            var references = inherited.ToList();
            foreach (var declared in relay.Bindings)
            {
                var choice = declared is SelectableToolArgumentBinding selection
                    ? ToolRelayArguments.Select(selection, invocation.Arguments, relay.InputEnvelope) : null;
                if (declared is SelectableToolArgumentBinding && choice is null) continue;
                var binding = choice is null ? declared : ToolRelayArguments.ToBinding(declared.Path, choice);
                switch (binding)
                {
                    case OmittedToolArgumentBinding:
                        break;
                    case LiteralToolArgumentBinding literal:
                        values[binding.Path] = literal.Value.Clone();
                        break;
                    case ParameterToolArgumentBinding parameter:
                        await VerifyIdentityAsync(ScopedResourceAddress.Create(parameter.Parameter.ScopeRef,
                            parameter.Parameter.Address.Namespace, parameter.Parameter.Address.Kind, parameter.Parameter.Address.Name), binding.Path, choice?.Alias);
                        var resolved = await parameters.ResolveAsync(parameter.Parameter,
                            new(definition.ScopeRef.Value, definition.Address), token)
                            ?? throw Error("tool_definition_binding_unavailable", "A bound Parameter is unavailable.");
                        values[binding.Path] = resolved.Value.Clone();
                        if (choice is not null) selectedParameters.Add(values[binding.Path]);
                        break;
                    case SecretToolArgumentBinding secret:
                        if (secret.Secret.ScopeRef is not { } secretScope)
                            throw Error("tool_definition_binding_invalid", "A Secret binding requires an exact scope.");
                        var identity = await VerifyIdentityAsync(ScopedResourceAddress.Create(secretScope, secret.Secret.Address.Namespace,
                            secret.Secret.Address.Kind, secret.Secret.Address.Name), binding.Path, choice?.Alias);
                        var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{publication.Value.Uid:D}:{binding.Path}:{identity:D}")));
                        var reference = new SecretInputReference(id, secret.Secret, identity, new(definition.ScopeRef.Value, definition.Address));
                        if (!references.Any(value => value.Id == id)) references.Add(reference);
                        values[binding.Path] = SecretInputs.Marker(id);
                        protectedPaths.Add(binding.Path);
                        break;
                }
            }
            // Public JSON cannot acquire authority merely by matching a newly created binding identifier.
            var introduced = references.Where(reference => !inherited.Any(value => value.Id == reference.Id)).ToArray();
            if (SecretInputs.ContainsReference(invocation.Arguments, introduced)
                || values.Any(value => !protectedPaths.Contains(value.Key) && SecretInputs.ContainsReference(value.Value, references)))
                throw Error("tool_definition_binding_invalid", "An untrusted value collides with a protected input reference.");
            var arguments = ToolRelayArguments.Reconstruct(invocation.Arguments, relay.Bindings, values, pinned.Tool.Definition.Schema!.Input, references, relay.InputEnvelope);
            var execution = invocation.ExecutionContext;
            var context = new ToolExecutionContext
            {
                OwnerKind = invocation.CallerKind == ToolDefinitionCallerKind.Console ? ToolExecutionOwnerKind.Console
                    : invocation.CallerKind == ToolDefinitionCallerKind.Mcp ? ToolExecutionOwnerKind.Mcp
                    : invocation.CallerKind == ToolDefinitionCallerKind.Flow ? ToolExecutionOwnerKind.FlowRun : ToolExecutionOwnerKind.RuntimeRun,
                ToolCallId = $"{invocation.CallId}:relay:{publication.Value.Uid:N}",
                InvocationId = $"{execution?.InvocationId ?? invocation.CallId}:relay:{publication.Value.Uid:N}",
                ToolId = pinned.Tool.Name,
                ToolNamespace = pinned.Tool.Namespace,
                ToolScopeRef = pinned.Tool.ScopeRef,
                ToolUid = pinned.Tool.Uid,
                ToolGeneration = pinned.Tool.Generation,
                ToolName = pinned.Tool.Definition.ExternalId ?? pinned.Tool.Name,
                ExternalToolId = pinned.Tool.Definition.ExternalId,
                ToolProviderId = pinned.Provider.Name,
                ToolProviderNamespace = pinned.Provider.Namespace,
                ToolProviderScopeRef = pinned.Provider.ScopeRef,
                ToolProviderUid = pinned.Provider.Uid,
                ToolProviderGeneration = pinned.Provider.Generation,
                TenantId = invocation.TenantId,
                WorkspaceId = invocation.WorkspaceId,
                PrincipalId = invocation.PrincipalId,
                RunId = execution?.RuntimeRunId ?? execution?.FlowRunId,
                ScopeRef = execution?.ExecutionScopeRef,
                RunDeadline = execution?.ExecutionDeadline,
                InvocationOwner = execution?.InvocationOwner,
                FlowStepId = execution?.FlowStepId,
                ExposedTools = execution?.ExposedTools,
                VerifiedOrigin = execution?.VerifiedOrigin,
                QueryDispatch = values.ContainsKey("/offer") && values.ContainsKey("/query") && values.ContainsKey("/contract")
                    ? (execution?.QueryDispatch ?? new RuntimeQueryDispatch(null, definition.ScopeRef, null, false)) with
                    {
                        Publication = publication.Value.Uid,
                        Name = publication.Value.DefinitionName,
                        Version = relay.Version
                    } : null,
                ContextPreparationId = execution?.ContextPreparationId,
                PersistResponse = execution?.ContextPreparationId is not null ? false : execution?.PersistResponse,
                AgentId = execution?.AgentId,
                AgentRevisionId = execution?.AgentRevisionId,
                AgentVersion = execution?.AgentVersion,
                AgentGeneration = execution?.AgentGeneration,
                CorrelationId = invocation.CorrelationId,
                PersistArguments = false,
                SecretInputs = references,
                TransientPayloads = execution?.TransientPayloads == true,
                HasSensitiveArguments = sensitive,
                Arguments = arguments
            };
            if (simulate)
            {
                await pipeline.ValidateAsync(context, token);
                return new(JsonSerializer.SerializeToElement(new { dryRun = true, inputAccepted = true }),
                    new(null, null, null, definition.Namespace, null, invocation.CorrelationId ?? invocation.CallId, false));
            }
            var result = await pipeline.ExecuteDetailedAsync(context, token);
            string? workItemId = null, flowRunId = null;
            result.Receipt?.TryGetValue("workItemId", out workItemId);
            result.Receipt?.TryGetValue("flowRunId", out flowRunId);
            var output = ProtectParameterEchoes(result.Output, selectedParameters, token);
            return new(output, new(workItemId, flowRunId, null, definition.Namespace, null,
                invocation.CorrelationId ?? invocation.CallId, false, Relay: new(publication.Value.Uid, relay.Version,
                    pinned.Tool.Name, pinned.Tool.ScopeRef!.Value, pinned.Tool.Uid, pinned.Tool.Generation, pinned.Tool.Definition.Version)));

            async Task<Guid> VerifyIdentityAsync(ScopedResourceAddress address, string path, string? alias)
            {
                var expected = publication.Value.BindingIdentities.SingleOrDefault(value => value.Path == path && value.Alias == alias);
                if (expected is null || await definitions.BindingIdentityAsync(address, token) != expected.Uid)
                    throw Error("tool_definition_binding_stale", "A bound resource was removed or replaced.");
                return expected.Uid;
            }
        }
        catch (ToolDefinitionValidationException exception) { throw Error(exception.Code, exception.Message); }
        catch (ParameterAccessDeniedException) { throw Error("tool_definition_binding_unavailable", "A bound Parameter is unavailable or unauthorized."); }
        catch (SecretResolutionException) { throw Error("tool_definition_binding_unavailable", "A bound Secret is unavailable or unauthorized."); }
        catch (ResourceScopeAccessDeniedException) { throw Error("tool_definition_scope_mismatch", "The source is outside the authorized execution scope."); }
        catch (ResourceReferenceOutsideScopeException) { throw Error("tool_definition_scope_mismatch", "The source is outside the authorized execution scope."); }
        catch (OperationCanceledException) when (timeout?.IsCancellationRequested == true && !cancellationToken.IsCancellationRequested)
        { throw Error("tool_definition_timed_out", "The relay exceeded its invocation timeout."); }
        catch (Exception exception) when (exception is not OperationCanceledException && sensitive)
        {
            var code = exception switch
            {
                ToolDefinitionInvocationException invocationError => invocationError.Code,
                ToolResolutionException resolutionError => resolutionError.Code,
                ToolExecutionDeniedException denied => denied.Code,
                ToolInputValidationException => "tool_definition_binding_invalid",
                _ => "tool_definition_execution_failed"
            };
            throw Error(code, "The Tool invocation with protected inputs could not be completed.");
        }
    }

    private static JsonElement? ProtectParameterEchoes(JsonElement? output, IReadOnlyList<JsonElement> selected,
        CancellationToken token)
    {
        if (output is not { } value || selected.Count == 0) return output;
        const string replacement = "[REDACTED]";
        var protectedValues = selected.SelectMany(Contents).ToArray();
        var fragments = protectedValues
            .Select(item => item.ValueKind switch
            {
                JsonValueKind.String => item.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => item.GetRawText(),
                _ => null
            })
            .OfType<string>().Where(text => text.Length > 0).Distinct(StringComparer.Ordinal)
            .OrderByDescending(text => text.Length).ToArray();
        var mask = JsonSerializer.SerializeToElement(replacement);
        return SecretInputs.Rewrite(value, item =>
        {
            token.ThrowIfCancellationRequested();
            if (protectedValues.Any(candidate => JsonElement.DeepEquals(candidate, item))) return mask;
            if (item.ValueKind == JsonValueKind.Object
                && item.EnumerateObject().Any(property => fragments.Any(fragment => property.Name.Contains(fragment, StringComparison.Ordinal))))
                return mask;
            if (item.ValueKind != JsonValueKind.String) return null;
            var text = item.GetString()!;
            foreach (var fragment in fragments)
                text = text.Replace(fragment, replacement, StringComparison.Ordinal);
            return JsonSerializer.SerializeToElement(text);
        });

        static IEnumerable<JsonElement> Contents(JsonElement item)
        {
            yield return item;
            if (item.ValueKind == JsonValueKind.Array)
                foreach (var child in item.EnumerateArray().SelectMany(Contents)) yield return child;
            if (item.ValueKind == JsonValueKind.Object)
                foreach (var child in item.EnumerateObject().SelectMany(property => Contents(property.Value))) yield return child;
        }
    }

    private static ToolDefinitionInvocationException Error(string code, string message) => new(code, message);
}
