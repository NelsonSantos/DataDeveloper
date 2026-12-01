# Release Notes — Unreleased

## Summary
- **#72 docs: add screenshots section to README** (https://github.com/NelsonSantos/DataDeveloper/pull/72)
- **#73 feat: AI assistant provider (Claude Code CLI) and Preferences** (https://github.com/NelsonSantos/DataDeveloper/pull/73)
  - Adds the `IAiProvider` abstraction backed by the vendor's official CLI in non-interactive mode (first provider: Claude Code via `claude -p`, tools disabled, prompt through stdin, mandatory timeout, defensive output parsing).
  - Adds SQLite-persisted provider settings and a Preferences dialog (AI Assistant section): executable path with Browse, model combo, timeout, Test and Sign in buttons. Opens with Cmd+, on macOS and Tools > Preferences elsewhere.
  - First PR of the AI chat feature (PR A); the chat panel and schema context follow in PR B.
- **#74 feat: AI assistant chat panel per connection** (https://github.com/NelsonSantos/DataDeveloper/pull/74)
  - Adds the AI assistant to each connection: a chat panel that uses the Claude Code CLI the user already has signed in (no API key). The assistant only suggests; nothing is ever executed on the database.
  - **Chat panel** docked on the right (collapsible rail with an overlay), with several chats per connection (new, switch, rename, delete, automatic titles), a per-chat model picker (Sonnet by default) and Enter / Cmd-or-Ctrl+Enter send modes.
  - **Context**: the dialect, the object names and the structure (columns, keys) of the relevant tables, never row data. Attachments: files, the current query or selection, and tables or views. If a table was never described the model asks for it instead of guessing columns.
  - **Sessions**: each chat is a CLI session (`--session-id` / `--resume`) kept in a folder per connection under `ai-sessions/`, so only the new message is sent after the first one. A lost session is rebuilt from the stored history.
  - **Usage**: a ring next to the model button shows the context window; its popover shows the session and weekly state the CLI reports, with a link to the usage page. The CLI gives no plan percentages, so none are shown.
  - **From the editor**: "Ask AI about this error" on the Message tab sends the failed statement and its error to the chat; the editor context menu has Ask AI > Explain / Fix / Optimize on the selection or the whole editor.
  - **Housekeeping**: deleting a connection removes its chats, CLI sessions and session folder; side panels remember the width of their overlay, and the Schema Explorer gets the same usable default width as the chat.
  - README and `TODOS.md` updated (known debts: response language, attached files in the session folder, destructive SQL warning, Codex/Gemini).
- **#75 feat: warn before inserting a destructive script suggested by the AI** (https://github.com/NelsonSantos/DataDeveloper/pull/75)
  - Warns before a script suggested by the AI assistant that can lose data is placed in the editor. The check is local (no model, no extra tokens) and covers all five providers.
  - **What is flagged**: `DROP`, `TRUNCATE`, `DELETE`/`UPDATE` without a `WHERE`, a `WHERE` that is always true (`1 = 1`, `TRUE`, `'a' = 'a'`, trailing `OR 1 = 1`) and `ALTER TABLE ... DROP` of a column or constraint (`DROP DEFAULT`/`NOT NULL`/`IDENTITY` are not flagged). Statements that start with a CTE are recognised, and every risky statement of a script is reported.
  - **Dialect-aware reading**: comments, string literals and quoted identifiers are skipped per provider, so a keyword inside them never counts (MySQL `#` and backslash escapes, PostgreSQL `$$...$$` and `E'...'`, Oracle `q'[...]'`, SQL Server `[name]`).
  - **UI**: a risky code block shows an amber note with the reason, and "Insert in editor" needs a second click (with a Cancel button). Nothing is ever executed; the script is only placed in the editor.
  - Only what comes from the AI is checked for now; extending it to what the user types and runs is tracked in `TODOS.md`.
  - Known limits (documented in the detector): it cannot tell how many rows a `WHERE` matches, and it does not see dynamic SQL, routine bodies or `MERGE ... DELETE`.
  - README and `TODOS.md` updated.
- **#83 fix: keep the AI reply in the language of the user's message** (https://github.com/NelsonSantos/DataDeveloper/pull/83)
  - A question in English with tables named in Portuguese (`teste`) was answered in Portuguese.
  - The reply-language rule now opens the stable system prompt and says that table, column and file names, attachment comments and earlier messages are not a reason to switch language.
  - When the table structure precedes the question, the question is now labelled `User message:`, so the block of identifiers is not read as the message whose language to follow.
  - `TODOS.md` updated: a language setting in Preferences and app-built requests in the UI language stay as follow-ups.
  - This is an instruction to the model, so it can still miss. Changing the system prompt also rebuilds its cache on the first call of each chat.
- **#84 fix: copy and paste in the AI chat and its popups** (https://github.com/NelsonSantos/DataDeveloper/pull/84)
  - Copy and paste in the AI chat acted on the SQL editor, or did nothing.
  - The window's Cut/Copy/Paste/Undo shortcuts stayed with the last SQL editor when focus moved to the chat. Focusing a text of the chat now releases them; focusing a button does not, so Cmd/Ctrl+Z still undoes an "Insert in editor".
  - Popups (chat list rename, "Other model...", usage, table picker) are outside the panel's tree, so each one releases the shortcuts itself.
  - A single-line box silently dropped a paste starting with a line break: the rename and model boxes now paste multi-line text as one line.
- **#85 feat: send a failed AI chat question again** (https://github.com/NelsonSantos/DataDeveloper/pull/85)
  - Adds a "Try again" button to the latest error of the AI chat (also after Stop). The unanswered question and the error leave the conversation, and the same message goes out again with the same attachments and the currently selected model. The composer is left alone.
  - Fixes the table structure being omitted from the next question after a failed call (also after a schema refresh): only structures sent with answered questions count as known.
  - The button is not kept after another message, a chat switch, clearing the chat or closing the app.
  - The Claude CLI records a failed question in its session (checked with a non-existent model), so on a retry the model sees it twice.

## Included Commits
- b078ee5 Merge pull request #85 from NelsonSantos/feature/ai-chat-try-again
- 20e632c Merge pull request #84 from NelsonSantos/feature/ai-chat-clipboard-shortcuts
- 4add114 Merge pull request #83 from NelsonSantos/feature/ai-response-language
- 233e2de Merge pull request #75 from NelsonSantos/feature/ai-destructive-sql-warning
- 16c5c95 Merge pull request #74 from NelsonSantos/feature/ai-chat-panel
- e947a7c Merge pull request #73 from NelsonSantos/feature/ai-chat-provider
- b1a437a Merge pull request #72 from NelsonSantos/feature/readme-screenshots
