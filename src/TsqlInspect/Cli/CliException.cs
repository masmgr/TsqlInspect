using System.Text.Json.Nodes;

namespace TsqlInspect.Cli;

/// <summary>Machine-readable error codes. Exit codes are grouped by category.</summary>
public static class ErrorCodes
{
    public const string InvalidArgument = "INVALID_ARGUMENT";
    public const string ConnectionFailed = "CONNECTION_FAILED";
    public const string SqlError = "SQL_ERROR";
    public const string NotFound = "NOT_FOUND";
    public const string Ambiguous = "AMBIGUOUS_NAME";
    public const string NotSupported = "NOT_SUPPORTED";
    public const string QueryStoreOff = "QUERY_STORE_OFF";
    public const string FileNotFound = "FILE_NOT_FOUND";
    public const string InvalidPlanXml = "INVALID_PLAN_XML";
    public const string Cancelled = "CANCELLED";
    public const string Internal = "INTERNAL_ERROR";

    public static int ExitCodeFor(string code) => code switch
    {
        InvalidArgument or FileNotFound or InvalidPlanXml or NotSupported => 1,
        ConnectionFailed => 2,
        SqlError or QueryStoreOff => 3,
        NotFound or Ambiguous => 4,
        Cancelled => 130,
        _ => 10,
    };

    /// <summary>Describes every error code for the JSON help.</summary>
    public static readonly (string Code, int Exit, string Meaning)[] All =
    [
        (InvalidArgument, 1, "Bad command line (unknown option, missing value, invalid choice)."),
        (FileNotFound, 1, "A --file path does not exist."),
        (InvalidPlanXml, 1, "The input is not a valid ShowPlan XML document."),
        (NotSupported, 1, "The operation is not supported for this object type or server version."),
        (ConnectionFailed, 2, "Could not connect / log in. Check --server, credentials, --trust-server-certificate."),
        (SqlError, 3, "SQL Server returned an error. See error.sqlErrors."),
        (QueryStoreOff, 3, "Query Store is not enabled for the current database."),
        (NotFound, 4, "The named object does not exist. error.details.candidates may list similar names."),
        (Ambiguous, 4, "The name matches objects in several schemas. Qualify it as schema.name."),
        (Cancelled, 130, "Cancelled (Ctrl+C)."),
        (Internal, 10, "Unexpected internal error."),
    ];
}

public sealed class CliException(string code, string message, string? hint = null, JsonNode? details = null, Exception? inner = null)
    : Exception(message, inner)
{
    public string Code { get; } = code;
    public string? Hint { get; } = hint;
    public JsonNode? Details { get; } = details;

    public static CliException InvalidArgument(string message, string? hint = null) => new(ErrorCodes.InvalidArgument, message, hint);
    public static CliException NotFound(string message, string? hint = null, JsonNode? details = null) => new(ErrorCodes.NotFound, message, hint, details);
}
