# planview

`planview` is the command-line part of [Performance Studio](https://github.com/erikdarlingdata/PerformanceStudio). It analyzes SQL Server execution plans and reports the warnings as JSON or text. It reads `.sqlplan` files, or it captures plans from a live server. It runs on Windows, Linux, and macOS with the .NET 10 runtime.

## Install

```bash
dotnet tool install -g PerformanceStudio.Cli
planview analyze --help
```

For a CI pipeline, install into a folder and pin the version:

```bash
dotnet tool install --tool-path ./tools PerformanceStudio.Cli --version <version>
./tools/planview analyze plan.sqlplan --compact
```

## Examples

```bash
planview analyze my_query.sqlplan
planview analyze my_query.sqlplan --output text --warnings-only
planview analyze ./queries/ --server sql2025 --database AdventureWorks --login sa --password-stdin --output-dir ./results/
planview repl
```

`--warnings-only` leaves out the operator tree. Operator warnings stay, and in JSON they are in `statements[].operator_warnings`.

When you redirect or pipe text output, it is written in the code page of the console. A character that the code page does not have can come out as `?` or as a similar letter. JSON output is safe, because it escapes every character outside ASCII.

## MCP server

`planview mcp serve` runs a [Model Context Protocol](https://modelcontextprotocol.io) server over stdio. An AI client can open `.sqlplan` files inside the folders it is allowed to read, then ask for a plan's summary, warnings, most expensive operators, and missing-index suggestions. The server never writes a plan file.

```bash
claude mcp add planview -- planview mcp serve
```

<!-- mcp-name: io.github.erikdarlingdata/performance-studio -->

## Credentials

On Windows and macOS, `planview credential add` stores a login in the OS credential store. Linux has no credential store, so the command exits with an error there. For a SQL login, pass `--server`, `--login` and `--password-stdin`, or put `PLANVIEW_LOGIN` and `PLANVIEW_PASSWORD` in a `.env` file. With no login, the CLI uses Windows authentication, which needs a valid Kerberos ticket. `--auth windows` and `--auth entra` need no credential store. Keep the `.env` file out of git, and on Linux and macOS run `chmod 600 .env` so only you can read it. When you pipe a password, put no space before the pipe (`echo hunter2| planview ...`).

The full guide, the analysis rules, and the desktop app are in the [repository README](https://github.com/erikdarlingdata/PerformanceStudio#readme).
