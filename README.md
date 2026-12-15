# Ticket Flow

*(repo: `ai-built-ticket-flow`. Built with Claude Code.)*

A local tool for working on several tickets at once across several repos. You never switch branches by hand. Each ticket is a set of `wip/<key>` branches, one per repo. The tool moves each ticket through these stages:

**Unassigned → Working → Parked → In review → Ready → Completed (archive)**

Every action shows a step-by-step preview before it runs. Anything it discards or deletes is backed up first and can be restored.

Ticket keys look like `PROJ-1234`. Jira links are built in, but any tracker that uses `KEY-123` style keys works.

Each ticket has a type: `feat`, `fix` or `chore`. The commit message is `<type>(PROJ-1234): description`. The ticket number is optional. If you leave it empty, the work goes to a virtual ticket named after the description (`Tidy build scripts` → `wip/tidy-build-scripts`, pushed as `chore/tidy-build-scripts`). Its commit message has no scope, for example `chore: Tidy build scripts`, and it has no Jira link.

![The board: unassigned changes, repo cards, and tickets grouped by stage](docs/screenshots/board.png)

## Run it

```
start.cmd        # Windows
./start.sh       # macOS / Linux
```

The start script builds the UI the first time, starts the server on `http://127.0.0.1:5199` and opens your browser through a one-time sign-in link. The server only answers on loopback. The link sets a cookie, and API calls without that cookie are rejected. If you open the page later and see the "Open Ticket Flow from its link" screen, use the link printed in the console window.

Requirements:

- .NET 10 SDK
- Node 18+ (to build the UI)
- git
- the GitHub CLI (`gh`), logged in to the account that should author the PRs
- optional: [Claude Code](https://claude.com/claude-code) (`claude`), for the PR and ticket reviews

Set the `gh` account under Settings → GitHub account.

Ticket Flow is developed and used on Windows. The .NET server, git handling and UI are cross-platform, and macOS/Linux are supported on a best-effort basis (`start.sh`, `open`/`xdg-open` for **Open folder**). Paths below use the Windows names: `%APPDATA%` and `%LOCALAPPDATA%` are .NET's ApplicationData and LocalApplicationData folders, which are under `~/.config` and `~/.local/share` on Linux.

On first run, open **Settings**:

1. Add your repos by path, or use **Find repos in folder**. Their order is the merge order that **Complete** uses.
2. Check **Never commit these files**. By default Ticket Flow reads the deny regex from the Claude Code `PreToolUse` hook in `~/.claude/settings.json` (`grep -qiE '<regex>' && … "deny"`) on every scan. Files Claude may not touch are therefore never committed or discarded, and the list follows any edit to the hook. You can add extra globs. A live preview shows which of your current changes would be excluded. Turn the hook off with `"excludeFromClaudeHook": false`, or point `claudeSettingsPath` at another settings file.
3. Optionally set the Jira browse URL.

## How it works

| You do | Ticket Flow does |
|---|---|
| Edit files on `master` | Shows them as **Unassigned** (red banner). Switching branches is blocked in that repo until they're assigned. |
| **Assign to ticket…** (`a`) | Takes a backup, then runs `git switch -c wip/PROJ-1234` in every selected repo. If PROJ-1234 is already in flight, it offers to add the changes to it or to create `PROJ-1234_2`. Each `_n` suffix is unique across every repo, on local and remote branches. |
| **Commit locally** (`c`) | Makes one commit, `feat(PROJ-1234): description`, that never includes excluded files. Then it switches back to `master` and fast-forwards it from origin. |
| **Resume / Re-open** (`r`) | Switches to the ticket's branches and undoes the commit, so the changes are uncommitted again. If another ticket has work in progress in that repo, it is committed first ("auto-park"). |
| **Move to PR / Update PRs** (`p`) | Squashes and rebases onto `origin/master` without touching your working copy. Then it pushes `feat/PROJ-1234` with `--force-with-lease` and creates or updates the PR (title only). It refuses if someone else pushed to the branch, unless you tick "Overwrite". |
| **Complete…** | Re-checks every PR. In configured repo order it squash-merges each one, pinned to the expected head sha, and deletes its remote branch. Only after every PR is merged does it delete the local `wip/` branches. Then it pulls `master` and archives the ticket. |
| **Rename…** | Changes the ticket number, e.g. `wip/PROJ-1234` → `wip/PROJ-5678`, by renaming the `wip/` branch in every repo of the ticket. Your files, commit, description and type stay as they are. Leave the number empty to name the work after its description instead. If the new number is already taken locally or on any repo's origin, the ticket gets the next free `_n` suffix. Only possible before the ticket is first pushed. |
| **Discard…** | Backs up first. Deleted branches are kept under `refs/ticket-flow/trash/…` and can be restored from **Recovery**. |
| **Build & test** (`t`) | Builds and runs the unit tests of every repo in the ticket, in your working copy. See below. |

Every action opens a preview like this first. Nothing runs until you confirm it:

<img src="docs/screenshots/move-to-pr.png" alt="Preview of Move to PR: the commit message, a warning, and the steps per repo" width="640">

**Excluded files** (your local config) travel with your working copy byte-for-byte on every switch. If the committed version on the target branch differs, your copy is kept and the tool warns you so you can review it.

**Rebase conflicts**: the "Move to PR" rebase runs off to the side. On a conflict nothing is pushed. **Rebase in working copy** (in the ticket's Changes tab) then leaves the repo mid-rebase so you can fix files in your editor and press **Continue** on the repo card.

**Backups** are commits built with a temporary index, so your files and index are never touched. They are stored under `refs/ticket-flow/backups/` and are local only (never pushed). **Fetch all** prunes them after the retention period.

**Build & test** works only on the active ticket, meaning one whose `wip/` branches are checked out in all of its repos (resume it first otherwise). It runs in your working copy, one repo at a time: the build first, then the unit tests (skipped if the build fails).

- **Other actions wait.** While it runs, every other action is blocked, so no branch can switch under the build. The banner and the ticket's **Checks** tab both show live output and a **Cancel** button. Cancel kills the whole process tree. Each command also stops after the timeout set in Settings (30 min by default).
- **What runs in each repo** (Settings shows what was detected for each repo):
  - .NET: `dotnet build` of the shallowest `.sln`/`.slnx`, then `dotnet test --no-build` for each unit test project in that solution. Projects named `…IntegrationTests`, `…E2E.Tests`, `…PerformanceTests`, `…Benchmarks` and so on don't run. A `global.json` that opts into Microsoft.Testing.Platform gets the `--project` syntax.
  - Node: `npm`/`yarn`/`pnpm` (chosen from the lockfile) runs the `build` and `test` scripts in the root `package.json`. `node_modules` must already be installed.
  - Per repo you can type your own build or test command (run with `cmd /c` on Windows or `/bin/sh -c` elsewhere, in the repo root), or `none` to skip that step.
- **The result** is kept per ticket. It shows as a chip on the ticket row (*checks pass* / *checks fail*), and in the **Checks** tab with failing tests, their assertion messages, compiler errors and the full output of each command. You also get a desktop notification when it finishes.
- **Staleness.** The result is marked *stale* once the ticket's code changes. It stays current through **Commit locally**, because the committed branch's git tree is compared with the tree that was tested.

## PR reviews (other people's PRs)

The **PR reviews** page lists the open PRs other people have in the repos you watch. Claude Code reviews each one and shows the result there.

![A PR re-review: your earlier requests checked off, what the change does, and new concerns with file and line](docs/screenshots/pr-review.png)

- **Turn it on per repo:** tick **Review others' PRs** under Settings → Repositories. Only those repos are polled.
- **When it polls:** on the same tick and interval as the PR status poll. **Poll now** on a repo's section polls just that repo right away.
- **What gets reviewed:** every new head commit, once. A commit that has already been reviewed isn't reviewed again unless you press **Re-run**. A failed or cancelled review is also retried only by hand. Drafts wait until they're marked ready. PRs opened by bots (dependabot etc.) follow the **Bot PRs** setting: **Hidden** (the default) leaves them out of the list entirely, **Manual** lists them for **Review now**, and **Auto** reviews them like any other PR. Reviews run one at a time, never through the op queue, so they don't block your own actions.
- **What you get:** what the change does, a verdict and risk level, and concerns with their severity and file:line. Each PR has a link to its **Files changed** page on GitHub. You also get a desktop notification when a review finishes.
- **After you request changes:** when new commits arrive, Claude is given your review comment, your inline threads (with the replies) and a diff since the commit you reviewed. It reports whether each of your requests was **addressed / partially / not addressed / unclear**, then reviews everything else again.
- **How Claude runs:** `claude -p` runs headless in `%LOCALAPPDATA%\ticket-flow\pr-reviews\<owner>-<repo>-<n>\`. There's no local checkout. Claude reads the PR from GitHub, and only through a generated `pr.sh` that makes GET requests for that one PR. The settings are:
  - `--tools Bash`, with only `./pr.sh` allowed
  - `--permission-mode dontAsk`, so anything else is denied instead of prompted
  - `--setting-sources local`, so your user settings' allow rules (e.g. `gh api *`) don't apply
  - `--strict-mcp-config` and `--no-session-persistence`

  Claude can't comment, approve, merge or push. `gh` runs as the GitHub account set in Settings. The prompt (`prompt.md`), the helper and each run's raw log are kept in that folder, and **Show transcript** shows a readable version.
- **Settings → PR reviews:** the claude.exe path (found automatically on PATH, in `~/.local/bin` or in the VS Code extension), model, timeout, maximum USD per review, Bot PRs and extra review instructions. Reviews use your Claude Code plan.
- **Where results live:** `pr-reviews.json` keeps the last 8 reviews per PR. They are dropped once the PR is no longer open.

### Reviewing your own ticket

You can review your own ticket at any point while it still has a local `wip/` branch: while you're working on it, after a local commit, or while it's in review. Press **Review** on any repo in the ticket's Changes tab, or use the drawer's **Review** tab. One review covers **every repo of the ticket together**, so it can catch mismatches between them (API vs. client, shared models, messages). The repo you started from is looked at first.

![The ticket drawer's Review tab: one review across the api and web repos](docs/screenshots/ticket-review.png)

- **What it reviews:** Ticket Flow snapshots each repo's changes into `pr-reviews\ticket-<KEY>\`: a diff against the merge base, and the ticket's version of each changed file. A checked-out repo includes your uncommitted work; a repo that isn't checked out uses its committed branch. Files you never commit are left out. Binary files and files over 512 KB are skipped. Snapshots wait for any running action to finish first.
- **What Claude can do:** only **Read, Grep and Glob**, with no Bash, over the snapshot and the ticket's repo folders (for surrounding code). Your user Claude settings are loaded, so your deny rules and protected-file hook still apply. On top of that, each repo gets absolute deny rules for your "never commit" globs and for your `Read(**/…)` deny rules, because relative rules don't reach those folders.
- **When it's stale:** the result is marked *stale* once the code changes, in the same way Build & test results are. A new run checks whether each concern from the previous run was fixed. Reviews are dropped when the ticket is completed or discarded.
- **Live test:** `TICKETFLOW_LIVE_CLAUDE=1 dotnet test --filter Live_review` runs a real Haiku review of a temporary ticket. It checks that the excluded file can't be read.

## Release (unreleased changes)

The **Release** page shows what's waiting to be released, as text you can paste into Slack. It doesn't create a release, and nothing on it runs until you press a button. There's no polling.

- **Pick the repos:** tick the repos to check. Ticket Flow remembers your ticks in this browser.
- **Last release:** the newest tag matching `v[0-9]*` that is reachable from `origin/<default branch>`. If a repo tags its releases another way, set **Release tags** for it under Settings → Repositories (a git glob such as `release-*`). A repo with no matching tag is reported as skipped.
- **Fetch first** (on by default) runs `git fetch --tags origin <default branch>` in each ticked repo, so new commits and tags are included. It's skipped, with a warning, while another action is running.
- **List commits** lists the first-parent commits since that tag, newest first, under each repo name, so a merged PR appears once. For a GitHub merge commit, the PR title is shown instead of "Merge pull request #…".
- **Summarise changes with Claude** gives Claude Code the commit messages and changed file names of every repo that has unreleased commits. Claude writes one line per change, under 15 words, with its ticket numbers:

  ```
  - agridigital-api
  -- Supplier fields are optional for buyer intake bulk imports (FN-6744)
  -- Unmanaged buyer receivals can be reversed (FN-6686)
  ```

  Claude may merge several commits or tickets into one line when they are the same change. It runs headless with **no tools at all**: no file, shell or network access, and no MCP servers. It uses the executable, model, timeout and budget from Settings → PR reviews. Only one summary runs at a time. **Cancel** stops it. The last prompt and run log are kept in `%LOCALAPPDATA%\ticket-flow\release-summary\`.

The result is shown as a bulleted list: each repo name in bold, with its changes nested under it. **Copy** puts it on the clipboard as formatted text, so it pastes into Slack as real bullets. Where formatting isn't supported it pastes as plain `•`/`◦` bullets. **Edit** lets you change the text before you copy it.

## Migrations (pending EF Core migrations)

The **Migrations** page shows the EF Core migrations that a database doesn't have yet, and applies them. It uses the code in your working copy as it is right now: it runs no git commands and makes no GitHub calls, and nothing runs until you press a button. There's no polling.

1. **Pick a repository.** Ticket Flow finds its DbContexts from the files on disk. It doesn't use Claude for this.
2. **Pick the DbContext** if the repo has more than one (orgs-and-users has two).
3. **Pick or add an environment.** Environments are names you choose (Dev, Stg, Preprod, Prod…), kept per repo, with one connection string per DbContext. The first time you use an environment for a DbContext, the page asks for its connection string. Mark an environment **Protected** to make Apply ask you to type its name. Names containing "prod" start out protected.
4. **View pending migrations.** Ticket Flow connects first. If the login fails, the database doesn't exist or you have no access, it says which, together with SQL Server's own message. It then runs `dotnet ef migrations list` and shows what is pending.
5. **Show SQL** (optional) shows the script for the pending range (`dotnet ef migrations script`).
6. **Apply…** shows the server, database, login and the migrations, in order, before anything runs. It then lists the pending migrations again and only goes ahead if they are exactly the ones you reviewed. It runs `dotnet ef database update <last one you reviewed>`, so a migration that appears in the meantime is never applied unseen. Once started, an apply runs to completion even if you close the page. Reopening the page shows its result.

**How a DbContext is found.** Each `*ModelSnapshot.cs` with `[DbContext(typeof(X))]` is one DbContext. The project that holds it is the migrations project (`--project`). X's declaration gives its namespace (`--context`); test projects are ignored, and if two classes share the name, the snapshot's `using`s decide. The startup project (`--startup-project`) is decided by the first of these rules that matches:

- **a.** An `IDesignTimeDbContextFactory<X>` in the DbContext's project or the migrations project, where the migrations project references `Microsoft.EntityFrameworkCore.Design`. The startup project is then the migrations project.
- **b.** The project that calls `MigrationsAssembly("<migrations assembly>")`.
- **c.** A web or exe project that references the migrations project.
- **d.** The migrations project itself.

**Detected as…** on the page shows the result and the rule that produced it. You can change the startup project there.

**Connection strings** are passed to `dotnet ef` with `--connection`. A design-time factory may instead read its connection string from an environment variable or a configuration key. The variable names it reads, as far as they can be seen in the factory's code, are set to the same connection string for the `dotnet ef` process only. If the factory still fails and the error names an environment variable it missed, that variable is set and the command runs once more.

Every action also checks the applied migrations `dotnet ef` reports against the database's own `__EFMigrationsHistory` table. If they differ, `dotnet ef` talked to another database, so the action stops with an error and nothing is applied.

- **What `dotnet ef` needs:** `dotnet ef` builds the startup project in your working copy, so other Ticket Flow actions wait while it runs, and it won't start while one is running. It uses a local `dotnet-ef` tool from `.config/dotnet-tools.json` if the repo has one, otherwise the global one (`dotnet tool install --global dotnet-ef`). Each command stops after the Build & test timeout in Settings.
- **Where connection strings live:** `db-connections.json` next to `config.json`, never in `config.json` itself. On Windows each connection string is encrypted with DPAPI for your Windows user; elsewhere the file is readable by you only. A connection string is only sent to the browser when you press **Show** or **Edit**. The password and the full connection string are replaced with `***` in every command and log line the page shows.
- **SQL Server only:** the connection check and the history cross-check use SQL Server.
- **Live test:** `TICKETFLOW_LIVE_EF=C:\code\some-repo dotnet test --filter Live_ef_list` builds that repo and runs the real `dotnet ef migrations list --no-connect` for each DbContext it finds. No database is touched.

Keyboard: `Ctrl+K` command palette · `j`/`k` move · `Enter` open · `Esc` close · `c` commit · `r` resume · `p` PR · `t` build & test · `a` assign. Deep link to a ticket: `/#PROJ-1234`.

## Where state lives

Everything in flight comes from git, so using git by hand alongside the tool is fine:

- Ticket description and type: `branch.wip/<key>.description` and `.ticketflowType` in each repo's `.git/config`.
- Last pushed sha and remote branch name: `.ticketflowPushed` and `.ticketflowRemote` in the same place.
- Migrations page environments and connection strings (encrypted): `%APPDATA%\ticket-flow\db-connections.json`.
- Config: `%APPDATA%\ticket-flow\config.json`. It's personal (your repo paths, GitHub account, Jira URL) and lives outside the repo, so it's never committed. On first run it's created from the checked-in [`config.example.json`](config.example.json), without the example's placeholder repos and Jira URL. Edit it in Settings, or by hand while the server is stopped. The example shows every field; anything you leave out takes the default shown there.
- Archive, op journal, trash index and login token: `%LOCALAPPDATA%\ticket-flow\`
- Latest Build & test result per in-flight ticket: `checks.json` in the same folder, with each command's full output under `check-logs\<key>\`. Results and logs of tickets no longer in flight are pruned on the next run.
- Set `TICKETFLOW_HOME` to put both folders somewhere else, which is useful for testing. Other environment variables: `TICKETFLOW_TOKEN` (fixed login token), `TICKETFLOW_NO_BROWSER` (don't open the browser on start) and `TICKETFLOW_LIVE_CLAUDE=1` (enables the live review test).

## Layout

```
src/TicketFlow.Core      git runner + porcelain parser, scanner, GitOps (backup, carry, off-tree rebase), PR reviews (Reviews/),
                         GitHub client (GraphQL status, REST create/merge/delete), dashboard derivation, operations
src/TicketFlow.Server    ASP.NET Core minimal API, SSE events, repo file watcher, PR poller, auth
web/                     React + Vite UI (builds into src/TicketFlow.Server/wwwroot)
tests/TicketFlow.Tests   unit tests + end-to-end workflows against real temp git repos and a fake GitHub
tools/screenshots        regenerates docs/screenshots from mock data (Playwright + installed Chrome)
```

Development: run the server (`dotnet run --project src/TicketFlow.Server`), then `cd web && npm run dev`. Open `http://localhost:5173/auth?t=<token from the console>`.

Screenshots: with `npm run dev` running in `web/`, run `npm install && node shoot.mjs` in `tools/screenshots/`. It renders the UI against the mock data in `fixtures.mjs` with your installed Chrome and rewrites `docs/screenshots/`.

Tests: `dotnet test`. The workflow tests create real repos with bare origins in `%TEMP%`.
