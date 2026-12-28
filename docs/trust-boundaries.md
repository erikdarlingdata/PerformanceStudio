# Trust boundaries

Audience: security reviewers and operators.

This page names each place where Performance Studio takes input from outside itself, says who can reach it, and says what check stands there. It also says what each check does not stop. The [README](../README.md) says how to turn each surface on. This page says what you trust when you do.

The facts come from a read of the code on the `dev` branch on 2026-12-28. To report a gap, follow [SECURITY.md](../SECURITY.md).

## The surfaces

| Surface | Reached by | Default exposure | Credential |
|---|---|---|---|
| A SQL Server you connect to | the app or the CLI, outbound | when you connect | your login |
| A `.sqlplan` file | the app, the CLI, the Repl | when you open it | none |
| The desktop MCP server | local processes over HTTP | off | none |
| The Repl MCP server | the client that starts it, over standard input and output | when you start it | none |
| The web viewer | your browser | always | none |
| PlanShare | anyone on the internet | when you press Share | the link |
| The SSMS extension | SSMS | when you install it | none |
| Updates | the app, outbound to GitHub | when you check | none |

## The server you connect to

Performance Studio connects to a SQL Server only when you ask it to. Nothing runs on the server between your actions.

An estimated plan capture sends `SET SHOWPLAN_XML ON` and does not run the query. An actual plan capture runs the query. The README says so at the command, and the app says so before a run.

A Query Store read sends only `SELECT` statements, and every filter, id and time range is a parameter. The one `ORDER BY` direction is a fixed `ASC` or `DESC`. A repro script wraps the database name in brackets with `]` doubled. It takes the isolation level and each `SET` option from a fixed list.

Credentials live in Windows Credential Manager on Windows and in the Keychain on macOS, and never in a file in clear. A password on the command line or in a `.env` file is your choice and stays where you put it. Windows authentication and Entra sign-in need no stored credential. `TrustServerCertificate` and a read-only application intent are per-connection choices that you make in the connection dialog.

## A plan file is data

A plan is XML from a server. Performance Studio parses it and never runs anything in it. The parser refuses Document Type Definitions and resolves no external entity. The Repl and its MCP server add a 16 MiB ceiling, a depth limit of 512, and a cap on structural tokens. They read the file through one handle that is validated after the kernel resolves it.

The HTML export encodes every string that comes from the plan. The DDL scripter copies an index filter from the server's metadata as it is. A filter that is itself a SQL fragment therefore arrives in your script as the server stored it.

## The desktop MCP server

The desktop app's MCP server is off until `mcp_enabled` is set. It binds to loopback only. It refuses a request whose `Host` header is not a loopback name. It also refuses a browser request whose `Origin` is not a loopback origin. A web page that points its own DNS name at `127.0.0.1` therefore cannot reach it.

It has no token. Any process on the machine that can open a loopback socket can call its tools. The tools read the plans that are open in the app. They also run Query Store reads against the connections that the app saved, with the credentials from the credential store. No tool runs SQL that the client wrote.

## The Repl MCP server

`planview mcp serve` speaks MCP over standard input and output to the client that started it. It exports a fixed list of plan tools and no resources. `plan_open` accepts only a `.sqlplan` path inside the roots that the client advertises. It rejects a path that leaves a root before it probes the file system, and it validates the opened handle against the resolved roots.

An advertised but empty root denies every open. An error never names an absolute path outside the roots. The [Repl pilot page](repl-pilot.md#security-and-resource-boundaries) lists the limits.

## The web viewer

The web viewer is a Blazor WebAssembly page. A plan that you drop on it is parsed in your browser and leaves your browser only when you press Share.

## PlanShare

Share sends the analysis result and the advice text to `stats.erikdarling.com`, with the expiry that you chose, from 1 day to 1 year. The server keeps the id, the data, the creation time, the expiry and a delete token. It keeps no account and no address with a plan. The response gives you the link and the delete token once, and the page holds the token until you leave it.

The link is the only read control. Its id is 8 characters from a cryptographic random generator, about 47 bits. Anyone who has the link can read the plan until it expires. A hostname or a server name in the plan is read with it. The README says to check the server facts before you share.

Reads are limited to 120 a minute for each address, shares to 10 a minute, and a body to 10 MiB. The delete needs the token, and a wrong token counts against the same limit.

The `/api/stats` endpoint is public unless the host sets `STATS_TOKEN`. It returns counts and days, nothing about who shared.

## The SSMS extension

A signed installer installs only a `PlanViewer.Ssms.vsix` that carries the same signature. An unsigned installer, such as a local build, installs without that check and says so. The installer does not check its own signature. Windows release builds are signed through SignPath.

## Updates

The app checks the GitHub releases of this repository over HTTPS and installs with Velopack from the same source. There is no other download path.

## Known limits

- The desktop MCP server has no token. Loopback and the `Host` and `Origin` checks are its only controls. Any local process can read the open plans and run the Query Store reads.
- A PlanShare link of 8 characters is the only read control on a shared plan. The read rate limit is per address.
- `/api/stats` is public when `STATS_TOKEN` is not set.
- The SSMS installer checks the VSIX signature but not its own.
