using System.Text.Json.Nodes;
using Shouldly;
using TicketFlow.Core;
using TicketFlow.Core.Release;
using TicketFlow.Core.Reviews;

namespace TicketFlow.Tests;

public class ReleaseNotesTests
{
    [Fact]
    public void Tickets_are_found_in_any_common_spelling()
    {
        ReleaseNotes.Tickets("fix(FN-6752): x (#6863)", ["FN"]).ShouldBe(["FN-6752"]);
        ReleaseNotes.Tickets("Fn 6573 remove path ignore (#299)", ["FN"]).ShouldBe(["FN-6573"]);
        ReleaseNotes.Tickets("Merge pull request #284 from org/FN-5135_2\n\nfn_5136 and FN-5135", ["FN", "OPS"]).ShouldBe(["FN-5135", "FN-5136"]);
        ReleaseNotes.Tickets("UNFN-12 SFN12 FN-0012", ["FN"]).ShouldBe(["FN-12"]);
        ReleaseNotes.Tickets("FN-1", []).ShouldBeEmpty();
    }

    [Fact]
    public void Merge_commits_show_the_pr_title()
    {
        // the fields of git log --format=%x1e%H%x1f%an%x1f%aI%x1f%s%x1f%b%x1f, then --name-only's file list
        static string Rec(params string[] f) => "\u001e" + string.Join("\u001f", f);
        var log = Rec("aaa", "Ann", "2026-11-01T10:00:00+10:00", "Merge pull request #284 from org/FN-5135_2",
                      "Add invoice export\n\nCo-authored-by: B <b@x>", "\n\nsrc/a.cs\nsrc/b.cs\n") +
                  Rec("bbb", "Bob", "2026-11-02T10:00:00+10:00", "fix(FN-7): null ref (#12)", "", "\n\nsrc/c.cs\n");
        var commits = ReleaseNotes.ParseLog(log, ["FN"]);
        commits.Count.ShouldBe(2);
        commits[0].Title.ShouldBe("Add invoice export (#284)");
        commits[0].Body.ShouldBe("Add invoice export"); // trailers dropped
        commits[0].Files.ShouldBe(["src/a.cs", "src/b.cs"]);
        commits[0].Tickets.ShouldBe(["FN-5135"]);
        commits[1].Title.ShouldBe("fix(FN-7): null ref (#12)");
        commits[1].Files.ShouldBe(["src/c.cs"]);
    }

    [Fact]
    public void Summary_text_has_a_line_per_change_with_its_tickets()
    {
        var repos = new List<ReleaseRepoChanges>
        {
            new("api", "origin/master", "v[0-9]*", "v2.0.0", null, 3, [Commit("FN-1"), Commit("FN-2"), Commit("FN-3")], null),
            new("web", "origin/master", "v[0-9]*", "v1.0.0", null, 0, [], null),
            new("infra", "origin/master", "v[0-9]*", null, null, 0, [], "no release tag matching v[0-9]* on origin/master"),
        };
        var output = JsonNode.Parse("""
            { "repos": [ { "repo": "API", "changes": [
                { "description": "Invoices can be exported to Xero.", "tickets": ["fn-1", "FN-2", "FN-1"] },
                { "description": "Build pipeline updated", "tickets": [] } ] } ] }
            """);
        ReleaseNotes.FormatSummary(repos, output).ShouldBe(
            "- api\n" +
            "-- Invoices can be exported to Xero (FN-1, FN-2)\n" +
            "-- Build pipeline updated\n" +
            "\n" +
            "- web\n" +
            "-- No unreleased changes since v1.0.0\n" +
            "\n" +
            "- infra\n" +
            "-- Skipped: no release tag matching v[0-9]* on origin/master\n");
    }

    [Fact]
    public void No_tools_mode_gives_claude_nothing_but_the_prompt()
    {
        var args = ClaudeCli.Args(new ClaudeRunRequest("claude.exe", ".", "p", null, null, TimeSpan.FromMinutes(1), new Dictionary<string, string>(), "log")
        {
            Mode = ReviewMode.NoTools,
            Schema = ReleaseNotes.Schema,
            SystemPrompt = ReleaseNotes.SystemPrompt,
        });
        string After(string flag) => args[args.IndexOf(flag) + 1];
        After("--tools").ShouldBe("");
        After("--setting-sources").ShouldBe("local");
        After("--json-schema").ShouldBe(ReleaseNotes.Schema);
        After("--append-system-prompt").ShouldBe(ReleaseNotes.SystemPrompt);
        args.ShouldNotContain("--allowedTools");
        args.ShouldNotContain("--add-dir");
    }

    private static ReleaseCommit Commit(string ticket) =>
        new("0123456789", "A", DateTimeOffset.Now, $"feat({ticket}): x", "", [], [ticket]);
}

public class ReleaseServiceTests
{
    private sealed class FakeClaude(Func<ClaudeRunRequest, ClaudeRunResult> respond) : IClaudeRunner
    {
        public List<ClaudeRunRequest> Calls { get; } = [];

        public Task<ClaudeRunResult> RunAsync(ClaudeRunRequest req, Action<string> onProgress, CancellationToken ct)
        {
            Calls.Add(req);
            return Task.FromResult(respond(req));
        }
    }

    private static async Task Commit(Harness h, string repo, string file, string message, string? tag = null)
    {
        await h.Write(repo, file, Guid.NewGuid().ToString());
        await h.Run(h.Work(repo), "add", "--", file);
        await h.Run(h.Work(repo), "commit", "--quiet", "-m", message);
        if (tag is not null) await h.Run(h.Work(repo), "tag", tag);
        await h.Run(h.Work(repo), "push", "--quiet", "--tags", "origin", "master");
    }

    [Fact]
    public async Task Lists_commits_since_the_last_release_tag_and_summarises_only_repos_with_changes()
    {
        await using var h = await Harness.CreateAsync("api", "web", "infra");
        var cfg = h.W.Config;
        cfg.TicketPrefixes = ["FN"];
        cfg.Reviews.ClaudePath = typeof(ReleaseServiceTests).Assembly.Location; // any existing file "is" claude for the fake
        h.W.ConfigStore.Save(cfg);

        await Commit(h, "api", "one.txt", "feat(FN-1): first feature", "v1.0.0");
        await Commit(h, "api", "comp.txt", "chore: component release", "API-Component-v9.0.0"); // not a release of the repo
        await Commit(h, "api", "two.txt", "fix(FN-2): broken export (#12)");
        await Commit(h, "web", "w.txt", "feat(FN-3): web thing", "v2.0.0");
        await h.W.RescanAllAsync();

        var claude = new FakeClaude(_ => new ClaudeRunResult(true, null, JsonNode.Parse("""
            { "repos": [ { "repo": "api", "changes": [ { "description": "Export works again", "tickets": ["FN-2"] },
                                                       { "description": "Component release", "tickets": [] } ] } ] }
            """), 0.01, 1, "claude-haiku", 0));
        var svc = new ReleaseService(h.W, claude, Path.Combine(h.Root, "_data", "release-summary"));

        var list = await svc.CommitsAsync(["web", "infra", "api"], fetch: true, CancellationToken.None);
        list.Warnings.ShouldBeEmpty();
        list.Repos.Select(r => (r.Repo, r.Tag, r.Commits)).ShouldBe([("api", "v1.0.0", 2), ("web", "v2.0.0", 0), ("infra", null, 0)]);
        list.Text.ShouldBe(
            "- api (2 commits since v1.0.0)\n" +
            "-- fix(FN-2): broken export (#12)\n" +
            "-- chore: component release\n" +
            "\n" +
            "- web (no changes since v2.0.0)\n" +
            "\n" +
            "- infra\n" +
            "-- Skipped: no release tag matching v[0-9]* on origin/master\n");

        var summary = await svc.SummariseAsync(["api", "web"], fetch: false, CancellationToken.None);
        claude.Calls.Count.ShouldBe(1);
        var call = claude.Calls[0];
        call.Mode.ShouldBe(ReviewMode.NoTools);
        call.Prompt.ShouldContain("### api");
        call.Prompt.ShouldContain("Subject: fix(FN-2): broken export (#12)");
        call.Prompt.ShouldContain("Tickets: FN-2");
        call.Prompt.ShouldNotContain("### web"); // nothing unreleased there
        call.Prompt.ShouldNotContain("first feature"); // already released
        summary.Text.ShouldBe(
            "- api\n" +
            "-- Export works again (FN-2)\n" +
            "-- Component release\n" +
            "\n" +
            "- web\n" +
            "-- No unreleased changes since v2.0.0\n");
        summary.CostUsd.ShouldBe(0.01);
    }

    [Fact]
    public async Task A_repo_can_use_its_own_release_tag_pattern_and_fetch_picks_up_new_tags()
    {
        await using var h = await Harness.CreateAsync("api");
        await Commit(h, "api", "one.txt", "feat(PROJ-1): one", "release-2026.1");
        await Commit(h, "api", "two.txt", "feat(PROJ-2): two");
        var cfg = h.W.Config;
        cfg.Repos[0].ReleaseTagPattern = "release-*";
        h.W.ConfigStore.Save(cfg);
        await h.W.RescanAllAsync();

        // a teammate tags the release on origin; only a fetch sees it
        await h.TeammateCommit("api", "three.txt", "x");
        var teammate = Path.Combine(h.Root, "api", "teammate");
        await h.Run(teammate, "tag", "release-2026.2");
        await h.Run(teammate, "push", "--quiet", "origin", "release-2026.2");

        var svc = new ReleaseService(h.W, new FakeClaude(_ => throw new InvalidOperationException()), Path.Combine(h.Root, "_data", "rs"));
        (await svc.CommitsAsync(["api"], fetch: false, CancellationToken.None)).Repos[0].Tag.ShouldBe("release-2026.1");
        var fetched = await svc.CommitsAsync(["api"], fetch: true, CancellationToken.None);
        fetched.Repos[0].Tag.ShouldBe("release-2026.2");
        fetched.Repos[0].Commits.ShouldBe(0);

        await Should.ThrowAsync<ArgumentException>(() => svc.CommitsAsync(["nope"], false, CancellationToken.None));
        await Should.ThrowAsync<ArgumentException>(() => svc.CommitsAsync([], false, CancellationToken.None));
    }
}
