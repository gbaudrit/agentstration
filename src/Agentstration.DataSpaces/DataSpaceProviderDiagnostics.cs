namespace Agentstration.DataSpaces;

public static class DataSpaceProviderDiagnostics
{
    public static string? Message(string? code) => code switch
    {
        "data_space_provider_backend_authentication_failed" => "The database rejected the configured credentials. Check the user and protected password on the PostgreSQL Connected Service.",
        "data_space_provider_backend_database_missing" => "The configured PostgreSQL database does not exist. Check the database name on the Connected Service.",
        "data_space_provider_backend_permission_denied" => "The PostgreSQL role lacks privileges for the ASC JSONB schema or provisioning.",
        "data_space_provider_backend_schema_unavailable" => "The PostgreSQL ASC JSONB schema or one of its objects is unavailable. Check the extension's schema provisioning and the selected database.",
        "data_space_provider_backend_schema_column_missing" => "A required column is missing from the PostgreSQL ASC JSONB schema (SQLSTATE 42703). Reprovision the schema in the selected database.",
        "data_space_provider_backend_tls_failed" => "The PostgreSQL TLS connection failed. Check the certificate trust and the configured host name.",
        "data_space_provider_backend_host_unresolved" => "The PostgreSQL host name could not be resolved. Check the Connected Service host.",
        "data_space_provider_backend_secret_unavailable" => "The PostgreSQL extension could not read the protected database password. Check the Secret binding and the authority's Secret Access endpoint.",
        "data_space_provider_backend_connection_refused" => "The database refused the connection. Check that PostgreSQL is listening on the configured host and port.",
        "data_space_provider_backend_unavailable" => "The database connection or operation was temporarily unavailable.",
        "data_space_provider_backend_timeout" or "data_space_provider_timeout" => "The Storage operation timed out. Check the extension and PostgreSQL connectivity and load.",
        "data_space_provider_backend_failure" => "PostgreSQL rejected the storage operation. Inspect the extension trace for the database error code.",
        "data_space_provider_stale" => "The Storage's pinned extension registration or capability changed. Review the Storage's provider in the Console.",
        "data_space_provider_unavailable" or "data_space_provider_provider_unavailable" => "The Storage extension is unavailable. Check its runtime status and connection to the authority.",
        "data_space_provider_failure" => "The Storage extension failed unexpectedly. Inspect the extension trace.",
        "data_space_provider_binding_refused" => "The Storage extension rejected the protected binding. Review the Storage and its connection configuration.",
        "data_space_provider_forbidden" => "The Storage extension refused authorization for this operation. Check the extension's authorized callers and Storage access.",
        _ => null
    };
}
