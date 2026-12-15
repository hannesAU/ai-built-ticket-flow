# Ticket Flow

*(repo: `ai-built-ticket-flow`. Built with Claude Code.)*

A local web tool for developers who work on several tickets at once across several git repos. It handles the branch juggling, pull requests, code reviews, release notes and database migrations around that work, so you don't switch branches or open PRs by hand.

## What it does

**Board.** Each ticket (`PROJ-1234`, or a plain description) is a set of `wip/<key>` branches, one per repo. Tickets move through **Working → Parked → In review → Ready → Completed**. One click commits, resumes, squashes and pushes a PR, or merges every PR of the ticket in repo order. Each action shows its steps before it runs, and anything it discards is backed up first. It also runs your build and unit tests for a ticket.

![The board: unassigned changes, repo cards, and tickets grouped by stage](docs/screenshots/board.png)

**PR reviews.** Claude Code reviews other people's open PRs in the repos you watch, read-only. After you request changes, it checks whether each request was addressed. You can also have it review your own ticket across all of its repos before you push.

![A PR re-review: earlier requests checked off, what the change does, and concerns with file and line](docs/screenshots/pr-review.png)

**Release.** Lists what each repo has merged since its last release tag. Claude can summarise the changes as one line each, ready to paste into Slack.

![The Release page: a summary of unreleased changes per repo](docs/screenshots/release.png)

**Migrations.** Shows which EF Core migrations a database is missing, for any DbContext in a repo and any environment you name (Dev, Stg, Prod…). It can show the SQL and apply them after a confirmation. Connection strings are stored encrypted, outside the repo.

![The Migrations page: two pending migrations on Stg, with their SQL](docs/screenshots/migrations.png)

## Run it

```
start.cmd        # Windows
./start.sh       # macOS / Linux
```

This builds the UI on first run, starts the server on `http://127.0.0.1:5199` (loopback only) and opens your browser with a one-time sign-in link. Add your repos under **Settings**.

Requirements: .NET 10 SDK, Node 18+, git, the GitHub CLI (`gh`, logged in). Optional: [Claude Code](https://claude.com/claude-code) for reviews and release summaries, and `dotnet-ef` for migrations. It's built and used on Windows; macOS and Linux are best-effort.

Your config lives in `%APPDATA%\ticket-flow\config.json` (see [`config.example.json`](config.example.json)). Ticket state is kept in git itself, so using git by hand alongside the tool is fine.

## Development

```
src/TicketFlow.Core      git, GitHub, reviews, release, migrations and the ticket operations
src/TicketFlow.Server    ASP.NET Core minimal API, SSE events, pollers, auth
web/                     React + Vite UI (builds into src/TicketFlow.Server/wwwroot)
tests/TicketFlow.Tests   unit and end-to-end tests against real temp git repos and a fake GitHub
tools/screenshots        regenerates docs/screenshots from mock data
```

- **Run:** `dotnet run --project src/TicketFlow.Server`, then `cd web && npm run dev`, and open `http://localhost:5173/auth?t=<token from the console>`.
- **Test:** `dotnet test`.
- **Screenshots:** with `npm run dev` running in `web/`, run `npm install && node shoot.mjs` in `tools/screenshots/`. It renders the UI in dark mode against the mock data in `fixtures.mjs` using your installed Chrome.
