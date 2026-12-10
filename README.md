# DataDeveloper
A desktop SQL workspace focused on database exploration, query authoring, and result analysis.

DataDeveloper currently supports SQL Server, Oracle, MySQL, PostgreSQL, and SQLite, with provider-aware behavior across connection management, schema browsing, SQL completion, query execution, and result visualization.

## Screenshots

![DataDeveloper workspace showing the schema explorer, the SQL editor, and the result grid](docs/screenshots/workspace.png)

*Schema explorer with table columns, SQL editor, and the editable result grid with export.*

### Saved connections for every supported database

![Connection dialog listing saved Oracle, PostgreSQL, SQL Server, SQLite, and MySQL connections](docs/screenshots/connections.png)

*Organize connections in groups and configure each provider with its own connection settings.*

### Provider-aware SQL completion

![SQL completion suggesting columns with their data types](docs/screenshots/completion.png)

*Column suggestions after `alias.`, showing the owning table and the data type of each column.*

### Import data from CSV, XLS, and XLSX

![Import wizard reviewing detected columns and data types](docs/screenshots/import-wizard.png)

*Step-by-step import wizard that detects column names and types so you can review them before creating the table.*

## Features

- Manage saved database connections for SQL Server, Oracle, MySQL, PostgreSQL, and SQLite
- Connect to SQL Server with SQL login or Windows Authentication, including LocalDB instances such as `(localdb)\MSSQLLocalDB`
- Load visible database names for SQL Server, MySQL, and PostgreSQL directly from the connection dialog while still allowing manual entry
- Configure Oracle connections with server, port, service name, and credentials, or point SQLite connections to a local database file
- Store saved connections in a local app-state database
- Store connection credentials using the operating system secure storage
- Reach SQL Server, Oracle, MySQL, and PostgreSQL servers through an [SSH tunnel](#ssh-tunnel), authenticating with a password or a private key
- Browse database schema from a dedicated explorer panel
- See each table's columns, keys (primary, unique and foreign), check constraints, indexes, and triggers in the schema explorer
- See objects outside the connection's default schema listed with their schema name (for example `sales.orders`)
- Browse sequences on SQL Server, Oracle, and PostgreSQL, with their DDL and a script to fetch the next value
- Browse synonyms on SQL Server and Oracle, with the object each one points to and their DDL
- Visualize tables and their foreign keys in a [table diagram](#table-diagram)
- Open multiple query editors per connection
- Execute SQL statements and inspect results in tabbed result views
- Configure DML transaction mode per connection, using either auto commit or manual commit/rollback
- Use provider-aware SQL completion for tables, views, synonyms, columns, and common SQL functions, and for sequences where each database expects one (`NEXT VALUE FOR` on SQL Server, `nextval('...')` on PostgreSQL, `NEXTVAL`/`CURRVAL` on Oracle)
- View column data types and function return details directly in completion suggestions
- See function parameter hints while writing function calls in the SQL editor
- Navigate query results with the custom `NextGrid` control
- Detect named SQL parameters and fill them through a side panel in the editor
- Select ranges, rows, columns, and copy results to the clipboard
- Use context menus in the schema explorer to copy names and open SQL templates for tables, views, procedures, and functions, and to get the DDL of triggers
- Import data from CSV, XLS, and XLSX files through a step-by-step wizard, either into a new table or mapped into an existing one
- Export a query result grid to CSV or XLSX, remembering the last format used per connection
- Resize columns and navigate results with keyboard shortcuts
- Track query execution and previous-result cleanup from the status bar
- Chat with an [AI assistant](#ai-assistant) per connection, using Claude Code, Codex, or Antigravity (Gemini)
- Run on macOS, Windows, and Linux

## Table diagram

The table diagram draws tables as boxes, with their columns, data types, and primary and foreign key icons, joined by lines for the foreign keys. It is available for all supported databases.

Open it from the Schema Explorer:

- **Diagram** in the toolbar, or **Show diagram** on the context menu of the **Tables** folder, shows the tables of the connection. Above 100 tables the app asks whether to load only the first 100 or all of them.
- **Show diagram** on the context menu of a table shows that table with the tables it references and the tables that reference it.

Each diagram opens in its own tab and shows its loading progress, which can be cancelled. In the diagram:

- Drag a table to move it, and drag the background to move around.
- Zoom with the mouse wheel, a trackpad pinch on macOS, the toolbar buttons, or `Cmd` (macOS) / `Ctrl` (Windows and Linux) with `+`, `-`, and `0` to fit the view.
- The zoom list in the toolbar shows the current level. Pick a value or **Fit**, or type a percentage and press `Enter`.
- **Refresh** reads the tables and relationships from the database again.

Table positions, zoom, and view position are remembered for each connection and diagram, and restored the next time you open it. **Reset layout** goes back to the automatic layout.

## AI assistant

Each connection has its own chats with an AI assistant. Ask for queries, explain or fix a statement from the editor's context menu, or send a failed statement and its error straight to the chat. The assistant only suggests: nothing is executed on your database until you review and run it yourself. Suggested scripts that can lose data (`DROP`, `TRUNCATE`, `DELETE` or `UPDATE` without a real `WHERE`) are flagged and need a second click before they are placed in the editor.

### Supported assistants

The assistant runs through the vendor's own command line tool. Install at least one of them. Data Developer asks for no API key, and the tool's usage counts against your own account.

| Assistant | Command line tool | Sign in |
|---|---|---|
| Claude | [Claude Code](https://claude.com/claude-code) (`claude`) | Uses the sign-in of the tool, or **Sign in** in Preferences |
| Codex | [Codex CLI](https://github.com/openai/codex) (`codex`) | Once from **Sign in** in Preferences, with a ChatGPT account. The app keeps its own Codex settings, so your `~/.codex` is not used |
| Gemini | [Antigravity CLI](https://antigravity.google) (`agy`) | Uses the Google sign-in of the machine, or **Sign in** in Preferences (paste the code the browser shows). The older `gemini` command line tool is not supported |

**Preferences > AI Assistant** lists the assistants and their state. Each has a page with the executable path (leave it empty to detect it), model, timeout, usage of your account, **Test**, and **Sign in**. **New chats use** picks the one new chats start with, and the model menu of a chat can pick another.

### What it can see and do

- It reads the structure of the database (table and view names, columns, types, and keys), never row data. The names of tables and views go with the conversation, and the assistant reads the details of the ones it needs. Use **+ > Tables / Views** to point at specific ones.
- What you type or attach (files, the current query, errors) is sent to the vendor of the assistant you chose.
- Web search, shell, browser, file editing, sub-agents, plugins, hooks, skills, and your own MCP servers are turned off. **See what the assistant can and can't do**, in the chat and in Preferences, explains why.
- Before using a new version of Codex or Antigravity, the app checks that those restrictions hold. For Antigravity this sends one short message, which uses a little of your quota. When the check cannot confirm something, the app tells you what and asks whether to allow that version.

### Limitations

- Only SQL Server lists objects from every schema of the database. On PostgreSQL, Oracle, MySQL, and SQLite the assistant sees only the current schema or database ([#148](https://github.com/NelsonSantos/DataDeveloper/issues/148)).

## SSH tunnel

Use the **SSH tunnel** tab of a connection when the database is only reachable from another machine. The app opens the tunnel itself, so no separate `ssh -L` command is needed.

- Enter the SSH host, port, and user, then authenticate with a password or with a private key file (and its passphrase, if it has one). These secrets are stored in the operating system secure storage.
- The server and port on the **Connection** tab are the database as the SSH server reaches it. For a database running on the SSH server itself, use `127.0.0.1`. The local port of the tunnel is chosen automatically.
- On the first connection the app shows the fingerprint of the SSH server and asks whether to trust it. If the server later presents a different key, the connection is blocked, and you can choose to forget the saved key and review the new one. The app keeps its own list of trusted servers and does not read the OpenSSH `known_hosts` file.

Supported with SQL Server, Oracle, MySQL, and PostgreSQL. Limitations:

- SQLite connections use a local file and have no tunnel.
- `~/.ssh/config` is not read: enter the real host name or address and the user instead of a host alias, and the full path of the key file.
- SSH agents and jump hosts are not supported.
- SQL Server named instances need an explicit port, entered as `server\instance,port`.
- Oracle RAC and SCAN addresses are not supported, because the database redirects the client to other addresses.
- Azure SQL Database connections that use the `Redirect` connection policy are not expected to work through a tunnel, for the same reason.

## Releases

- GitHub Releases: https://github.com/NelsonSantos/DataDeveloper/releases

## License

DataDeveloper is licensed under the GNU General Public License v3.0. See [LICENSE](LICENSE).

## Installation

Download the latest package for your operating system from the GitHub Releases page.

### macOS

- Download the `.zip` file for your Mac (the file name includes the release version, for example `DataDeveloper-26.0731.0-osx-arm64.zip`):
  - `DataDeveloper-<version>-osx-arm64.zip` for Apple Silicon
  - `DataDeveloper-<version>-osx-x64.zip` for Intel
- Extract the archive.
- Move `DataDeveloper.app` to `Applications`.
- Open the app from `Applications`.

If macOS blocks the app because it was downloaded from the internet, open it from Finder with `Open` and confirm the prompt.
If needed, allow it in `System Settings > Privacy & Security`.

### Windows

- Download `DataDeveloper-<version>-win-x64-setup.exe` (the file name includes the release version, for example `DataDeveloper-26.0731.0-win-x64-setup.exe`).
- Run the installer.
- Complete the setup wizard.
- Launch DataDeveloper from the Start menu or desktop shortcut, depending on the installer options you selected.

### Linux

- Download `DataDeveloper-<version>-linux-x64.AppImage` (the file name includes the release version, for example `DataDeveloper-26.0731.0-linux-x64.AppImage`).
- Make the file executable:

```bash
chmod +x DataDeveloper-<version>-linux-x64.AppImage
```

- Run the AppImage:

```bash
./DataDeveloper-<version>-linux-x64.AppImage
```

If your distribution requires FUSE support for AppImage, install the appropriate package first.

## Disclaimer

DataDeveloper is free and open source software.

It is provided "as is", without warranties or guarantees of any kind, express or implied, including but not limited to merchantability, fitness for a particular purpose, and noninfringement.

You are responsible for reviewing, validating, and safely using the software in your own environment, including any interaction with databases, credentials, schema changes, and executed SQL statements.
