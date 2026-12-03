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
        var code = error switch
        {
            PostgresException { SqlState: PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification } => "backend_authentication_failed",
            PostgresException { SqlState: PostgresErrorCodes.InvalidCatalogName } => "backend_database_missing",
            PostgresException { SqlState: PostgresErrorCodes.InsufficientPrivilege } => "backend_permission_denied",
            PostgresException { SqlState: PostgresErrorCodes.UndefinedColumn } => "backend_schema_column_missing",
            PostgresException { SqlState: PostgresErrorCodes.InvalidSchemaName or PostgresErrorCodes.UndefinedTable
                or PostgresErrorCodes.UndefinedFunction } => "backend_schema_unavailable",
            _ => TransportCode(error)
        };
        Activity.Current?.SetTag("asc.failure.code", code);
        if (error is PostgresException postgres) Activity.Current?.SetTag("db.response.status_code", postgres.SqlState);
        return new AscException(code, "PostgreSQL could not complete the document operation.");
    }

    private static string TransportCode(NpgsqlException error)
    {
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            switch (cause)
            {
                case AuthenticationException:
                    return "backend_tls_failed";
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData }:
                    return "backend_host_unresolved";
                case SocketException { SocketErrorCode: SocketError.ConnectionRefused }:
                    return "backend_connection_refused";
                case TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut }:
                    return "backend_timeout";
            }
        }
        return error.IsTransient ? "backend_unavailable" : "backend_failure";
    }
}
