using System.Text;
using TicketFlow.Core.Git;
using TicketFlow.Core.Reviews;

namespace TicketFlow.Core.Release;

public sealed record ReleaseRepoView(string Repo, string BaseRef, string TagPattern, string? Tag, DateTimeOffset? TagDate, int Commits, string? Error);

/// <summary>A text ready to paste (e.g. into Slack) plus what each repo contributed.</summary>
public sealed record ReleaseResult(string Text, List<ReleaseRepoView> Repos, List<string> Warnings)
{
    public double Seconds { get; init; }
    public double? CostUsd { get; init; }
    public string? Model { get; init; }
}

public sealed class ReleaseBusyException(string message) : Exception(message);

/// <summary>
/// The Release page. Nothing here runs on its own: every call comes from a button press, reads git (after an optional
/// fetch of origin/default and tags) and, for a summary, runs one tool-less Claude Code session over the commit messages.
/// </summary>
public sealed class ReleaseService(Workspace w, IClaudeRunner claude, string workDir)
{
    private readonly SemaphoreSlim _summaryGate = new(1, 1);

    /// <summary>True while a Ticket Flow operation runs; fetching then is skipped so it can't race the op's own git commands.</summary>
    public Func<bool> OpBusy { get; set; } = () => false;

    public bool SummaryRunning => _summaryGate.CurrentCount == 0;

    /// <summary>List commits: the commit titles since the last release, grouped by repo.</summary>
    public async Task<ReleaseResult> CommitsAsync(IReadOnlyList<string> repoNames, bool fetch, CancellationToken ct)
    {
        var started = DateTimeOffset.Now;
        var (repos, warnings) = await CollectAsync(repoNames, fetch, ct);
        return new ReleaseResult(ReleaseNotes.FormatCommits(repos), Views(repos), warnings) { Seconds = (DateTimeOffset.Now - started).TotalSeconds };
    }

    /// <summary>Summarise changes with Claude: one entry per change, under 15 words, with its ticket numbers.</summary>
    public async Task<ReleaseResult> SummariseAsync(IReadOnlyList<string> repoNames, bool fetch, CancellationToken ct)
    {
        if (!await _summaryGate.WaitAsync(0, ct)) throw new ReleaseBusyException("A summary is already running.");
        try
        {
            var started = DateTimeOffset.Now;
            var cfg = w.Config;
            var (exe, exeError) = ClaudeCli.Locate(cfg.Reviews.ClaudePath);
            if (exe is null) throw new InvalidOperationException(exeError ?? "Claude Code not found");

            var (repos, warnings) = await CollectAsync(repoNames, fetch, ct);
            var toSummarise = repos.Where(r => r.Error is null && r.Commits.Count > 0).ToList();
            if (toSummarise.Count == 0)
                return new ReleaseResult(ReleaseNotes.FormatSummary(repos, null), Views(repos), warnings)
                    { Seconds = (DateTimeOffset.Now - started).TotalSeconds };

            Directory.CreateDirectory(workDir);
            var prompt = ReleaseNotes.BuildPrompt(toSummarise, cfg.TicketPrefixes);
            await File.WriteAllTextAsync(Path.Combine(workDir, "prompt.md"), prompt, new UTF8Encoding(false), ct);
            var run = await claude.RunAsync(
                new ClaudeRunRequest(exe, workDir, prompt, cfg.Reviews.Model, cfg.Reviews.MaxBudgetUsd,
                    TimeSpan.FromMinutes(Math.Clamp(cfg.Reviews.TimeoutMinutes, 1, 240)), new Dictionary<string, string> { ["NO_COLOR"] = "1" },
                    Path.Combine(workDir, "last-run.jsonl"))
                {
                    Mode = ReviewMode.NoTools,
                    Schema = ReleaseNotes.Schema,
                    SystemPrompt = ReleaseNotes.SystemPrompt,
                },
                _ => { }, ct);
            if (!run.Ok || run.Output is null) throw new InvalidOperationException($"Claude could not summarise the changes: {run.Error ?? "no answer"}");
            return new ReleaseResult(ReleaseNotes.FormatSummary(repos, run.Output), Views(repos), warnings)
            {
                Seconds = (DateTimeOffset.Now - started).TotalSeconds, CostUsd = run.CostUsd, Model = run.Model,
            };
        }
        finally
        {
            _summaryGate.Release();
        }
    }

    private async Task<(List<ReleaseRepoChanges> Repos, List<string> Warnings)> CollectAsync(IReadOnlyList<string> repoNames, bool fetch, CancellationToken ct)
    {
        if (repoNames.Count == 0) throw new ArgumentException("Tick at least one repository.");
        // configured order, whatever order the names came in
        var snaps = w.Snapshots.Where(s => repoNames.Contains(s.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        var unknown = repoNames.Where(n => !snaps.Any(s => string.Equals(s.Name, n, StringComparison.OrdinalIgnoreCase))).ToList();
        if (unknown.Count > 0) throw new ArgumentException($"Not a configured repository: {string.Join(", ", unknown)}");

        var warnings = new List<string>();
        if (fetch)
        {
            if (OpBusy())
                warnings.Add("Not fetched because an action is running; this uses origin as last fetched.");
            else
            {
                var results = await Task.WhenAll(snaps.Where(s => s.Ok && s.HasOriginDefault).Select(async s =>
                {
                    var g = new GitRepo(w.Git, s.Path);
                    var r = await g.TryAsync(["fetch", "--quiet", "--tags", "origin", s.DefaultBranch], ct: ct);
                    return r.Ok ? null : $"{s.Name}: fetch failed — {r.StdErr.Trim()}";
                }));
                warnings.AddRange(results.OfType<string>());
            }
        }

        var prefixes = w.Config.TicketPrefixes;
        var repos = await Task.WhenAll(snaps.Select(s => ReleaseNotes.CollectAsync(w.Git, s, prefixes, ct)));
        return (repos.ToList(), warnings);
    }

    private static List<ReleaseRepoView> Views(IEnumerable<ReleaseRepoChanges> repos) =>
        repos.Select(r => new ReleaseRepoView(r.Repo, r.BaseRef, r.TagPattern, r.Tag, r.TagDate, r.Total, r.Error)).ToList();
}
