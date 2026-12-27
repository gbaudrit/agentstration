using System.Net;
using System.Text.Json;
using Agentstration.Web.Console;

namespace Agentstration.Web.Components.Pages;

internal static class KnowledgeRequestErrors
{
    // Losing the edited resource invalidates its draft. An unavailable dependency can be corrected.
    public static bool LostResource(AgentstrationApiException exception, string missingResourceCode)
    {
        if (exception.StatusCode == HttpStatusCode.Unauthorized) return true;
        if (exception.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.NotFound)) return false;

        const string prefix = "https://agentstration.dev/problems/";
        // A generic HTTP denial has no more precise cause. Knowledge also forwards typed dependency errors.
        return exception.ProblemType is not { } type || !type.StartsWith(prefix, StringComparison.Ordinal)
            || type == prefix + "resource-scope-access-denied" || type == prefix + missingResourceCode;
    }

    public static bool IsRequestFailure(Exception exception) => exception is HttpRequestException or AgentstrationApiException
        or ArgumentException or OperationCanceledException or InvalidOperationException or JsonException;
}
