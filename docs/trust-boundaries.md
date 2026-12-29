# Trust boundaries

Audience: security reviewers and operators.

This page names the places where Performance Studio takes input from outside itself, says who can reach each one, and says what check stands there. It also says what each check does not stop. The [README](../README.md) says how to turn each surface on. This page says what you trust when you do.

The facts come from a read of the code on the `dev` branch on 2026-12-29. To report a gap, follow [SECURITY.md](../SECURITY.md).

## The surfaces

| Surface | Reached by | Default exposure | Credential |
|---|---|---|---|
| A SQL Server you connect to | the app or the CLI, outbound | when you connect, or when a client of the desktop MCP server asks | your login |
| A plan file, or plan XML from the clipboard or standard input | the app, the CLI, the Repl, the web viewer | when you open it | none |
| Files handed to the app: file association, drag and drop | anyone who gives you a file | when you open or drop one | none |
| The single-instance channel | processes of the same user | while the app runs | the operating system user |
| `.env` | the CLI, from the working directory | when a command can need a server | none |
| `.planview.json` | the app, the CLI, the Repl and its MCP server | when the file exists | none |
| The desktop MCP server | local processes over HTTP | off | none |
| The Repl MCP server | the client that starts it, over standard input and output | when you start it | none |
| The web viewer | your browser | always | none |
| A shared link that the web viewer loads | anyone who gives you a link | when you open it | the link |
| PlanShare | anyone on the internet | when you share a plan, and a page view on every load | none to upload, the link to read, the delete token to delete |
| The SSMS extension | SSMS | when you install it | none |
| Updates | the app, outbound to GitHub | at every start | none |

## The server you connect to

Performance Studio connects to a SQL Server when you ask it to. When the desktop MCP server is on, its clients can also cause a connection. The app has no scheduled read.

When you connect a query tab, the app also reads the database list, facts about the server, and its time zone. On a version without `CURRENT_TIMEZONE_ID`, it reads the time zone from the registry with `master.dbo.xp_regread`, if your login can run that procedure. An audit of the server shows that call.

An estimated plan capture sends `SET SHOWPLAN_XML ON` and does not run the query. An actual plan capture runs the query. The README says so at the command. In the editor, the Actual Plan button and its keys run your query at once, without a question. Run Repro asks first.

A Query Store read changes no user table and no Query Store data. It sets its isolation level and fills temporary tables in its own session. Text filters, id filters and time ranges are parameters. The row count, and the plan ids of the wait statistics read, are typed numbers in the text. The sort order comes from a fixed list.

A repro script wraps the database name in brackets with `]` doubled. It takes the isolation level and each `SET` option from a fixed list. The query text is the text from the plan.

Saved logins and the proxy password live in Windows Credential Manager on Windows and in the Keychain on macOS. On Linux there is no store: the app keeps a login in memory until it closes, and `planview credential` stops with an error. A password on the command line or in a `.env` file is your choice and stays where you put it. Windows authentication and Entra sign-in need no stored password.

Connections are encrypted by default, and the CLI always asks for encryption. In the app, the connection dialog also offers **Encrypt: Optional**. With that choice, queries and results can cross the network in clear.

`TrustServerCertificate` turns off the check of the server's certificate. In the app you set it for each connection in the connection dialog, with the read-only application intent. In the CLI you set it with `--trust-cert` or with `PLANVIEW_TRUST_CERT` in a [`.env` file](#settings-files-in-the-working-directory).

## A plan file is data

A plan is XML from a server, or from the person who sent it to you. Opening a plan runs nothing in it. The parser refuses Document Type Definitions and resolves no external entity.

Run Repro is different: it runs the query text from the plan on a server that you choose, after it asks. If the file came from someone else, read that text first. No check can tell you that the query is safe.

The app, the CLI and the web viewer refuse a plan over 16,777,216 characters or 8,192 levels deep. The Repl and its MCP server have a lower limit: 16 MiB, 512 levels, and caps on statements, operators, elements and attributes. The local Repl opens any `.sqlplan` file that you can read. Only its [MCP server](#the-repl-mcp-server) limits the folders.

The HTML export encodes every string that comes from the plan. The DDL scripter copies index filters, computed columns, defaults and check constraints from the server's metadata as they are. A definition that is itself a SQL fragment therefore arrives in your script as the server stored it.

The app keeps unsaved query text and pasted plans in clear in your user profile, so that they survive a restart. They can hold literal values from your queries.

## Files and text handed to the app

On Windows and Linux, the app registers itself for `.sqlplan` files for your user when it starts. On macOS, the app bundle declares the file type. If another program already owns the extension on Windows, the app adds itself to "Open with" only. Drag and drop takes `.sqlplan`, `.xml` and `.sql` files.

A second start of the app and the SSMS extension send a file path to the app that runs. The channel is a named pipe on Windows and a socket elsewhere. It accepts only the same operating system user. Any process of that user can send a path, and the app then opens that file if it exists.

All of these ways end in the same place. A `.sql` file opens as text in the editor and does not run. Any other file is parsed as a plan, with the limits above. A paste is also parsed as a plan, and so is plan XML on the standard input of `planview analyze`.

## Settings files in the working directory

`planview analyze` and `planview query-store` read `.env` in the working directory without a question. For `analyze`, the file can name the server, the database, the login and the password. For `query-store`, the command line must name the server and the database, so the file can give only the login and the password. The file can also turn off the certificate check, but only for a server that the file itself names. If the file names a server, its login and password go only to that server. The command line wins over the file.

A login or password from the command line goes only to a server from the command line. If only the file names a server, `analyze` stops before it connects or reads the password. It then asks for `--server`. The file cannot turn off the certificate check for a stored credential, even when the command line names the same server. `--trust-cert` on the command line still does.

The CLI prints one line that names the file and the settings it used, without their values. That line does not stop the connection. With `analyze`, a `.env` file from someone else can therefore send your query, and your Windows identity, to a server of their choice. It can also cause a sign-in with a stored credential, but only to the server name that you saved it for. Give `--server` to prevent the file from choosing the server. `analyze` ignores the file when its input is a saved plan or plan XML, unless you give `--server`.

`.planview.json` comes from the working directory, or else from your home directory. The app, the CLI, the Repl and its MCP server read it. It can turn off rules, change severities and suppress findings, so a plan can look better than it is. It cannot run anything or pick a server.

## The desktop MCP server

The desktop app's MCP server is off until `mcp_enabled` is set. It binds to loopback only. It refuses a request whose `Host` header is not a loopback name. It also refuses a browser request whose `Origin` is not a loopback origin. A web page that points its own DNS name at `127.0.0.1` therefore cannot reach it.

It has no token. Any process on the machine that can open a loopback socket can call its tools, also one of another user. The tools read the plans that are open in the app and list the saved servers with their authentication types.

They also run Query Store reads against any saved server, on a database that the client picks. A SQL login comes from the credential store. A Windows connection uses the identity of the user who runs the app, so the client reaches what that user can read in Query Store. No tool returns a password, and no tool runs SQL that the client wrote.

## The Repl MCP server

`planview mcp serve` speaks MCP over standard input and output to the client that started it. It exports a fixed list of plan tools and no resources. `plan_open` accepts only a `.sqlplan` path inside the roots, which are the folders that the client advertises. It rejects a path that leaves a root before it probes the file system, and it validates the opened handle against the resolved roots.

If the client does not support roots, the folder that the server started in is the root. Start it in a folder that holds only what the client can see. If the client supports roots but lists no usable one, every open is denied. An error never names an absolute path outside the roots. The [Repl pilot page](repl-pilot.md#security-and-resource-boundaries) lists the limits.

## The web viewer

The web viewer is a Blazor WebAssembly page. A plan that you paste or upload is parsed in your browser. The plan XML does not leave the browser. The analysis of the plan leaves it only when you share it.

The page itself makes other requests. It loads a font from Google, and it sends a page view to PlanShare on every load.

A link with `?share=` makes the page fetch an analysis from PlanShare and draw it as text. The page runs nothing from it. A note says that the contents come from the person who shared the link. Nothing checks that the analysis is true or that it came from a real plan.

## PlanShare

Share sends the analysis result and the advice text to `stats.erikdarling.com`, with the expiry that you chose, from 1 day to 1 year. The analysis holds the query text, the parameter values and the object names. The share dialog lists what the upload includes, and asks you to check it first.

The server keeps the id, the data, the creation time, the expiry and a delete token. The database keeps no account and no address with a plan. The server returns the id and the delete token once. The page builds the link from the id. It holds the token until you leave the page or select **New Plan**. After that, you cannot delete the share, and it stays until it expires.

The proxy in front of the server keeps an access log for about two weeks. Each line holds the client address, the time, the browser and the request URL. The URL of a read or a delete holds the id, so the log shows which address opened which share.

The id is also in the address of the link itself. GitHub Pages hosts the web viewer, so GitHub receives the id and the client address when someone opens a link.

The link is the only read control. Its id is 8 characters from a cryptographic random generator, about 47 bits. Anyone who has the link can read the plan until it expires. A server name in the plan is read with it.

A delete or an expiry removes the plan from the live database only. The host also keeps 14 nightly dumps and up to 3 copies from deploys. The hosting provider keeps 7 daily images of the whole server. The plan stays in those copies until newer ones replace them.

Limits count per client address, and an IPv6 client counts as its /64 network. Reads, deletes and calls to `/api/stats` share a limit of 120 a minute. Shares have a limit of 10 a minute. A body can be 10 MiB. Uploads stop at 12 MiB a day for each client and 36 MiB a day for all clients, and when the store is full. A delete needs the token.

A page view stores the path, the host name of the referrer, the time and a hash for 90 days. The hash covers the address, the browser and the day, with a secret salt. The backup copies hold page views too. A page view says that a shared plan was opened, but not which one.

The `/api/stats` endpoint is public unless the host sets `STATS_TOKEN`. It returns the counts of shares, page views and visitors, the counts for each day, and the top 10 referrer hosts. It returns nothing about who shared.

## The SSMS extension

The extension writes the plan to a file with a random name in your temp folder. The file holds the query text and the parameter values in clear. The app deletes the file after the plan loads. If the plan does not load, the file stays until a later use of the extension, which deletes such files after an hour.

The extension sends the path to an app of the same user that runs in the same session, or it starts the app. It looks for the app in the folder saved in the registry of your user, then in the known install folders. If it does not find the app, it asks you to locate it and saves that folder. It does not check the signature of the app that it starts.

A signed installer installs only a `PlanViewer.Ssms.vsix` that is signed with the same certificate. An unsigned installer installs without that check and says so. The installer does not check its own signature.

Windows release builds of the app are signed through SignPath, and a release stops without that signature. The signature of the two SSMS files is best effort. If it fails, the release carries them unsigned, so check the signature of `InstallSsmsExtension.exe` before you run it.

## Updates

The app asks GitHub for a newer release of this repository a few seconds after every start, over HTTPS. No setting turns this off. The result is a note in the title bar. No update is downloaded until you ask for it in **Help > About**.

On Windows, Velopack then downloads and installs the release from the same repository. On macOS and Linux, the app opens the release page in your browser. The CLI does not update itself.

The app adds no signature check of its own to an update. You trust this repository on GitHub and the people who can publish a release there.

## Known limits

- Run Repro runs the query text of a plan file after one question. Nothing checks that text for you.
- A `.env` file in the working directory can pick the server that `planview analyze` connects to. It can also turn off the certificate check for that server, except when the sign-in uses a stored credential. Give `--server` to prevent the file from choosing the server.
- A `.planview.json` file can hide findings.
- Any process of the same user can make the app open a file.
- The desktop MCP server has no token. Loopback and the `Host` and `Origin` checks are its only controls. Any local process can read the open plans, list the saved servers and run the Query Store reads.
- The Repl MCP server uses its start folder as the root when the client does not support roots.
- A PlanShare link of 8 characters is the only read control on a shared plan. The read rate limit is per address, or per /64 network for IPv6.
- A deleted or expired share stays in the backup copies until they are replaced.
- The access log of the PlanShare proxy links a client address to the shares that it opened.
- The web viewer does not check that a shared analysis is true.
- `/api/stats` is public when `STATS_TOKEN` is not set.
- A plan that the SSMS extension wrote stays in the temp folder if the app does not load it, until a later use deletes it.
- The SSMS installer checks the VSIX signature but not its own, and a release can carry both files unsigned.
- An update has no signature check in the app.
