using System.Diagnostics;

namespace TicketFlow.Core.Migrations;

public sealed record MigrationView(string Id, string Name, bool Applied);

/// <summary>
/// The result of one button press on the Migrations page. <see cref="Ok"/> false with <see cref="Error"/> is an expected
/// failure (no access, database missing, build failed…) shown on the page together with <see cref="Log"/>.
/// </summary>
public sealed class MigrationRun
{
    public required string Action { get; init; } // pending | script | apply
    public required string Repo { get; init; }
    public required string Context { get; init; }
    public required string Environment { get; init; }
    public DbTarget? Target { get; set; }
    public bool Ok { get; set; }
    public string? Error { get; set; }

    /// <summary>Every migration of the context, oldest first, with its applied state in the target database.</summary>
    public List<MigrationView> Migrations { get; set; } = [];
    public List<string> Pending { get; set; } = [];
    public string? LastApplied { get; set; }

    /// <summary>Apply only: the migrations that are now in the database and weren't before (also after a failure).</summary>
    public List<string> Applied { get; set; } = [];
    public string? Sql { get; set; }
    public List<string> Commands { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public List<string> Log { get; set; } = [];
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.Now;
    public double Seconds { get; set; }
}

public sealed record MigrationActivity(string Action, string Repo, string Context, string Environment, DateTimeOffset StartedAt);

public sealed class MigrationBusyException(string message) : Exception(message);

/// <summary>
/// The Migrations page: shows and applies a DbContext's pending EF Core migrations against an environment, using the code
/// as it is in the working copy (no git, no GitHub). Nothing runs on its own. Each action connects first (so access
/// problems are explained), then lists with dotnet ef and checks the applied state it reports against the database's own
/// history table, so a design-time factory that ignored --connection can't make it act on another database.
/// </summary>
public sealed class MigrationService(Workspace w, DbConnectionStore store, IEfRunner ef, ISqlProbe probe)
{
    private const int MaxLog = 3000;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Holds Ticket Flow's operation lock while dotnet ef builds in the working copy, so no branch switch or Build &amp; test
    /// runs underneath it. Null when another operation is running.
    /// </summary>
    public Func<string, IDisposable?> Lease { get; set; } = _ => new Released();

    public MigrationActivity? Running { get; private set; }

    /// <summary>The last apply (kept so a page reload still shows what happened).</summary>
    public MigrationRun? LastApply { get; private set; }

    public RepoConfig Repo(string name) =>
        w.Config.Repos.FirstOrDefault(r => string.Equals(r.DisplayName, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Not a configured repository: {name}");

    public EfDetection Detect(string repoName)
    {
        var rc = Repo(repoName);
        return EfContextDetector.Detect(rc.DisplayName, rc.Path, store.Get(rc.Path).StartupProjects);
    }

    public Task<MigrationRun> PendingAsync(string repo, string context, string environment, CancellationToken ct) =>
        RunAsync("pending", repo, context, environment, ct, async (run, c, cs, log) =>
        {
            await ListAsync(run, c, cs, build: true, log, ct);
        });

    public Task<MigrationRun> ScriptAsync(string repo, string context, string environment, CancellationToken ct) =>
        RunAsync("script", repo, context, environment, ct, async (run, c, cs, log) =>
        {
            if (!await ListAsync(run, c, cs, build: true, log, ct)) return;
            if (run.Pending.Count == 0)
            {
                run.Sql = "-- Nothing pending";
                return;
            }
            var file = Path.Combine(Path.GetTempPath(), $"ticketflow-migrations-{Guid.NewGuid():N}.sql");
            try
            {
                var r = await Ef(run, c, log, ["migrations", "script", run.LastApplied ?? "0", run.Pending[^1], "--output", file,
                    .. EfCli.Common(c.Root, c.Info, connectionString: null, build: false)], ct); // script has no --connection
                if (!r.Ok) Fail(run, EfCli.Failure("Generating the SQL", r));
                else run.Sql = log.Apply(await File.ReadAllTextAsync(file, ct));
            }
            finally
            {
                try { File.Delete(file); } catch { /* temp file */ }
            }
        });

    /// <summary>
    /// Applies exactly the migrations the user reviewed: refuses when the pending list changed since, and updates to
    /// <paramref name="target"/> (the last of them) so a migration that appeared later is never applied unseen. Not
    /// cancellable: it runs to completion even if the browser goes away.
    /// </summary>
    public async Task<MigrationRun> ApplyAsync(string repo, string context, string environment, string target, IReadOnlyList<string> expectedPending)
    {
        var result = await RunAsync("apply", repo, context, environment, CancellationToken.None, async (run, c, cs, log) =>
        {
            if (!await ListAsync(run, c, cs, build: true, log, CancellationToken.None)) return;
            if (!run.Pending.SequenceEqual(expectedPending, StringComparer.Ordinal))
            {
                Fail(run, "The pending migrations changed since you looked. Nothing was applied; review the list again.");
                return;
            }
            if (run.Pending.Count == 0)
            {
                Fail(run, "Nothing is pending.");
                return;
            }
            if (!string.Equals(run.Pending[^1], target, StringComparison.Ordinal))
            {
                Fail(run, $"{target} isn't the last pending migration. Nothing was applied.");
                return;
            }

            var before = run.Migrations.Where(m => m.Applied).Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            var update = await Ef(run, c, log, ["database", "update", target, .. EfCli.Common(c.Root, c.Info, cs, build: false)], CancellationToken.None);

            // whatever happened, read the database again: a failure part-way may have applied some of them
            var pendingBefore = run.Pending.ToList();
            var after = await ListAsync(run, c, cs, build: false, log, CancellationToken.None);
            run.Applied = run.Migrations.Where(m => m.Applied && !before.Contains(m.Id)).Select(m => m.Id).ToList();
            if (update.Ok && !after) run.Error = "dotnet ef database update finished, but reading the database again failed: " + run.Error;
            else if (!update.Ok) Fail(run, EfCli.Failure("dotnet ef database update", update) +
                                     (run.Applied.Count > 0 ? $"\nApplied before it failed: {string.Join(", ", run.Applied)}" : ""));
            else if (after && run.Pending.Intersect(pendingBefore).Any())
                Fail(run, $"dotnet ef finished, but these are still pending: {string.Join(", ", run.Pending.Intersect(pendingBefore))}");
        });
        LastApply = result;
        return result;
    }

    // ------------------------------------------------------------------ plumbing

    private sealed record Ctx(string Root, EfContextInfo Info, string Connection);

    private async Task<MigrationRun> RunAsync(string action, string repo, string context, string environment, CancellationToken ct,
        Func<MigrationRun, Ctx, string, Redactor, Task> body)
    {
        var rc = Repo(repo);
        var detection = EfContextDetector.Detect(rc.DisplayName, rc.Path, store.Get(rc.Path).StartupProjects);
        var info = detection.Contexts.FirstOrDefault(c => c.Id == context)
                   ?? throw new ArgumentException($"{context} isn't a DbContext with migrations in {rc.DisplayName}");
        var cs = store.Connection(rc.Path, environment, context)
                 ?? throw new ArgumentException($"No connection string for {info.Name} in {environment} yet");

        if (!await _gate.WaitAsync(0, ct))
            throw new MigrationBusyException(Running is { } r ? $"Already running: {r.Action} for {r.Repo} ({r.Environment})" : "A migrations action is already running.");
        var sw = Stopwatch.StartNew();
        var run = new MigrationRun { Action = action, Repo = rc.DisplayName, Context = context, Environment = environment, Target = SqlTarget.Describe(cs) };
        try
        {
            using var lease = Lease($"Migrations: {Verb(action)} {info.Name} in {rc.DisplayName} ({environment})")
                              ?? throw new MigrationBusyException("Another action is running; try again when it has finished.");
            Running = new MigrationActivity(action, rc.DisplayName, context, environment, run.StartedAt);
            var redact = new Redactor(SqlTarget.Secrets(cs));
            run.Ok = true;
            run.Warnings.AddRange(info.Notes);
            await body(run, new Ctx(Path.GetFullPath(rc.Path), info, cs), cs, redact);
            return run;
        }
        finally
        {
            Running = null;
            run.Seconds = sw.Elapsed.TotalSeconds;
            if (run.Log.Count > MaxLog) run.Log = [$"… {run.Log.Count - MaxLog} earlier lines not shown", .. run.Log.TakeLast(MaxLog)];
            _gate.Release();
        }
    }

    /// <summary>Connects, lists with dotnet ef and cross-checks; fills the run. False (and the run failed) when any step fails.</summary>
    private async Task<bool> ListAsync(MigrationRun run, Ctx c, string cs, bool build, Redactor redact, CancellationToken ct)
    {
        var connected = await probe.ProbeAsync(cs, ct);
        run.Target = connected.Target;
        if (!connected.Ok) return Fail(run, connected.Error!);

        var r = await Ef(run, c, redact, ["migrations", "list", "--json", .. EfCli.Common(c.Root, c.Info, cs, build)], ct);
        if (!r.Ok) return Fail(run, EfCli.Failure("dotnet ef migrations list", r));
        List<EfMigration> list;
        try { list = EfCli.ParseList(r.Lines); }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return Fail(run, $"Could not read dotnet ef's migrations list: {ex.Message}");
        }

        if (list.Any(m => m.Applied is null))
        {
            var why = EfCli.Warnings(r.Lines).Concat(EfCli.Errors(r.Lines)).ToList();
            return Fail(run, "dotnet ef could not read the database, so it can't tell what is pending." +
                             (why.Count > 0 ? "\n" + string.Join("\n", why.Take(6)) : ""));
        }

        // the database's own history must agree with what dotnet ef reported, or ef talked to another database
        var differ = list.Where(m => m.Applied!.Value != connected.AppliedIds!.Contains(m.Id)).Select(m => m.Id).ToList();
        if (differ.Count > 0)
            return Fail(run, $"dotnet ef reported a different applied state than {run.Target} has ({string.Join(", ", differ.Take(5))}" +
                             $"{(differ.Count > 5 ? ", …" : "")}). Its design-time factory may be ignoring --connection. Nothing was changed.");

        run.Migrations = list.Select(m => new MigrationView(m.Id, m.Name, m.Applied!.Value)).ToList();
        run.Pending = list.Where(m => m.Applied == false).Select(m => m.Id).ToList();
        run.LastApplied = list.LastOrDefault(m => m.Applied == true)?.Id;
        // EF applies in id order; a pending one older than an applied one means branches were merged out of order
        var firstPending = list.FindIndex(m => m.Applied == false);
        if (firstPending >= 0 && list.Skip(firstPending).Any(m => m.Applied == true))
            run.Warnings.Add("Some pending migrations are older than migrations already applied (merged out of order); EF will still apply them.");
        return true;
    }

    private async Task<EfRunResult> Ef(MigrationRun run, Ctx c, Redactor redact, List<string> args, CancellationToken ct)
    {
        run.Commands.Add(EfCli.Display(args, redact));
        run.Log.Add("> " + run.Commands[^1]);
        var timeout = TimeSpan.FromMinutes(Math.Clamp(w.Config.CheckTimeoutMinutes, 1, 240));
        var (r, log) = await EfCli.RunAsync(ef, c.Root, args, c.Info, c.Connection, redact, timeout, ct);
        run.Log.AddRange(log);
        return r;
    }

    private static bool Fail(MigrationRun run, string error)
    {
        run.Ok = false;
        run.Error = error;
        return false;
    }

    private static string Verb(string action) => action switch { "apply" => "applying", "script" => "scripting", _ => "listing" };

    private sealed class Released : IDisposable
    {
        public void Dispose() { }
    }
}
