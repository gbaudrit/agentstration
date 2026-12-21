using System.Text.Json;

namespace Agentstration.Tools;

public interface IToolRelayContract
{
    Task<(JsonElement Input, JsonElement? Output)> ResolveAsync(RelayToolDefinitionProperties relay,
        JsonElement input, JsonElement? output, CancellationToken cancellationToken);
    Task<bool> IsAvailableAsync(RelayToolDefinitionProperties relay, CancellationToken cancellationToken);
}
