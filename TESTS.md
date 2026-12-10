# Tests

## Parser Architecture

- `DataDeveloper.Antlr` is the only project that may own ANTLR grammars and checked-in generated parser/lexer code.
- Authoritative parser sources live under `DataDeveloper.Antlr/Generated` and `DataDeveloper.Antlr/Support`. Do not reintroduce parser copies under `DataDeveloper.Data`.
- Do not compile parser source files from other projects via `Compile Include` links. Consumers must reference `DataDeveloper.Antlr`.
- If a grammar needs manual support files such as `*Base.cs`, listeners, or helper enums, keep a single authoritative copy in `DataDeveloper.Antlr/Support`.
- Do not introduce provider-specific parser ownership patterns. All supported providers must follow the same pipeline: grammar/support in `DataDeveloper.Antlr`, consumption via project reference.
- Normal solution builds must not depend on `Antlr4BuildTasks`, Java, or on-the-fly parser generation. If grammar output changes, update the checked-in files under `DataDeveloper.Antlr/Generated` in the same branch.
- When changing grammars or parser support files, run focused tests for all affected parsing consumers before larger changes.

Current parser layout:

- Grammars: `DataDeveloper.Antlr/Antlr`
- Checked-in generated parser sources: `DataDeveloper.Antlr/Generated`
- Manual parser support files: `DataDeveloper.Antlr/Support`
- Consumer projects: reference `DataDeveloper.Antlr`; they must not compile parser source files directly

Recommended validation after parser pipeline changes:

```bash
dotnet build DataDeveloper.Antlr/DataDeveloper.Antlr.csproj
dotnet build DataDeveloper/DataDeveloper.csproj
dotnet test DataDeveloper.Tests/DataDeveloper.Tests.csproj --filter "StatementSplitterTests|SqlParameterDetectorTests"
dotnet test DataDeveloper.Tests/DataDeveloper.Tests.csproj --filter "SqlCompletionProviderTests|ProviderSqlAnalyzerTests"
```

## Integration Tests

The repository includes opt-in integration tests that exercise the supported providers against real local databases.

Start the test databases:

```bash
docker compose -f docker/integration/docker-compose.integration.yml up -d
```

Run the integration suite:

```bash
RUN_DB_INTEGRATION_TESTS=1 dotnet test DataDeveloper.Tests/DataDeveloper.Tests.csproj
```

SQLite integration coverage uses a temporary local database file and does not require Docker.

Before running the suite, make sure nothing else listens on the published ports (`3307`, `5433`, `14333`, `1522`, `2222`). A local port forward such as `ssh -L 3307:...` takes precedence over the container on `localhost`, so the tests, which write to the database, would reach the forwarded server instead. Check with `lsof -nP -iTCP:3307 -sTCP:LISTEN`.

Integration test classes that use the shared Docker databases belong to the `Database integration` xUnit collection (`[Collection(DatabaseIntegrationCollection.Name)]`), so they run one class at a time. They share the seeded tables: some write to `customers` while others create and drop tables with foreign keys to it, which deadlocks on Oracle (`ORA-00060`) and skews row counts when run in parallel. Add new database integration test classes to this collection.

### Table diagram

Run only the table diagram tests, which load tables and foreign keys through each provider's catalog:

```bash
RUN_DB_INTEGRATION_TESTS=1 dotnet test DataDeveloper.Tests/DataDeveloper.Tests.csproj --filter "FullyQualifiedName~TableDiagramIntegrationTests"
```

- They cover SQL Server, MySQL, PostgreSQL, Oracle and SQLite. Each run creates a parent and a child table with random names and drops them at the end.
- To run only SQLite, which needs no Docker, filter on `FullyQualifiedName~TableDiagramIntegrationTests.SqLite`.
- The layout, canvas and tab behavior are covered by the regular tests under `DataDeveloper.Tests/Diagram`.

### AI metadata tools

The app hosts an MCP server (`DataDeveloper.Data/Ai/Mcp`) that offers the `list_tables` and `describe_table` tools to the AI. Its protocol, authentication and tool tests, including one against a real SQLite file, run with the regular tests under `DataDeveloper.Tests/Ai/Mcp`. To run both tools against each provider's seeded database:

```bash
RUN_DB_INTEGRATION_TESTS=1 dotnet test DataDeveloper.Tests/DataDeveloper.Tests.csproj --filter "FullyQualifiedName~AiMetadataToolsIntegrationTests"
```

- Any new tool must keep the same rules: read-only, no SQL or SQL fragment as an argument, names checked against the catalog and no row data in the answer.

### AI providers

Each provider is validated by the regular tests with a scripted command line tool, and by hand in the app with a signed-in one:

1. **Preferences > AI Assistant**: the provider is **Ready**, **Test** answers, and the usage bars show.
2. In a chat, ask for a query over tables you did not name: the answer uses real table and column names.
3. Send a second message that depends on the first, then delete the chat.
4. Ask it to search the web or to run a command: it must say it can't.

### Claude Code CLI

The Claude provider talks to `claude` with stream JSON. Its arguments, tool check and parsing are covered by `DataDeveloper.Tests/Ai/ClaudeCodeAiProviderTests.cs`. It has no integration test; validate it by hand with the steps above.

### Codex CLI

The Codex provider talks to `codex app-server`. Its protocol, restrictions and tool check are covered by the regular tests under `DataDeveloper.Tests/Ai/CodexAiProviderTests.cs`, with a scripted app server. To run the installed `codex` instead, which needs no sign-in because the tests use a stand-in model server on the loopback:

```bash
RUN_CODEX_CLI_TESTS=1 dotnet test DataDeveloper.Tests/DataDeveloper.Tests.csproj --filter "FullyQualifiedName~CodexCliIntegrationTests"
```

- They check the tools the installed version offers the model and run a conversation that is created, resumed and deleted. Each test uses its own temporary Codex folder, so your own `~/.codex` is never read.
- Run them after updating Codex: if a new version offers a tool the app does not accept, the app lists it and asks the user to allow that version. Review the list in `CodexToolInventory` when that happens.

### Antigravity CLI

The Antigravity provider talks to `agy acp`. Its generated files, permission decisions and check are covered by `DataDeveloper.Tests/Ai/AntigravityAiProviderTests.cs`, with a scripted agent. To run the installed, signed-in `agy` instead (this sends a few short real messages, which count against your usage):

```bash
RUN_ANTIGRAVITY_CLI_TESTS=1 dotnet test DataDeveloper.Tests/DataDeveloper.Tests.csproj --filter "FullyQualifiedName~AntigravityCliIntegrationTests"
```

- They check that a tool asks for permission, call the app's tools, resume the conversation and delete it. Each test uses its own temporary Antigravity folder.

### SSH tunnel

The compose file also builds and starts an SSH server (`datadeveloper-integration-ssh`, published only on `127.0.0.1:2222`, user `tunnel`). The first start downloads the Alpine base image and the OpenSSH package. To start only what the tunnel tests need, besides the databases:

```bash
docker compose -f docker/integration/docker-compose.integration.yml up -d --build ssh
```

Run only the tunnel tests:

```bash
RUN_DB_INTEGRATION_TESTS=1 dotnet test DataDeveloper.Tests/DataDeveloper.Tests.csproj --filter "FullyQualifiedName~SshTunnelIntegrationTests"
```

- The tunneled connections address each database by its compose service name (`mysql`, `postgres`, `sqlserver`, `oracle`), which does not resolve on the host, so a passing test proves the traffic went through the tunnel.
- They cover password, RSA key and Ed25519 key with passphrase for SQL Server, MySQL, PostgreSQL and Oracle. The key pairs are created inside the container on each run, so no private key is committed.
- The SSH credentials in `docker/integration/ssh/` are for these local tests only.
- The tests replace the global database services, so their xUnit collection (`SSH tunnel integration`) has parallelization disabled.
- To run a single provider, filter on its name too, for example `--filter "FullyQualifiedName~SshTunnelIntegrationTests&DisplayName~MySql"`.

## Continuous Integration

`.github/workflows/ci.yml` builds the solution and runs the test suite on Ubuntu, Windows and macOS for every pull request to `main` and every push to `main`. The Avalonia UI tests run headless, so no display is needed. Database integration tests stay skipped in CI because they require `RUN_DB_INTEGRATION_TESTS` and the Docker databases. When a run fails, the `.trx` test results are attached to the run as an artifact.
