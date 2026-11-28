using System.CommandLine;
using Microsoft.Data.SqlClient;
using TsqlInspect.Cli;

namespace TsqlInspect.Data;

public sealed record ConnectionSettings
{
    public required string Server { get; init; }
    public string? Database { get; init; }
    public string? User { get; init; }
    public string? Password { get; init; }
    public bool Integrated { get; init; }
    public string? Auth { get; init; }
    public bool TrustServerCertificate { get; init; }
    public string Encrypt { get; init; } = "mandatory";
    public int ConnectTimeout { get; init; } = 15;
    public int CommandTimeout { get; init; } = 30;
    public bool ReadOnlyIntent { get; init; }

    /// <summary>Reads the global connection options.</summary>
    public static ConnectionSettings From(ParseResult parse, bool readOnlyIntent = false)
    {
        var server = parse.GetValue(GlobalOptions.Server);
        if (string.IsNullOrWhiteSpace(server))
        {
            throw CliException.InvalidArgument(
                "No server specified.",
                "Pass --server <host[\\instance][,port]>.");
        }

        var auth = parse.GetValue(GlobalOptions.Auth);
        var user = parse.GetValue(GlobalOptions.User);
        var password = parse.GetValue(GlobalOptions.Password);
        var integratedFlag = parse.GetValue(GlobalOptions.Integrated);
        var normalizedAuth = string.IsNullOrWhiteSpace(auth) ? null : auth.Trim().ToLowerInvariant();
        if (integratedFlag && normalizedAuth is not null and not "default" and not "integrated")
        {
            throw CliException.InvalidArgument(
                $"Cannot combine --integrated (-E) with --auth {auth}.",
                "Use either --integrated or --auth <mode>.");
        }

        var isEntra = normalizedAuth is not null && normalizedAuth.StartsWith("entra-", StringComparison.Ordinal);
        var integrated = !isEntra && (normalizedAuth == "integrated" || (normalizedAuth is null or "default" && (integratedFlag || string.IsNullOrEmpty(user))));

        return new ConnectionSettings
        {
            Server = server,
            Database = parse.GetValue(GlobalOptions.Database),
            User = integrated ? null : user,
            Password = integrated ? null : password,
            Integrated = integrated,
            Auth = normalizedAuth,
            TrustServerCertificate = parse.GetValue(GlobalOptions.TrustServerCertificate),
            Encrypt = parse.GetValue(GlobalOptions.Encrypt) ?? "mandatory",
            ConnectTimeout = parse.GetValue(GlobalOptions.ConnectTimeout),
            CommandTimeout = parse.GetValue(GlobalOptions.CommandTimeout),
            ReadOnlyIntent = readOnlyIntent,
        };
    }

    public string BuildConnectionString()
    {
        var b = new SqlConnectionStringBuilder
        {
            DataSource = Server,
            ApplicationName = "tsqlinspect",
            ConnectTimeout = ConnectTimeout,
            TrustServerCertificate = TrustServerCertificate,
            Encrypt = Encrypt.ToLowerInvariant() switch
            {
                "optional" or "false" or "no" => SqlConnectionEncryptOption.Optional,
                "strict" => SqlConnectionEncryptOption.Strict,
                _ => SqlConnectionEncryptOption.Mandatory,
            },
            Pooling = false,
            MultipleActiveResultSets = false,
        };
        if (!string.IsNullOrEmpty(Database)) b.InitialCatalog = Database;
        ApplyAuthentication(b);
        if (ReadOnlyIntent) b.ApplicationIntent = ApplicationIntent.ReadOnly;
        return b.ConnectionString;
    }

    private void ApplyAuthentication(SqlConnectionStringBuilder b)
    {
        switch (Auth)
        {
            case "entra-default":
                b.Authentication = SqlAuthenticationMethod.ActiveDirectoryDefault;
                if (!string.IsNullOrEmpty(User)) b.UserID = User;
                return;
            case "entra-interactive":
                b.Authentication = SqlAuthenticationMethod.ActiveDirectoryInteractive;
                if (!string.IsNullOrEmpty(User)) b.UserID = User;
                return;
            case "entra-msi":
                b.Authentication = SqlAuthenticationMethod.ActiveDirectoryManagedIdentity;
                if (!string.IsNullOrEmpty(User)) b.UserID = User;
                return;
            case "entra-integrated":
                b.Authentication = SqlAuthenticationMethod.ActiveDirectoryIntegrated;
                if (!string.IsNullOrEmpty(User)) b.UserID = User;
                return;
            case "entra-device-code":
                b.Authentication = SqlAuthenticationMethod.ActiveDirectoryDeviceCodeFlow;
                if (!string.IsNullOrEmpty(User)) b.UserID = User;
                return;
            case "entra-workload":
                b.Authentication = SqlAuthenticationMethod.ActiveDirectoryWorkloadIdentity;
                if (!string.IsNullOrEmpty(User)) b.UserID = User;
                return;
            case "entra-sp":
                b.Authentication = SqlAuthenticationMethod.ActiveDirectoryServicePrincipal;
                if (string.IsNullOrEmpty(User) || string.IsNullOrEmpty(Password))
                    throw CliException.InvalidArgument("--auth entra-sp requires --user (client ID) and --password (client secret).");
                b.UserID = User;
                b.Password = Password;
                return;
            case "sql":
                if (string.IsNullOrEmpty(User))
                    throw CliException.InvalidArgument("--auth sql requires --user.");
                b.UserID = User;
                b.Password = Password ?? "";
                return;
            case null or "default" or "integrated":
                break;
            default:
                throw CliException.InvalidArgument(
                    $"Unknown authentication mode '{Auth}'.",
                    "Use one of: default, sql, integrated, entra-default, entra-interactive, entra-msi, entra-sp, entra-integrated, entra-device-code, entra-workload.");
        }

        if (Integrated)
        {
            b.IntegratedSecurity = true;
        }
        else
        {
            b.UserID = User;
            b.Password = Password ?? "";
        }
    }
}
