using System.Text.Json;
using Agentstration.Asc.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.Server;

public sealed record AscStoreLifecycleRoute(string Operation, string ToolName, AscStoreLifecycleHandler Handler);

/// <summary>Use only on the protected lifecycle route. Authorization resolves a single operation and target.</summary>
public sealed class AscStoreLifecycleServer
{
    private readonly Dictionary<string, AscStoreLifecycleRoute> routes;
    private readonly Func<RequestContext<CallToolRequestParams>, CancellationToken, ValueTask<AscStoreLifecycleBinding>> authorize;
    private readonly TimeProvider clock;

    public AscStoreLifecycleServer(IEnumerable<AscStoreLifecycleRoute> routes,
        Func<RequestContext<CallToolRequestParams>, CancellationToken, ValueTask<AscStoreLifecycleBinding>> authorize,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(authorize);
        this.authorize = authorize;
        this.clock = clock ?? TimeProvider.System;
        this.routes = new(StringComparer.Ordinal);
        var operations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var route in routes)
        {
            AscValidation.Require(route is not null && AscStoreLifecycle.IsOperation(route.Operation)
                && route.Handler is not null && route.ToolName is { Length: > 0 and <= 128 }
                && route.ToolName.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
                && operations.Add(route.Operation) && this.routes.TryAdd(route.ToolName, route),
                "invalid_policy", "Invalid or ambiguous Store lifecycle mapping.");
        }

        AscValidation.Require(operations.Contains(AscStoreLifecycle.Ensure),
            "invalid_policy", "A Store lifecycle profile requires store.ensure.");
    }

    public IReadOnlyList<Tool> DescribeTools() => routes.Values.Select(route => new Tool
    {
        Name = route.ToolName,
        Description = $"Protected ASC lifecycle operation {route.Operation}.",
        InputSchema = AscSchemas.StoreLifecycleInput(route.Operation),
        OutputSchema = AscSchemas.StoreLifecycleOutput(route.Operation)
    }).ToArray();

    public async ValueTask<CallToolResult> CallToolAsync(RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var requestId = "unknown";
        try
        {
            var parameters = request.Params;
            AscValidation.Require(parameters is not null && routes.TryGetValue(parameters.Name, out _),
                "unsupported_operation", "Unknown Store lifecycle mapping.");
            var route = routes[parameters.Name];
            AscValidation.Require(parameters.Arguments is { Count: 1 } && parameters.Arguments.TryGetValue("requestId", out _),
                "invalid_request", "Lifecycle arguments must contain only a request identifier.");
            var id = parameters.Arguments["requestId"];
            AscValidation.Require(id.ValueKind == JsonValueKind.String && id.GetRawText().Length <= 770,
                "invalid_request", "Invalid lifecycle request identifier.");
            var value = id.GetString()!;
            AscValidation.RequestId(value);
            requestId = value;

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30), clock);
            using var call = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
            var binding = await authorize(request, call.Token);
            AscStoreLifecycle.ValidateBinding(binding, route.Operation, clock);
            var remaining = binding.ExpiresAt - clock.GetUtcNow();
            AscValidation.Require(remaining > TimeSpan.Zero, "forbidden", "The Store lifecycle grant has expired.");
            using var lease = new CancellationTokenSource(remaining, clock);
            using var effect = CancellationTokenSource.CreateLinkedTokenSource(lease.Token, call.Token);
            effect.Token.ThrowIfCancellationRequested();
            AscStoreLifecycleResult result;
            try
            {
                result = await route.Handler(binding, effect.Token);
                effect.Token.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (effect.IsCancellationRequested)
            {
                result = new(route.Operation == AscStoreLifecycle.Inspect
                    ? AscStoreLifecycleStatus.Unavailable : AscStoreLifecycleStatus.Uncertain);
            }
            catch (AscException)
            {
                result = new(route.Operation == AscStoreLifecycle.Inspect
                    ? AscStoreLifecycleStatus.Unavailable : AscStoreLifecycleStatus.Uncertain);
            }
            AscStoreLifecycle.ValidateResult(route.Operation, result);
            return Reply(new(AscContract.Version, requestId,
                new(route.Operation, binding.Target, binding.ExpectedConfigurationDigest, result)));
        }
        catch (AscException ex)
        {
            // Protected configuration and locators can appear in provider diagnostics.
            return Reply(new(AscContract.Version, requestId, Error: new(ex.Code, "Store lifecycle request failed.")));
        }
        catch (OperationCanceledException)
        {
            return Reply(new(AscContract.Version, requestId, Error: new("cancelled", "Store lifecycle request was cancelled.")));
        }
    }

    private static CallToolResult Reply(AscReply<AscStoreLifecycleReceipt> reply) =>
        new() { IsError = reply.Error is not null, StructuredContent = JsonSerializer.SerializeToElement(reply, AscContract.JsonOptions) };
}
