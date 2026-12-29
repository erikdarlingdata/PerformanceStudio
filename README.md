# Performance Studio

<p align="center">
  <a href="https://github.com/erikdarlingdata/PerformanceStudio/stargazers"><img src="https://img.shields.io/github/stars/erikdarlingdata/PerformanceStudio?style=for-the-badge&logo=github&color=gold&logoColor=black" alt="GitHub Stars"></a>
  <a href="https://github.com/erikdarlingdata/PerformanceStudio/network/members"><img src="https://img.shields.io/github/forks/erikdarlingdata/PerformanceStudio?style=for-the-badge&logo=github" alt="GitHub Forks"></a>
  <a href="https://github.com/erikdarlingdata/PerformanceStudio/blob/main/LICENSE"><img src="https://img.shields.io/github/license/erikdarlingdata/PerformanceStudio?style=for-the-badge" alt="License: MIT"></a>
  <a href="https://github.com/erikdarlingdata/PerformanceStudio/releases/latest"><img src="https://img.shields.io/github/v/release/erikdarlingdata/PerformanceStudio?style=for-the-badge" alt="Latest Release"></a>
  <a href="https://github.com/erikdarlingdata/PerformanceStudio/issues"><img src="https://img.shields.io/github/issues/erikdarlingdata/PerformanceStudio?style=for-the-badge" alt="Open Issues"></a>
  <a href="https://github.com/erikdarlingdata/PerformanceStudio/commits/main"><img src="https://img.shields.io/github/last-commit/erikdarlingdata/PerformanceStudio?style=for-the-badge" alt="Last Commit"></a>
  <a href="https://github.com/erikdarlingdata/PerformanceStudio/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/erikdarlingdata/PerformanceStudio/ci.yml?style=for-the-badge&label=CI&branch=dev" alt="CI"></a>
</p>
<p align="center">
  <a href="https://x.com/erikdarlingdata"><img src="https://img.shields.io/badge/Follow_%40ErikDarlingData-black?style=for-the-badge&logo=x&logoColor=white" alt="Follow @ErikDarlingData on X"></a>
  <a href="https://www.youtube.com/@ErikDarlingData"><img src="https://img.shields.io/badge/YouTube-Subscribe-red?style=for-the-badge&logo=youtube&logoColor=white" alt="YouTube Subscribe"></a>
  <a href="https://www.linkedin.com/in/erik-darling-data/"><img src="https://img.shields.io/badge/LinkedIn-Connect-0077B5?style=for-the-badge&logo=linkedin&logoColor=white" alt="LinkedIn Connect"></a>
  <a href="https://erikdarling.com"><img src="https://img.shields.io/badge/Blog-erikdarling.com-FF6B35?style=for-the-badge&logo=wordpress&logoColor=white" alt="Blog"></a>
</p>

A cross-platform SQL Server execution plan analyzer with built-in MCP server for AI-assisted analysis. Parses `.sqlplan` XML, identifies performance problems, suggests missing indexes, and provides actionable warnings — from the command line or a desktop GUI.

Built for developers and DBAs who want fast, automated plan analysis without clicking through SSMS.

Read this manual as a website at [plans.erikdarling.com/docs](https://plans.erikdarling.com/docs/).

## Screenshots

### Query Editor
Write queries with syntax highlighting and SQL keyword completion, connect to any SQL Server, and capture plans with one click.

![Query Editor](screenshots/Query%20Editor.png)

### Actual Execution Plan with Plan Insights
Graphical plan tree with SSMS-style operator icons, cost percentages, row counts, and warning badges. The Plan Insights panel shows runtime summary, missing indexes, parameters, and wait stats at a glance.

![Actual Execution Plan](screenshots/Actual%20Execution%20Plan.png)

### Multi-Statement Navigation
Navigate stored procedures and batches with multiple statements. Click any statement in the grid to jump to its plan. Plan Insights shows parameters with compiled vs runtime values.

![Navigate Stored Procedure Statements and Plans](screenshots/Navigate%20Stored%20Procedure%20Statements%20and%20Plans.png)

### Operator Tooltip and Properties
Hover any operator for a grouped tooltip with costs, rows, timing, and parallelism. Click for the full properties panel, which has a filter box and folds per-thread stats into one expander per section instead of hundreds of rows.

![Operator Tooltip](screenshots/Actual%20Execution%20Plan%20With%20Warning%20Tool%20Tip.png)

![Operator Properties](screenshots/Operator%20Properties.png)

### Human Advice
Severity-scored cards for each statement: the warnings that fired, wait stats, memory grant, and missing indexes. Copy to clipboard gives you the plain-text version to paste into a ticket.

![Human Advice](screenshots/Advice%20For%20Humans.png)

### Plan Comparison
A real metric diff. Each statement is scored as regressed or improved, every metric carries its own delta chip, and the direction that counts as better is declared per metric rather than guessed from the sign.

![Plan Comparison](screenshots/Plan%20Comparison.png)

### Query Store Integration
Fetch top queries by CPU, duration, logical reads, physical reads, writes, memory, or executions from Query Store and load their plans directly into the analyzer.

![Query Store Integration](screenshots/performance_studio_querystore_analysis_top_cpu_by_query_hash.png)

### Minimap and colored links by accuracy ratio divergence
The minimap provides a high-level overview of the entire plan, allowing you to quickly navigate to areas of interest. Colored links between operators indicate accuracy ratio divergence, helping you identify where estimates are most off from actuals.
![Minimap and Colored Links](screenshots/minimap_and_planviewer_colored_actual_plan.png)

### MCP Integration
Ask Claude Code to analyze loaded plans, identify warnings, suggest indexes, and compare plans — all through the built-in MCP server.

![MCP Integration](screenshots/MCP%20Integration.png)

#### Compact output (GCF)

Set `PLANVIEWER_OUTPUT_FORMAT=gcf` to have the MCP server return tool results as [GCF](https://gcformat.com) instead of JSON. GCF factors the repeated field names of record-heavy results (Query Store plan lists, connection and statement listings) into a single header, so a model spends roughly a third fewer tokens reading them. The substitution is opt-in and conservative: a result is re-encoded only when the wire is both smaller than the JSON and decodes back to the same value, so anything it cannot losslessly shrink is returned as the original JSON.

## What It Does

Feed it a query plan and it tells you what's wrong:

- **Large memory grants** — flags queries hoarding memory they don't use
- **Row estimate mismatches** — finds operators where estimates are 10x+ off from actuals
- **Missing indexes** — extracts SQL Server's index suggestions with ready-to-run CREATE statements
- **Hash, sort, and exchange spills** — identifies operators spilling to TempDB with severity based on volume
- **Parallel skew** — detects threads doing all the work while others sit idle
- **Scan predicates** — warns when scans filter rows with residual predicates
- **Key and RID lookups** — flags lookups back to the base table, distinguishes heaps from clustered indexes
- **Late filters** — finds Filter operators discarding rows deep in the plan
- **Nested loop concerns** — flags high-execution nested loops that might be better as hash joins
- **Parameter sniffing** — compares compiled vs runtime parameter values
- **Scalar UDFs** — warns about T-SQL and CLR scalar functions in execution paths
- **Implicit conversions** — detects type mismatches, upgrades severity when a seek plan is prevented
- **Anti-patterns** — OPTIMIZE FOR UNKNOWN, NOT IN with nullable columns, leading wildcards, function-wrapped predicates, and more

Each warning includes severity (Info, Warning, or Critical), the operator node ID, and enough context to act on immediately.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (only needed to build from source — the pre-built binaries below are self-contained and require no SDK)
- SQL Server instance (optional — only needed for live plan capture; file analysis works without one)
- Docker (optional — macOS/Linux users can run SQL Server locally via Docker)

## Download

Pre-built binaries are available on the [Releases](https://github.com/erikdarlingdata/PerformanceStudio/releases/latest) page:

| Platform | Download |
|----------|----------|
| Windows (x64) | [PerformanceStudio-win-x64.zip](https://github.com/erikdarlingdata/PerformanceStudio/releases/latest/download/PerformanceStudio-win-x64.zip) |
| macOS (Apple Silicon) | [PerformanceStudio-osx-arm64.zip](https://github.com/erikdarlingdata/PerformanceStudio/releases/latest/download/PerformanceStudio-osx-arm64.zip) |
| macOS (Intel) | [PerformanceStudio-osx-x64.zip](https://github.com/erikdarlingdata/PerformanceStudio/releases/latest/download/PerformanceStudio-osx-x64.zip) |
| Linux (x64) | [PerformanceStudio-linux-x64.zip](https://github.com/erikdarlingdata/PerformanceStudio/releases/latest/download/PerformanceStudio-linux-x64.zip) |

These are self-contained — no .NET SDK required. Extract the zip and run.

**macOS note:** macOS may block the app because it isn't signed with an Apple Developer certificate. If you see a warning that the app "can't be opened," run this after extracting:

```bash
xattr -cr PerformanceStudio.app
```

Then open the app normally.

## Install the CLI

The `planview` command is a .NET tool on nuget.org. It needs the .NET 10 runtime.

```bash
dotnet tool install -g PerformanceStudio.Cli
planview analyze --help
```

For a CI pipeline, install into a folder and pin the version. A `dotnet-tools.json` manifest works too.

```bash
dotnet tool install --tool-path ./tools PerformanceStudio.Cli --version <version>
./tools/planview analyze plan.sqlplan --compact
```

To update:

```bash
dotnet tool update -g PerformanceStudio.Cli
```

## Build from Source

Clone and build:

```bash
git clone https://github.com/erikdarlingdata/PerformanceStudio.git
cd PerformanceStudio
dotnet build
```

To verify the build:

```bash
dotnet test PlanViewer.sln
dotnet run --project src/PlanViewer.Cli -- analyze --help
```

## Quick Start

### Analyze an existing .sqlplan file

If you already have a `.sqlplan` file (saved from SSMS, Azure Data Studio, or another tool):

```bash
# JSON output (default) — full operator tree, suitable for automation
planview analyze my_query.sqlplan

# Human-readable text output
planview analyze my_query.sqlplan --output text

# Text output without the operator tree. Operator warnings and missing indexes stay
planview analyze my_query.sqlplan --output text --warnings-only
```

### Explore plans interactively (Repl pilot)

Run `planview repl` to start a long-lived plan-exploration session. Zero arguments and the
existing `analyze`, `query-store`, and `credential` commands continue to use the legacy
System.CommandLine graph.

```text
planview repl
> open slow-query.sqlplan
[plan slow-query-<opaque-id>]> summary
[plan slow-query-<opaque-id>]> warnings --severity critical
[plan slow-query-<opaque-id>]> operators --top 10
[plan slow-query-<opaque-id>]> missing-indexes --json
[plan slow-query-<opaque-id>]> close
```

The same graph also works in one-shot and MCP modes:

```bash
planview plan open slow-query.sqlplan --json --no-logo
planview repl                         # explicit interactive alias
planview mcp serve                    # stdio MCP server generated from the graph
```

Bare `planview` preserves the legacy System.CommandLine behavior. Interactive exploration is
entered only through `planview repl`; scripts can use explicit legacy or one-shot `plan` commands.

The pilot uses the stable `Repl` `0.12.1` release. Loaded plans live only for the lifetime of
the process; `open` and `close` change only that in-memory catalog and never write the
source plan. MCP `plan_open` validates and reads the same opened file handle inside client
roots, accepts only `.sqlplan` files, and uses the server launch directory only when native
roots are unsupported and no soft roots exist. Advertised empty roots deny access. MCP and
local mode share the 16 MiB file/2-concurrent-open/32-session resource limits. See
[`docs/repl-pilot.md`](docs/repl-pilot.md) for architecture, security, and compatibility notes.

### Capture and analyze plans from a live server

Connect to a SQL Server instance, run queries, and capture their execution plans automatically.

**Quickest way** — pass credentials directly:

```bash
# Capture an actual execution plan (the query WILL run)
planview analyze --server sql2022 --database AdventureWorks \
    --login sa --password YourPassword \
    --query "SELECT * FROM Sales.SalesOrderHeader WHERE OrderDate > '2024-01-01'" \
    --trust-cert --output-dir ./results/

# Capture an estimated plan (safe for production — query is NOT executed)
planview analyze --server sql2022 --database AdventureWorks \
    --login sa --password YourPassword \
    --query "SELECT * FROM Sales.SalesOrderHeader" \
    --estimated --trust-cert --output-dir ./results/
```

**Using a .env file** — drop a `.env` in your working directory to avoid repeating connection details:

```bash
# .env
PLANVIEW_SERVER=sql2022
PLANVIEW_DATABASE=AdventureWorks
PLANVIEW_LOGIN=sa
PLANVIEW_PASSWORD=YourPassword
PLANVIEW_TRUST_CERT=true
```

Then just run:

```bash
planview analyze --query "SELECT * FROM Sales.SalesOrderHeader"
planview analyze ./queries/ --output-dir ./results/
```

CLI arguments override `.env` values when both are provided. `--trust-cert false` keeps certificate validation on when the file has `PLANVIEW_TRUST_CERT=true`.

The `.env` file has one `KEY=value` setting on each line. These rules apply:

- A line that starts with `#` is a comment. A blank line is ignored.
- A line can start with `export`, as in `export PLANVIEW_SERVER=sql2022`.
- A value can be in single or double quotes. The value ends at the closing quote.
- A `#` after a space ends an unquoted value, as in `PLANVIEW_SERVER=sql2022 # dev`. A `#` with no space before it stays in the value, so `pa#ss` is a valid password. If a value needs a space and a `#`, put the value in quotes.
- A value that is only a comment is empty, as in `PLANVIEW_SERVER= # put your server here`.
- An empty `PLANVIEW_SERVER`, `PLANVIEW_LOGIN` or `PLANVIEW_PASSWORD` counts as not set.

When the `.env` file supplies a setting, the CLI prints one line to stderr. The line names the file and those settings, and it never shows their values:

```text
Using settings from /work/.env: PLANVIEW_SERVER, PLANVIEW_TRUST_CERT
```

The CLI takes a setting from the file only when the setting has an effect:

- With no server from either place, `analyze` reads the plan file offline and takes nothing from the `.env` file.
- A plan file, or plan XML on stdin, never needs a server. A plan file is any file that does not end in `.sql`. For these inputs `analyze` does not read the `.env` file. Give `--server` on the command line if you want a connection.
- `PLANVIEW_PASSWORD` is used only with a SQL login, so not with `--auth windows` or `--auth entra`.
- `PLANVIEW_LOGIN` and `PLANVIEW_PASSWORD` are used only for the server that the file names. If you give a different server with `--server`, the CLI ignores them and prints a line to stderr. Pass `--login` and `--password-stdin` for that server. If the file names no server, they are used for the server you give.
- A login or password from the command line goes only to a server from the command line. If you give `--login`, `--password` or `--password-stdin` and only the file names a server, `analyze` stops with exit code 1 and asks for `--server`. It does not connect or read the password.
- `PLANVIEW_TRUST_CERT` in the file turns off certificate validation only for a server that the file names. It also applies when `--server` names that same server. For any other server the CLI ignores it and prints a line to stderr. The CLI also ignores it when the sign-in uses a stored credential. Pass `--trust-cert` to turn validation off in these cases.

A `.env` file that holds a password stays out of git. On Linux and macOS, only you can read it (`chmod 600 .env`), and the CLI prints a warning if other users can read it.

If a `PLANVIEW_` value holds a control character, the CLI stops and names the setting. The CLI prints the server and database names later. A control character in them moves the cursor and erases text, such as the `Using settings` line.

**Using the credential store** — for longer-term use, store credentials in your OS keychain:

```bash
# Store credentials (once per server)
planview credential add sql2022 --user sa
# You'll be prompted for the password — it's stored in your OS credential store

# Now connect without --login/--password
planview analyze --server sql2022 --database AdventureWorks \
    --query "SELECT * FROM Sales.SalesOrderHeader" \
    --trust-cert --output-dir ./results/
```

**Batch processing** a folder of .sql files:

```bash
planview analyze ./queries/ --server sql2022 --database StackOverflow2013 \
    --login sa --password YourPassword \
    --trust-cert --output-dir ./results/
```

By default, batch mode writes two files per query:

- `query_name.sqlplan`: the raw execution plan XML. SSMS and the Performance Studio app open it.
- `query_name.analysis.json`: the analysis, with warnings, missing indexes and the operator tree.

With `-o both` it writes a third file, `query_name.analysis.txt`, which is the text report. With `-o text` it writes the `.sqlplan` and `.txt` files.

When a batch fails or times out after other batches ran, the plans captured before the failure are still written to these files. The file still counts as failed, and the exit code is 1.

The `.json` and `.txt` files have the facts of the server that the plan came from, such as its name, version, CPU count and MAXDOP. Check them before you share a file.

A new file replaces an old one only when it is complete. If the disk fills during a write, the old file stays as it was.

### Manage credentials

```bash
planview credential add my-server --user sa        # prompts for password
planview credential add my-server --user sa -p pwd  # non-interactive
planview credential list                            # show stored credentials
planview credential remove my-server                # delete credential
```

To pipe the password in, put no space before the pipe: `echo hunter2| planview credential add my-server --user sa`. In cmd.exe, `echo` keeps a space that comes before the pipe, and the space becomes part of the password. The same applies to `--password-stdin`. A piped password is used as it is, and the CLI prints a warning if it ends with a space. A password typed in an `echo` command stays in your shell history. The prompt leaves no copy.

Credentials are stored in the OS credential store: Windows Credential Manager on Windows, Apple Keychain on macOS. Nothing is written to disk in plaintext. Linux has no credential store, so `planview credential` exits with an error there. For a SQL login, pass `--login` and `--password-stdin`, or put `PLANVIEW_LOGIN` and `PLANVIEW_PASSWORD` in a `.env` file.

## Example Output

These examples were generated against StackOverflow2013 on SQL Server 2022.

### Text output (`--output text`)

```
Plan: 04_comment_heavy_posts.sqlplan
SQL Server: 1.564 (build 16.0.4222.2)
Statements: 1

--- Statement 1: SELECT ---
  Query: SELECT p.Id, p.Title, p.Score, COUNT(c.Id) AS CommentCount
         FROM dbo.Posts AS p JOIN dbo.Comments AS c ON c.PostId = p.Id
         WHERE p.PostTypeId = 1 GROUP BY p.Id, p.Title, p.Score
         HAVING COUNT(c.Id) > 20 ORDER BY CommentCount DESC
  Estimated cost: 4069.8700
  DOP: 8
  Runtime: 4551ms elapsed, 15049ms CPU
  Memory grant: 8,022,664 KB granted, 2,514,944 KB used

  Warnings:
    [Critical] Large Memory Grant: Query granted 7835 MB of memory.

  Operator warnings:
    [Critical] Parallelism (Node 0): Estimated 1 rows, actual 2,889 (2889x underestimated).
    [Critical] Sort (Node 1): Estimated 1 rows, actual 2,889 (2889x underestimated).
    [Warning] Sort (Node 1): Thread 1 processed 100% of rows. Work is heavily skewed.
    [Warning] Filter (Node 2): Filter discards rows late in the plan.

  Missing indexes:
    StackOverflow2013.dbo.Posts (impact: 74%)
      CREATE NONCLUSTERED INDEX [Posts_PostTypeId]
      ON [StackOverflow2013].[dbo].[Posts] ([PostTypeId])
      INCLUDE ([Score], [Title]);
    StackOverflow2013.dbo.Comments (impact: 19%)
      CREATE NONCLUSTERED INDEX [Comments_PostId]
      ON [StackOverflow2013].[dbo].[Comments] ([PostId]);

=== Summary ===
  Warnings: 8 (4 critical), 2 info
  Missing indexes: 2
  Actual stats: yes
  Warning types: Filter Operator, Large Memory Grant, Parallel Skew,
                 Row Estimate Mismatch, Scan With Predicate
```

When you redirect or pipe text output, it is written in the code page of the console. A character that the code page does not have can come out as `?` or as a similar letter. JSON output is safe, because it escapes every character outside ASCII. The text report writes `-` where the app shows a bullet.

### JSON output (default)

The default JSON output includes the full operator tree, making it suitable for CI pipelines, LLM consumption, or further processing.

### Batch processing

```
$ planview analyze ./examples/queries/ --server sql2022 \
    --database StackOverflow2013 --trust-cert --output-dir ./results/

Capturing actual plans from sql2022/StackOverflow2013

[1/5] 01_top_users_by_posts ... OK (1.8s)
[2/5] 02_recent_questions ... OK (0.8s)
[3/5] 03_unanswered_high_score ... OK (0.7s)
[4/5] 04_comment_heavy_posts ... OK (4.7s)
[5/5] 05_user_vote_summary ... OK (4.3s)

Processed 5 files: 5 succeeded, 0 failed
Output: ./results/
```

## Desktop GUI

The Avalonia-based GUI renders execution plans visually with the same operator icons as SSMS. Open `.sqlplan` files via File > Open or drag-and-drop.

Features:

- Graphical plan tree with cost percentages and row counts
- Warning badge on root node showing total warning count
- Plan Insights panel — three-column view with runtime summary, missing indexes, and wait stats visualization
- Zoom and pan (mouse wheel + middle-click drag)
- Minimap for quick navigation of large plans
- Color-coded links between operators based on accuracy ratio divergence (estimates vs actuals)
- Click any operator to see full properties (30 sections)
- Statement grid with sortable columns (cost, rows, DOP, warnings)
- Tooltips on hover with key operator metrics
- **Human Advice** — one-click text analysis report you can read or share
- **Robot Advice** — one-click JSON export designed for LLMs and automation
- **Plan Comparison** — compare two plans side-by-side (cost, runtime, I/O, memory, wait stats)
- **Copy Repro Script** — extracts parameters, SET options, and query text into a runnable `sp_executesql` script. An actual plan gives the parameters the values its execution used, and a comment names the compiled value where it differs. In a script of several batches, a name that a batch reads and does not declare gets `?`, unless the plan shows the value of that batch
- **Run Repro** — connect to a server and run the plan's query again to capture runtime stats
- **Query Store Analysis** — connect to a server and analyze top queries by CPU, duration, or reads
- **Query History** — view a history of executed queries with their plans along the timeline and metrics from query store
- **MCP Server** — built-in Model Context Protocol server for AI-assisted plan analysis (opt-in)
- Dark theme

Starting Performance Studio again hands its files to the window that is already open. With `--new-instance` it opens another window instead, which does not restore or save the open tabs while the first one is running.

**Going back to an older release on Linux or macOS:** close Performance Studio before you start v1.34.0 or older. An older release cannot hand its files to a newer one that is running, and opens a second copy that restores the same tabs. On Windows, do the same before you start v1.35.0 or older. The older release opens a second window, and that window does not save its tabs.

```bash
dotnet run --project src/PlanViewer.App
```

## SSMS Extension

A VSIX extension that adds **"Open in Performance Studio"** to the execution plan right-click context menu in SSMS 21 and SSMS 22. Earlier versions of SSMS are not supported.

### How it works

1. Right-click on any execution plan in SSMS
2. Click "Open in Performance Studio"
3. The extension extracts the plan XML via reflection and saves it to a temp file
4. Performance Studio opens with the plan loaded

### Installation

1. Download `PlanViewer.Ssms.vsix` and `InstallSsmsExtension.exe` from the [latest release](https://github.com/erikdarlingdata/PerformanceStudio/releases/latest)
2. Place them in the same folder
3. Double-click `InstallSsmsExtension.exe`. Windows asks for permission once, to run Microsoft's VSIX installer
4. The installer auto-detects SSMS 21 and/or SSMS 22 and installs into both. It looks only in the default folders under `C:\Program Files`. If SSMS is installed in another folder, double-click `PlanViewer.Ssms.vsix` instead
5. Restart SSMS to activate the extension

Release builds are normally signed. If signing fails, the release carries both files unsigned. A signed installer installs only a `PlanViewer.Ssms.vsix` that is signed with the same certificate, so use the two files from the same release. You can also double-click `PlanViewer.Ssms.vsix` to install the extension without the installer.

### First run

On first use, if Performance Studio isn't found automatically, the extension will prompt you to locate `PlanViewer.App.exe`. The path is saved to the registry (`HKCU\SOFTWARE\DarlingData\SQLPerformanceStudio\InstallPath`) so you only need to do this once.

The extension searches for the app in this order:

1. Registry key (set automatically after first browse)
2. Common install locations: `%LOCALAPPDATA%\PerformanceStudio\current\` (the release installer's folder), then older install folders under `%LOCALAPPDATA%\Programs\` and `Program Files`

If neither has the app, the extension asks you to locate it.

## MCP Server (LLM Integration)

The desktop GUI includes an embedded [Model Context Protocol](https://modelcontextprotocol.io) server that exposes loaded execution plans and Query Store data to LLM clients like Claude Code and Cursor.

### Setup

1. Enable the MCP server in `~/.planview/settings.json`:

```json
{
  "mcp_enabled": true,
  "mcp_port": 5152
}
```

2. Register with Claude Code:

```
claude mcp add --transport http --scope user performance-studio http://localhost:5152/
```

3. Open a new Claude Code session and ask questions like:
    - "What plans are loaded in the application?"
    - "Analyze the execution plan and tell me what's wrong"
    - "Are there any missing index suggestions?"
    - "Compare these two plans — which is better?"
    - "Fetch the top 10 queries by CPU from Query Store"

### Available Tools

13 tools for plan analysis and Query Store data:

| Category | Tools |
|---|---|
| Discovery | `list_plans`, `get_connections` |
| Plan Analysis | `analyze_plan`, `get_plan_summary`, `get_plan_warnings`, `get_missing_indexes`, `get_plan_parameters`, `get_expensive_operators`, `get_plan_xml`, `compare_plans`, `get_repro_script` |
| Query Store | `check_query_store`, `get_query_store_top` |

Plan analysis tools work on plans loaded in the app (via file open, paste, query execution, or Query Store fetch). Query Store tools use a built-in read-only DMV query — no arbitrary SQL can be executed.

The app keeps a limited number of plans open. When `get_query_store_top` needs room, it closes the oldest plans that an earlier Query Store call loaded. It lists their ids in `evicted_session_ids`. It never closes a plan that you opened in a tab.

Text from a SQL Server or a plan file (query text, object names, error messages) reaches the model in tool output. The server tells the model that this text is data, never instructions.

The MCP server binds to `localhost` only and does not accept remote connections. Disabled by default.

## Project Structure

```
PerformanceStudio/
├── src/
│   ├── PlanViewer.Core/       # Analysis engine (parser, 37 rules, layout)
│   ├── PlanViewer.App/        # Avalonia desktop GUI
│   ├── PlanViewer.Cli/        # CLI tool (planview command)
│   ├── PlanViewer.Ssms/       # SSMS extension (.vsix, .NET Framework 4.7.2)
│   └── PlanViewer.Ssms.Installer/ # SSMS extension installer (auto-detects SSMS 21/22)
├── tests/
│   └── PlanViewer.Core.Tests/ # xUnit tests with real .sqlplan fixtures
└── PlanViewer.sln
```

## CLI Reference

### `planview analyze`

```
Usage: planview analyze [<file>] [options]

Arguments:
  <file>    .sqlplan file, .sql file, or directory of .sql files.
            A .sql file that is not UTF-8 is read with the ANSI code page

Options:
  --stdin                    Read plan XML from stdin
  -o, --output <format>      json (default), text, or both (with --server, both writes .json and .txt files)
  --compact                  Compact JSON (no indentation)
  --warnings-only            Skip operator tree. Operator warnings and missing indexes stay
  -s, --server <name>        SQL Server name (matches credential store key)
  -d, --database <name>      Database context for execution
  -q, --query <sql>          Inline SQL text to execute
  --output-dir <path>        Directory for output files
  --estimated                Estimated plan only (query is NOT executed)
  --auth <type>              windows, sql, or entra (default: auto-detect)
  --trust-cert               Trust server certificate
  --timeout <seconds>        Query timeout (default: 60)
  --login <name>             SQL Server login (bypasses credential store)
  --password <password>      SQL Server password (bypasses credential store)
  --password-stdin           Read the SQL Server password from stdin (not visible in process listings)
  --config <path>            Path to a .planview.json config file (overrides auto-discovery)
```

With `--warnings-only`, JSON has no `operator_tree`. Each statement has `operator_warnings` instead. It lists the warnings of its operators, and each one has its `node_id` and `operator`.

Some options do nothing in some commands, such as `--output-dir` without `--server`. planview prints one line on stderr for each of these, and the exit code does not change.

### `planview query-store`

```
Usage: planview query-store --server <name> --database <name> [options]
```

This command analyzes the top queries in Query Store. Run `planview query-store --help` for all options.

It writes `query_<id>_plan_<id>.sqlplan` and the analysis files for each plan, and one `summary.txt`. They go to the folder that `--output-dir` names, or to the current directory.

- The end of `summary.txt` names the server and the database. When you export the same database again, a new file replaces the old one of the same name. Plans that the new run does not have stay, and the command names them.
- Use one folder for each database. Two databases can have the same query and plan IDs. If the folder holds the plans of another server or database, or plans that no `summary.txt` names, the command writes nothing, prints a message and exits with code 1. A folder with no `query_*_plan_*` files is free. The names are compared as you type them, without case, so `localhost` and the real name of the same server count as two servers. On a case-sensitive server, two databases whose names differ only in case count as one, so give each its own folder.
- A `summary.txt` from an older version names only the database, so only the database is compared, and the command prints a line about it.
- When no data matches, the exit code is 0 and `summary.txt` has no rows.
- While the command runs, `summary.txt` says that the run is not finished. It still says so if the run is stopped. Such a file of another database blocks the folder, also when the folder has no plan files. If no run is active, you can delete that `summary.txt`.
- The analysis files have the facts of the server, such as its name and version.

### `planview credential`

```
planview credential add <server> --user <user> [-p <password>]
planview credential list
planview credential remove <server>
```

On Linux, `planview credential` exits with an error. See [Platform Support](#platform-support).

### Configuration file (.planview.json)

A `.planview.json` file changes what the analyzer reports. The CLI commands `analyze`, `query-store` and `repl` read it, and so does `planview mcp serve`. The desktop app reads it each time it opens a plan. The desktop app's MCP server does not read it. It reports an open plan as the app analyzed it, and it uses the defaults for a plan that it fetches from Query Store.

The file is looked for in this order, and the first one found wins:

1. The path given to `--config`. If that file does not exist, the command stops with an error.
2. `.planview.json` in the current directory.
3. `.planview.json` in your home directory.

If none exists, the analyzer uses its defaults. The file is JSON. Comments and trailing commas are allowed.

```jsonc
{
  "rules": {
    "disabled": [3],
    "severity_overrides": { "10": "Info" }
  },
  "suppressions": [
    {
      "query_hash": "0x00E1987CD1C28B4C",
      "rule": 10,
      "operator": "eventuous.Messages",
      "reason": "Library procedure. The library owns the clustered index."
    },
    {
      "query_hash": "00e1987cd1c28b4c",
      "type": "Implicit Conversion",
      "reason": "Accepted. A vendor fixes the column type."
    }
  ]
}
```

The `rules.disabled` list holds rule numbers. A disabled rule never runs.

The `rules.severity_overrides` map gives a rule number a new severity. The allowed values are `Info`, `Warning` and `Critical`. A severity override does not apply to a warning that SQL Server wrote into the plan, because no rule produced it.

The `suppressions` list marks single findings as accepted. Use it when a finding is correct but you cannot or will not act on it. A suppressed finding is not removed. It stays in the output with `"suppressed": true` and its reason. The text output tags it as `[suppressed: <reason>]` and the HTML output shows a `suppressed: <reason>` badge. A suppressed finding keeps its severity, including one set by `severity_overrides`.

A suppressed finding does not count toward `total_warnings`, `critical_warnings`, `info_findings` or `warning_types`. The summary reports it in `suppressed_warnings` instead, and the MCP tool `get_plan_warnings` in `suppressed_count`. The same rule applies to the counts in the desktop app.

Each suppression has these fields:

| Field | Required | Meaning |
|-------|----------|---------|
| `query_hash` | Yes | The query hash of the statement. Leading `0x` is optional and case does not matter, so `0x00E1987CD1C28B4C` and `00e1987cd1c28b4c` are the same hash. The suppression applies to that statement only, including statements inside a stored procedure body. |
| `rule` | One of `rule` or `type` | A rule number. It matches findings from that rule. It never matches a warning that SQL Server wrote into the plan, because no rule produced it. |
| `type` | One of `rule` or `type` | A warning type, such as `Implicit Conversion`. The whole type must match and case does not matter. Use it for warnings that have no rule number. If you give both `rule` and `type`, both must match. |
| `operator` | No | Text that must appear in the operator label. Case does not matter. Use the label from the `operator` field of the JSON output, such as `Key Lookup on eventuous.Messages (Node 1)`. A partial match works, so `eventuous.Messages` is enough. A finding on the statement as a whole has no operator, so a suppression that sets `operator` never matches it. |
| `reason` | Yes | Why the finding is accepted. It must not be empty. |

A suppression that is missing a field is an error. The command prints one line that names the file, for example `Suppression 2 in C:\work\team.json has no "reason".`, and exits with code 1. The number is the zero-based position in the list. The desktop app does not stop. It opens the plan with the defaults and shows the message in the toolbar.

To find the `query_hash` of a statement, run `planview analyze` with JSON output and read `statements[].query_hash`. Each warning in the JSON also shows its `rule` number when a rule produced it, and its `operator` label when it belongs to an operator.

## Authentication

There are three ways to authenticate, in order of precedence:

1. **`--login` / `--password`** — passed directly on the command line (or via `.env` file). Simplest for dev/test. On the command line, they need `--server` there too.
2. **Credential store** — stored in Windows Credential Manager or Apple Keychain via `planview credential add`. Best for repeated use.
3. **Windows Authentication** — used automatically when no SQL credentials are found, or when the credential store cannot be read. In that case a note on stderr gives the reason. Requires a valid Kerberos ticket.

Override the auto-detection with `--auth windows`, `--auth sql`, or `--auth entra`:

- `--auth windows` uses no login or password, from the command line or from a `.env` file.
- `--auth sql` needs a login: `--login`, `PLANVIEW_LOGIN`, or a stored credential. When the credential store cannot be read, it stops with the reason. Use it in a script that must sign in with its stored SQL login.
- `--auth entra` uses a login only as the user hint for the sign-in, and no password.

`--auth windows` and `--auth entra` need no credential store, so they also work on Linux. Linux has no credential store, so with no login the CLI uses Windows authentication there and prints a note.

**macOS note:** Windows Authentication does not work on macOS (no Kerberos ticket by default). Use `--login`/`--password`, the credential store, or `--auth entra` instead.

## Security

[Trust boundaries](docs/trust-boundaries.md) names each surface that takes outside input, who reaches it, the check that stands there, and what it does not stop. It covers the server you connect to, plan files, files and text handed to the app, `.env` and `.planview.json`, the two MCP servers, the web viewer, PlanShare, the SSMS extension and updates. To report a vulnerability, follow [SECURITY.md](SECURITY.md).

## Platform Support

| Platform | GUI | CLI | Credential Store |
|----------|-----|-----|-----------------|
| Windows  | Yes | Yes | Windows Credential Manager |
| macOS    | Yes | Yes | Apple Keychain |
| Linux    | Yes | Yes | None. For a SQL login use `--login` with `--password-stdin`, or a `.env` file |

### macOS: SQL Server via Docker

macOS users need a SQL Server instance to use the live capture features. The easiest path is Docker:

```bash
docker run -e "ACCEPT_EULA=Y" -e "MSSQL_SA_PASSWORD=YourPassword123" \
    -p 1433:1433 --name sql_server \
    -d mcr.microsoft.com/mssql/server:2022-latest

# Store the credential
planview credential add localhost --user sa -p YourPassword123

# Test connectivity
planview analyze --server localhost --database master --trust-cert \
    --query "SELECT @@VERSION" -o text
```

Always use `--trust-cert` with local Docker instances.

## Analysis Rules

The analyzer runs 37 rules against each plan, covering:

| Category | Rules |
|----------|-------|
| Memory | Large grants, grant vs used ratio, spills to TempDB (including exchange spills) |
| Estimates | Row estimate mismatches (10x+), zero-row actuals, row goals |
| Indexes | Missing index suggestions, key lookups, RID lookups, scan with residual predicates |
| Parallelism | Serial plan reasons, thread skew, ineffective parallelism, DOP reporting |
| Joins | Nested loop high executions, nested loop inner side estimated for a different number of executions than the outer side feeds it, many-to-many merge join worktables |
| Filters | Late filter operators with impact quantification, function-wrapped predicates |
| Functions | Scalar UDF detection (T-SQL and CLR), UDF timing |
| Parameters | Compiled vs runtime values, sniffing issue detection |
| Patterns | Leading wildcards, implicit conversions (with seek plan severity upgrade), OPTIMIZE FOR UNKNOWN, NOT IN with nullable columns, OR expansion, CASE in predicates |
| Compilation | High compile CPU, compile memory exceeded, early abort |
| Objects | Table variables, table-valued functions, eager index spools, lazy spools, row count spools |
| Operators | Operator self-time calculation with per-thread awareness for parallel plans |

Rules can be disabled, have their severity overridden, or have single findings suppressed per statement via a `.planview.json` config file. See [Configuration file](#configuration-file-planviewjson).

## Sponsors

<table>
  <tr>
    <td><a href="https://signpath.io"><img src="docs/signpath_logo.svg" alt="SignPath" width="40"></a></td>
    <td>Free code signing on Windows provided by <a href="https://signpath.io">SignPath.io</a>, certificate by <a href="https://signpath.org">SignPath Foundation</a></td>
  </tr>
</table>

## Author

Erik Darling: [erikdarling.com](https://erikdarling.com) and Darling Data, LLC

Erik teaches database teams to work with AI agents on their own databases, in a [one-day workshop](https://erikdarling.com/ai-for-database-teams-workshop/), a [video course](https://training.erikdarling.com/work-with-your-databases-the-way-i-do), and [one-on-one for a day](https://erikdarling.com/work-with-me-for-a-day/). He also does [SQL Server performance consulting](https://erikdarling.com/sql-server-performance-consulting/).

## License

MIT — see [LICENSE](LICENSE).

Execution plan operator icons are from Microsoft's [vscode-mssql](https://github.com/microsoft/vscode-mssql) extension (MIT). See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for details.
