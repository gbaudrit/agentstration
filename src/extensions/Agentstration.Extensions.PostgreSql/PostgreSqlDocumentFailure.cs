using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Authentication;
using Agentstration.Asc.Abstractions;
using Npgsql;

namespace Agentstration.Extensions.PostgreSql;

internal static class PostgreSqlDocumentFailure
{
    internal static AscException Translate(NpgsqlException error)
    {
        var diagnostic = error switch
        {
            PostgresException { SqlState: PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification } =>
                Diagnostic("backend_authentication_failed", "PostgreSQL rejected the configured credentials. Check the user and protected password on the Connected Service."),
            PostgresException { SqlState: PostgresErrorCodes.InvalidCatalogName } =>
                Diagnostic("backend_database_missing", "The configured PostgreSQL database does not exist. Check the database name on the Connected Service."),
            PostgresException { SqlState: PostgresErrorCodes.InsufficientPrivilege } =>
                Diagnostic("backend_permission_denied", "The PostgreSQL role lacks privileges for the ASC JSONB schema or provisioning."),
            PostgresException { SqlState: PostgresErrorCodes.UndefinedColumn } =>
                Diagnostic("backend_schema_column_missing", "A required column is missing from the PostgreSQL ASC JSONB schema (SQLSTATE 42703). Reprovision the schema in the selected database."),
            PostgresException
            {
                SqlState: PostgresErrorCodes.InvalidSchemaName or PostgresErrorCodes.UndefinedTable
                or PostgresErrorCodes.UndefinedFunction
            } =>
                Diagnostic("backend_schema_unavailable", "The PostgreSQL ASC JSONB schema or one of its objects is unavailable. Check provisioning and the selected database."),
            _ => TransportFailure(error)
        };
        Activity.Current?.SetTag("asc.failure.code", diagnostic.Code);
        if (error is PostgresException postgres) Activity.Current?.SetTag("db.response.status_code", postgres.SqlState);
        return diagnostic;
    }

    internal static AscException Diagnostic(string code, string message, AscProviderFailureKind kind = AscProviderFailureKind.Rejected) =>
        new(code, message) { ProviderFailure = kind };

    private static AscException TransportFailure(NpgsqlException error)
    {
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            switch (cause)
            {
                case AuthenticationException:
                    return Diagnostic("backend_tls_failed", "PostgreSQL TLS negotiation failed. Check certificate trust and the configured host name.");
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData }:
                    return Diagnostic("backend_host_unresolved", "The PostgreSQL host name could not be resolved. Check the Connected Service host.");
                case SocketException { SocketErrorCode: SocketError.ConnectionRefused }:
                    return Diagnostic("backend_connection_refused", "PostgreSQL refused the connection. Check that the database is listening on the configured host and port.", AscProviderFailureKind.Unavailable);
                case TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut }:
                    return Diagnostic("backend_timeout", "The PostgreSQL operation timed out. Check connectivity and database load.", AscProviderFailureKind.Timeout);
            }
        }
        return error.IsTransient
            ? Diagnostic("backend_unavailable", "The PostgreSQL connection or operation was temporarily unavailable.", AscProviderFailureKind.Unavailable)
            : Diagnostic("backend_failure", "PostgreSQL rejected the storage operation. Inspect the extension trace for the database error code.");
    }
}
