using System.CommandLine;

namespace TsqlInspect.Cli;

/// <summary>Options shared by every command (declared recursive on the root command).</summary>
public static class GlobalOptions
{
    public static readonly Option<string?> Server = new("--server", "-S")
    {
        Description = "SQL Server instance: host, host\\instance or host,port.",
        Recursive = true,
    };

    public static readonly Option<string?> Database = new("--database", "-d")
    {
        Description = "Database to connect to (default: the login's default database).",
        Recursive = true,
    };

    public static readonly Option<string?> User = new("--user", "-U")
    {
        Description = "SQL authentication login. When omitted, Windows integrated authentication is used.",
        Recursive = true,
    };

    public static readonly Option<string?> Password = new("--password", "-P")
    {
        Description = "SQL authentication password.",
        Recursive = true,
    };

    public static readonly Option<bool> Integrated = new("--integrated", "-E")
    {
        Description = "Force Windows integrated authentication (ignores --user/--password).",
        Recursive = true,
    };

    public static readonly Option<string?> Auth = new Option<string?>("--auth")
    {
        Description = "Authentication mode: default (integrated, or sql when --user is given), sql, integrated, entra-default, entra-interactive, entra-msi, entra-sp, entra-integrated, entra-device-code, entra-workload.",
        Recursive = true,
    }.AcceptOnlyFromAmong("default", "sql", "integrated", "entra-default", "entra-interactive", "entra-msi", "entra-sp", "entra-integrated", "entra-device-code", "entra-workload");

    public static readonly Option<bool> TrustServerCertificate = new("--trust-server-certificate", "-C")
    {
        Description = "Trust the server TLS certificate without validation (typical for local/dev servers with self-signed certificates).",
        Recursive = true,
    };

    public static readonly Option<string?> Encrypt = new Option<string?>("--encrypt")
    {
        Description = "Connection encryption: mandatory (default), optional or strict.",
        Recursive = true,
        DefaultValueFactory = _ => "mandatory",
    }.AcceptOnlyFromAmong("mandatory", "optional", "strict");

    public static readonly Option<int> ConnectTimeout = new Option<int>("--connect-timeout")
    {
        Description = "Login timeout in seconds.",
        Recursive = true,
        DefaultValueFactory = _ => 15,
    }.Min(0);

    public static readonly Option<int> CommandTimeout = new Option<int>("--timeout", "-t")
    {
        Description = "Command timeout in seconds (0 = no limit).",
        Recursive = true,
        DefaultValueFactory = _ => 30,
    }.Min(0);

    public static readonly Option<bool> Pretty = new("--pretty")
    {
        Description = "Indent the JSON output (default: compact single line).",
        Recursive = true,
    };

    public static readonly Option<int> MaxRows = new Option<int>("--max-rows")
    {
        Description = "Maximum rows returned per result set / list (0 = unlimited). meta.truncated tells when rows were cut.",
        Recursive = true,
        DefaultValueFactory = _ => 200,
    }.Min(0);

    public static readonly Option<int> MaxChars = new Option<int>("--max-chars")
    {
        Description = "Truncate long string values (SQL text, definitions, XML) to this many characters (0 = unlimited).",
        Recursive = true,
        DefaultValueFactory = _ => 0,
    }.Min(0);

    public static IReadOnlyList<Option> All { get; } =
    [
        Server, Database, User, Password, Integrated, Auth, TrustServerCertificate, Encrypt, ConnectTimeout, CommandTimeout,
        Pretty, MaxRows, MaxChars,
    ];

    public static void AddTo(Command root)
    {
        foreach (var o in All) root.Add(o);
    }
}
