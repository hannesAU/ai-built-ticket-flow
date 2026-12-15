using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TicketFlow.Core.Migrations;

/// <summary>One environment (Dev, Stg, Prod… as the user named it) of a repo: a connection string per DbContext.</summary>
public sealed class DbEnvironment
{
    public string Name { get; set; } = "";

    /// <summary>Applying asks you to type the environment's name.</summary>
    public bool Protected { get; set; }

    /// <summary>Context id → connection string, encrypted ("dpapi:…") on Windows.</summary>
    public Dictionary<string, string> Connections { get; set; } = new(StringComparer.Ordinal);
}

public sealed class RepoDbSettings
{
    public List<DbEnvironment> Environments { get; set; } = [];

    /// <summary>Context id → repo-relative startup project the user picked instead of the detected one.</summary>
    public Dictionary<string, string> StartupProjects { get; set; } = new(StringComparer.Ordinal);
}

public sealed class DbConnectionsFile
{
    /// <summary>Keyed by the repo's full path (lower-cased), so renaming a repo in Settings keeps its connections.</summary>
    public Dictionary<string, RepoDbSettings> Repos { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>What the page may show about an environment without revealing a connection string.</summary>
public sealed record DbEnvironmentView(string Name, bool Protected, Dictionary<string, DbTarget> Targets);

/// <summary>
/// The Migrations page's environments and connection strings, kept in <c>db-connections.json</c> next to config.json but
/// never in it (config.json is sent whole to the browser and edited by hand). On Windows each connection string is
/// encrypted with DPAPI for the current user; elsewhere the file is readable by its owner only.
/// </summary>
public sealed class DbConnectionStore(string file)
{
    private const string DpapiPrefix = "dpapi:";
    private const string PlainPrefix = "plain:";
    private static readonly byte[] Entropy = "ticket-flow/db-connections"u8.ToArray();
    private readonly Lock _lock = new();

    public string FilePath => file;

    public static string Key(string repoPath) => Path.GetFullPath(repoPath).TrimEnd('\\', '/').ToLowerInvariant();

    public RepoDbSettings Get(string repoPath)
    {
        lock (_lock) return Load().Repos.TryGetValue(Key(repoPath), out var r) ? r : new RepoDbSettings();
    }

    public List<DbEnvironmentView> Environments(string repoPath) =>
        Get(repoPath).Environments
            .Select(e => new DbEnvironmentView(e.Name, e.Protected,
                e.Connections.ToDictionary(c => c.Key, c => Describe(c.Value))))
            .ToList();

    private static DbTarget Describe(string stored)
    {
        try { return SqlTarget.Describe(Unprotect(stored)); }
        catch (InvalidOperationException ex) { return new DbTarget("", "", "", ex.Message); }
    }

    public string? Connection(string repoPath, string environment, string contextId)
    {
        var env = Find(Get(repoPath), environment);
        return env is not null && env.Connections.TryGetValue(contextId, out var v) ? Unprotect(v) : null;
    }

    public bool IsProtected(string repoPath, string environment) => Find(Get(repoPath), environment)?.Protected ?? false;

    /// <summary>Saves a connection string, adding the environment the first time it's used.</summary>
    public void SetConnection(string repoPath, string environment, string contextId, string connectionString, bool? isProtected)
    {
        var name = environment.Trim();
        if (name.Length == 0) throw new ArgumentException("Name the environment.");
        if (name.Length > 40) throw new ArgumentException("Keep the environment name under 40 characters.");
        Update(repoPath, r =>
        {
            var env = Find(r, name);
            if (env is null)
            {
                env = new DbEnvironment { Name = name, Protected = isProtected ?? DefaultProtected(name) };
                r.Environments.Add(env);
            }
            else if (isProtected is { } p) env.Protected = p;
            env.Connections[contextId] = Protect(connectionString.Trim());
        });
    }

    public void SetProtected(string repoPath, string environment, bool isProtected) =>
        Update(repoPath, r => (Find(r, environment) ?? throw new ArgumentException($"No environment {environment}")).Protected = isProtected);

    public void RemoveEnvironment(string repoPath, string environment) =>
        Update(repoPath, r => r.Environments.RemoveAll(e => string.Equals(e.Name, environment.Trim(), StringComparison.OrdinalIgnoreCase)));

    public void SetStartupProject(string repoPath, string contextId, string? project) =>
        Update(repoPath, r =>
        {
            if (string.IsNullOrWhiteSpace(project)) r.StartupProjects.Remove(contextId);
            else r.StartupProjects[contextId] = project.Trim().Replace('\\', '/');
        });

    /// <summary>Prod-like names start out protected (the user can untick it).</summary>
    public static bool DefaultProtected(string environment) => environment.Contains("prod", StringComparison.OrdinalIgnoreCase);

    private static DbEnvironment? Find(RepoDbSettings r, string name) =>
        r.Environments.FirstOrDefault(e => string.Equals(e.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    private void Update(string repoPath, Action<RepoDbSettings> change)
    {
        lock (_lock)
        {
            var all = Load();
            var key = Key(repoPath);
            if (!all.Repos.TryGetValue(key, out var r)) all.Repos[key] = r = new RepoDbSettings();
            change(r);
            if (r.Environments.Count == 0 && r.StartupProjects.Count == 0) all.Repos.Remove(key);
            Save(all);
        }
    }

    private DbConnectionsFile Load()
    {
        if (!File.Exists(file)) return new DbConnectionsFile();
        var loaded = JsonSerializer.Deserialize<DbConnectionsFile>(File.ReadAllText(file), Json.Options) ?? new DbConnectionsFile();
        // System.Text.Json drops the comparers; keep lookups case-insensitive
        loaded.Repos = new Dictionary<string, RepoDbSettings>(loaded.Repos, StringComparer.OrdinalIgnoreCase);
        return loaded;
    }

    private void Save(DbConnectionsFile all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(all, Json.Options));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, file, overwrite: true);
    }

    internal static string Protect(string value)
    {
        if (OperatingSystem.IsWindows()) return DpapiPrefix + Convert.ToBase64String(Dpapi(Encoding.UTF8.GetBytes(value), true));
        return PlainPrefix + value;
    }

    internal static string Unprotect(string stored)
    {
        if (stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsWindows()) throw new InvalidOperationException("This connection string was encrypted on Windows; enter it again.");
            try { return Encoding.UTF8.GetString(Dpapi(Convert.FromBase64String(stored[DpapiPrefix.Length..]), false)); }
            catch (CryptographicException) { throw new InvalidOperationException("This connection string can't be decrypted (saved by another Windows user?); enter it again."); }
        }
        return stored.StartsWith(PlainPrefix, StringComparison.Ordinal) ? stored[PlainPrefix.Length..] : stored;
    }

    [SupportedOSPlatform("windows")]
    private static byte[] Dpapi(byte[] data, bool protect) => protect
        ? ProtectedData.Protect(data, Entropy, DataProtectionScope.CurrentUser)
        : ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
}
