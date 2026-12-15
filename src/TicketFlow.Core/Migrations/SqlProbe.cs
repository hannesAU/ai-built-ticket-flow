using Microsoft.Data.SqlClient;

namespace TicketFlow.Core.Migrations;

/// <summary>Where a connection string points, for display (never the password). <see cref="Error"/> when it doesn't parse.</summary>
public sealed record DbTarget(string Server, string Database, string User, string? Error = null)
{
    public override string ToString() => Error ?? $"{(Database.Length > 0 ? Database : "(default database)")} on {Server} as {User}";
}

/// <summary>Result of connecting before running dotnet ef: who/where, or a plain-words reason it failed.</summary>
public sealed record SqlProbeResult(bool Ok, DbTarget Target, string? Error, HashSet<string>? AppliedIds)
{
    public static SqlProbeResult Fail(DbTarget target, string error) => new(false, target, error, null);
}

public interface ISqlProbe
{
    /// <summary>Connects and reads the applied migration ids from every EF history table in the database.</summary>
    Task<SqlProbeResult> ProbeAsync(string connectionString, CancellationToken ct);
}

public static class SqlTarget
{
    public static DbTarget Describe(string connectionString)
    {
        try
        {
            var b = new SqlConnectionStringBuilder(connectionString);
            var user = b.IntegratedSecurity ? "Windows login"
                : b.Authentication != SqlAuthenticationMethod.NotSpecified && string.IsNullOrEmpty(b.UserID) ? b.Authentication.ToString()
                : string.IsNullOrEmpty(b.UserID) ? "(no user)" : b.UserID;
            return new DbTarget(b.DataSource, b.InitialCatalog, user);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            return new DbTarget("", "", "", $"Not a valid SQL Server connection string: {ex.Message}");
        }
    }

    /// <summary>Values that must never appear in output: the whole string and its password.</summary>
    public static IEnumerable<string> Secrets(string connectionString)
    {
        yield return connectionString;
        string? password = null;
        try { password = new SqlConnectionStringBuilder(connectionString).Password; } catch { /* unparseable: the whole string is still hidden */ }
        if (!string.IsNullOrEmpty(password) && password.Length >= 3) yield return password;
    }
}

/// <summary>
/// SQL Server connection check. A failure is reported in plain words with SQL Server's own message, and a database
/// that can't be opened is told apart (via master) as "doesn't exist" or "no access" when the login can tell.
/// </summary>
public sealed class SqlServerProbe : ISqlProbe
{
    // every table shaped like EF's __EFMigrationsHistory (a repo may rename or re-schema it)
    private const string HistoryTablesSql = """
        SELECT QUOTENAME(c.TABLE_SCHEMA) + '.' + QUOTENAME(c.TABLE_NAME)
        FROM INFORMATION_SCHEMA.COLUMNS c
        JOIN INFORMATION_SCHEMA.TABLES t ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME AND t.TABLE_TYPE = 'BASE TABLE'
        WHERE c.COLUMN_NAME IN ('MigrationId', 'ProductVersion')
        GROUP BY c.TABLE_SCHEMA, c.TABLE_NAME
        HAVING COUNT(*) = 2
        """;

    public async Task<SqlProbeResult> ProbeAsync(string connectionString, CancellationToken ct)
    {
        var target = SqlTarget.Describe(connectionString);
        if (target.Error is not null) return SqlProbeResult.Fail(target, target.Error);
        var b = new SqlConnectionStringBuilder(connectionString);
        if (b.ConnectTimeout is 0 or > 30) b.ConnectTimeout = 30;
        b.ApplicationName = "Ticket Flow migrations check";
        b.Pooling = false;

        try
        {
            await using var conn = new SqlConnection(b.ConnectionString);
            await conn.OpenAsync(ct);
            var tables = new List<string>();
            await using (var cmd = new SqlCommand(HistoryTablesSql, conn))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) tables.Add(r.GetString(0));
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in tables)
            {
                await using var cmd = new SqlCommand($"SELECT MigrationId FROM {t}", conn);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) ids.Add(r.GetString(0));
            }
            return new SqlProbeResult(true, target, null, ids);
        }
        catch (SqlException ex)
        {
            return SqlProbeResult.Fail(target, await ExplainAsync(ex, b, target, ct));
        }
        catch (InvalidOperationException ex)
        {
            return SqlProbeResult.Fail(target, $"Could not connect to {target.Server}: {ex.Message}");
        }
    }

    private static async Task<string> ExplainAsync(SqlException ex, SqlConnectionStringBuilder b, DbTarget target, CancellationToken ct)
    {
        var sql = $"SQL Server said: {ex.Message.Trim()} (error {ex.Number})";
        switch (ex.Number)
        {
            case 18456:
                return $"Access denied: login failed for {target.User} on {target.Server}. {sql}";
            case 4060:
                // can't open the database: missing, or no access? Ask master when the login may connect there
                if (b.InitialCatalog.Length > 0)
                {
                    var exists = await DatabaseExistsAsync(b, ct);
                    if (exists == false) return $"Database {target.Database} doesn't exist on {target.Server}. {sql}";
                    if (exists == true) return $"Access denied: {target.User} can't open database {target.Database} on {target.Server}. {sql}";
                }
                return $"Database {target.Database} doesn't exist on {target.Server}, or {target.User} has no access to it. {sql}";
            case 40615:
                return $"The server's firewall doesn't allow this computer's IP address. {sql}";
            case 229 or 230 or 262 or 300:
                return $"Access denied: {target.User} may not read the migrations history in {target.Database}. {sql}";
            case -2:
                return $"Timed out connecting to {target.Server}. {sql}";
            case -1 or 2 or 53 or 40 or 10060 or 10061 or 11001:
                return $"Could not reach server {target.Server}. {sql}";
            default:
                return $"Could not connect to {target}. {sql}";
        }
    }

    private static async Task<bool?> DatabaseExistsAsync(SqlConnectionStringBuilder b, CancellationToken ct)
    {
        try
        {
            var master = new SqlConnectionStringBuilder(b.ConnectionString) { InitialCatalog = "master" };
            await using var conn = new SqlConnection(master.ConnectionString);
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand("SELECT DB_ID(@db)", conn);
            cmd.Parameters.AddWithValue("@db", b.InitialCatalog);
            return await cmd.ExecuteScalarAsync(ct) is not (null or DBNull);
        }
        catch (SqlException)
        {
            return null; // the login can't use master (e.g. an Azure SQL contained user): can't tell
        }
    }
}
