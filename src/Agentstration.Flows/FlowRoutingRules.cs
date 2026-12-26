using System.Text.Json;

namespace Agentstration.Flows;

/// <summary>Deterministic routing shared by the Worker and the Core that authorizes the selected participant.</summary>
public static class FlowRoutingRules
{
    public static string ParticipantId(int index) => $"Agent:{index}";

    public static (FlowTargetReference Target, string ParticipantId) SelectParticipant(RoutingFlowDefinition routing, JsonElement input)
    {
        var text = input.GetRawText();
        for (var index = 0; index < routing.Destinations.Count; index++)
        {
            var destination = routing.Destinations[index];
            if (Matches(text, destination.Id)) return (destination, ParticipantId(index));
        }

        return routing.Fallback is { } fallback
            ? (fallback, ParticipantId(routing.Destinations.Count))
            : (routing.Destinations[0], ParticipantId(0));
    }

    public static FlowRouterCandidate? Select(RouterFlowStepDefinition router, JsonElement input)
    {
        var text = input.GetRawText();
        return router.Candidates.FirstOrDefault(candidate => Matches(text, candidate.Route)
            || candidate.Examples?.Any(example => text.Contains(example, StringComparison.OrdinalIgnoreCase)) == true);
    }

    private static bool Matches(string input, string targetId) =>
        input.Contains(targetId, StringComparison.OrdinalIgnoreCase)
        || targetId.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part.Length > 2 && input.Contains(part, StringComparison.OrdinalIgnoreCase));
}
