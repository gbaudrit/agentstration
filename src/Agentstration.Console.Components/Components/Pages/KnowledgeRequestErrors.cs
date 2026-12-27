using System.Net;
using System.Text.Json;
using Agentstration.Web.Console;

namespace Agentstration.Web.Components.Pages;

internal static class KnowledgeRequestErrors
{
    // Losing the edited resource invalidates its draft. An unavailable dependency can be corrected.
    public static bool LostResource(AgentstrationApiException exception) => exception.StatusCode switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.NotFound => true,
        HttpStatusCode.Forbidden => exception.ProblemType is not
            ("https://agentstration.dev/problems/knowledge_version_unavailable" or
             "https://agentstration.dev/problems/knowledge_target_denied"),
        _ => false
    };

    public static bool IsRequestFailure(Exception exception) => exception is HttpRequestException or AgentstrationApiException
        or ArgumentException or OperationCanceledException or InvalidOperationException or JsonException;
}
