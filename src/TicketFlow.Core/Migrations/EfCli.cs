using System.Text.Json;
using TicketFlow.Core.Checks;

namespace TicketFlow.Core.Migrations;

/// <summary>Replaces secrets (connection string, password) with *** in anything shown or logged.</summary>
public sealed class Redactor(IEnumerable<string> secrets)
{
    private readonly List<string> _secrets = secrets.Where(s => !string.IsNullOrEmpty(s)).Distinct().OrderByDescending(s => s.Length).ToList();

    public string Apply(string text)
    {
        foreach (var s in _secrets)
            if (text.Contains(s, StringComparison.Ordinal)) text = text.Replace(s, "***", StringComparison.Ordinal);
        return text;
    }
}

/// <summary>One dotnet ef run: exit code plus every output line (already redacted, with ef's "info:/data:/…" prefixes).</summary>
public sealed record EfRunResult(int ExitCode, bool TimedOut, List<string> Lines)
{
    public bool Ok => ExitCode == 0 && !TimedOut;
}

public interface IEfRunner
{
    /// <summary>
    /// Runs <c>dotnet ef</c> with <paramref name="args"/> in <paramref name="cwd"/>, with extra <paramref name="environment"/>
    /// variables; every output line goes through <paramref name="redact"/>.
    /// </summary>
    Task<EfRunResult> RunAsync(string cwd, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> environment, Redactor redact,
        TimeSpan timeout, CancellationToken ct);
}

/// <summary>The real <c>dotnet ef</c> (a local tool from .config/dotnet-tools.json wins over the global one, as the dotnet CLI decides).</summary>
public sealed class DotnetEfRunner : IEfRunner
{
    public async Task<EfRunResult> RunAsync(string cwd, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> environment, Redactor redact,
        TimeSpan timeout, CancellationToken ct)
    {
        var lines = new List<string>();
        var cmd = new CheckCommand("ef", "dotnet ef", "dotnet ef", cwd, "dotnet", ["ef", .. args]);
        var outcome = await CommandRunner.RunAsync(cmd, line => lines.Add(redact.Apply(line)), timeout, ct, environment);
        return new EfRunResult(outcome.ExitCode, outcome.TimedOut, lines);
    }
}

public sealed record EfMigration(string Id, string Name, bool? Applied);

/// <summary>Builds dotnet ef command lines and reads their <c>--prefix-output</c> output.</summary>
public static class EfCli
{
    // dotnet ef's --prefix-output prefixes, all 9 characters wide
    public const string DataPrefix = "data:    ";
    public const string ErrorPrefix = "error:   ";
    public const string WarnPrefix = "warn:    ";

    /// <summary>
    /// Options shared by every dotnet ef command. <paramref name="connectionString"/> is null for commands that don't
    /// connect and so have no --connection option (migrations script); the design-time factory still gets it through
    /// <see cref="Environment"/>.
    /// </summary>
    public static List<string> Common(string repoRoot, EfContextInfo c, string? connectionString, bool build) =>
    [
        "--project", Path.GetFullPath(Path.Combine(repoRoot, c.MigrationsProject)),
        "--startup-project", Path.GetFullPath(Path.Combine(repoRoot, c.StartupProject)),
        "--context", c.Id,
        .. connectionString is null ? Array.Empty<string>() : ["--connection", connectionString],
        "--prefix-output", "--no-color",
        .. build ? Array.Empty<string>() : ["--no-build"],
    ];

    /// <summary>The design-time factory's environment variables, each set to the connection string for the dotnet ef process.</summary>
    public static Dictionary<string, string> Environment(EfContextInfo c, string connectionString) =>
        c.EnvironmentVariables.ToDictionary(v => v, _ => connectionString, StringComparer.OrdinalIgnoreCase);

    /// <summary>The command as shown to the user: quoted where needed, connection string hidden.</summary>
    public static string Display(IEnumerable<string> args, Redactor redact) =>
        "dotnet ef " + string.Join(' ', args.Select(a => redact.Apply(a)).Select(a => a.IndexOfAny([' ', ';', '"']) >= 0 ? $"\"{a.Replace("\"", "\\\"")}\"" : a));

    public static IEnumerable<string> Data(IEnumerable<string> lines) =>
        lines.Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l.Length > DataPrefix.Length ? l[DataPrefix.Length..] : "");

    public static List<string> Errors(IEnumerable<string> lines) =>
        lines.Where(l => l.StartsWith("error:", StringComparison.Ordinal)).Select(l => l["error:".Length..].Trim()).Where(l => l.Length > 0).ToList();

    public static List<string> Warnings(IEnumerable<string> lines) =>
        lines.Where(l => l.StartsWith("warn:", StringComparison.Ordinal)).Select(l => l["warn:".Length..].Trim()).Where(l => l.Length > 0).ToList();

    /// <summary>Parses <c>migrations list --json</c> (oldest first). Applied is null when EF couldn't read the database.</summary>
    public static List<EfMigration> ParseList(IEnumerable<string> lines)
    {
        var json = string.Join('\n', Data(lines)).Trim();
        var start = json.IndexOf('[');
        if (start < 0) throw new FormatException("dotnet ef didn't print a migrations list");
        using var doc = JsonDocument.Parse(json[start..]);
        return doc.RootElement.EnumerateArray().Select(e => new EfMigration(
            e.GetProperty("id").GetString()!,
            e.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : e.GetProperty("id").GetString()!,
            e.TryGetProperty("applied", out var a) && a.ValueKind is JsonValueKind.True or JsonValueKind.False ? a.GetBoolean() : null)).ToList();
    }

    /// <summary>
    /// Runs dotnet ef with the design-time factory's environment variables set to the connection string. When the factory
    /// still fails naming an environment variable it missed (its name built in code), that one is set and it runs once more.
    /// Returns the last result and every output line of both runs.
    /// </summary>
    public static async Task<(EfRunResult Result, List<string> Log)> RunAsync(IEfRunner ef, string cwd, IReadOnlyList<string> args,
        EfContextInfo c, string connectionString, Redactor redact, TimeSpan timeout, CancellationToken ct)
    {
        var env = Environment(c, connectionString);
        var r = await ef.RunAsync(cwd, args, env, redact, timeout, ct);
        var log = new List<string>(r.Lines);
        if (!r.Ok && MissingEnvironmentVariable(r.Lines) is { } missing && !env.ContainsKey(missing))
        {
            env[missing] = connectionString;
            log.Add($"> The design-time factory reads environment variable {missing}; running again with it set to the connection string");
            r = await ef.RunAsync(cwd, args, env, redact, timeout, ct);
            log.AddRange(r.Lines);
        }
        return (r, log);
    }

    /// <summary>"…not set in the 'X' environment variable…" / "environment variable 'X'…" in ef's output → X.</summary>
    public static string? MissingEnvironmentVariable(IEnumerable<string> lines)
    {
        foreach (var l in lines)
        {
            var m = System.Text.RegularExpressions.Regex.Match(l,
                @"['""]([A-Za-z_][A-Za-z0-9_.:]*)['""]\s+environment\s+variable|environment\s+variable\s+['""]([A-Za-z_][A-Za-z0-9_.:]*)['""]",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (m.Success) return (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Replace(":", "__");
        }
        return null;
    }

    /// <summary>Why a run failed, in one message: ef's own error lines, else the tail of the output.</summary>
    public static string Failure(string what, EfRunResult run)
    {
        if (run.TimedOut) return $"{what} timed out (Settings → Build & test timeout).";
        if (run.Lines.Any(l => l.Contains("Could not execute because the specified command or file was not found", StringComparison.OrdinalIgnoreCase) ||
                               l.Contains("No executable found matching command \"dotnet-ef\"", StringComparison.OrdinalIgnoreCase)))
            return "dotnet ef isn't installed. Install it with: dotnet tool install --global dotnet-ef";
        var errors = Errors(run.Lines);
        if (errors.Any(e => e.StartsWith("Build failed", StringComparison.OrdinalIgnoreCase)))
            return $"{what}: the build failed. Run dotnet build on the startup project to see the errors.";
        var detail = errors.Count > 0 ? string.Join("\n", errors.Take(8))
            : string.Join("\n", run.Lines.Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(8));
        return $"{what} failed (exit code {run.ExitCode}).\n{detail}".TrimEnd();
    }
}
