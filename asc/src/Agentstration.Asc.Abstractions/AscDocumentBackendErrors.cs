namespace Agentstration.Asc.Abstractions;

/// <summary>Stable diagnostic codes that document binding endpoints may relay without provider text.</summary>
public static class AscDocumentBackendErrors
{
    public static bool IsKnown(string? code) => IsTransient(code) || code is
        "backend_authentication_failed" or "backend_database_missing" or "backend_permission_denied"
        or "backend_schema_unavailable" or "backend_schema_column_missing" or "backend_tls_failed" or "backend_host_unresolved"
        or "backend_secret_unavailable" or "backend_failure";

    public static bool IsTransient(string? code) => code is
        "backend_connection_refused" or "backend_unavailable" or "backend_timeout";
}
