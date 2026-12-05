# Sofia editor bridge (VS Code)

<img src="media/icon.png" alt="" width="96" height="96" align="right" />

Tells a local [Sofia](../../README.md) harness which files this VS Code window has open, which one you are looking at
and what you have selected, so an agent knows exactly which code you mean when you say "fix this function".

- Nothing leaves the machine and nothing is persisted by the harness: the state lives in memory while this editor
  reports it (a 20 s heartbeat) and disappears 90 s after the last report.
- Only what you leave switched on in Sofia's composer travels with a prompt — the harness never sends your selections
  to a model on its own.
- The text comes from the editor buffer, so **unsaved changes are included** (the chips mark them).

## Install

From this folder:

```bash
npm install
npm run build
npx vsce package            # sofia-editor-bridge-0.1.0.vsix
code --install-extension sofia-editor-bridge-0.1.0.vsix
```

For development, open this folder in VS Code and press <kbd>F5</kbd> (Extension Development Host), or symlink the
folder into `~/.vscode/extensions/` after building.

## Settings

| Setting | Default | Meaning |
| --- | --- | --- |
| `sofia.enabled` | `true` | Report open files and selections at all. |
| `sofia.serverUrl` | `http://127.0.0.1:5199` | Where the Sofia server listens. |
| `sofia.token` | `''` | Bearer token, only for a Sofia server on another machine (pair a client first). |
| `sofia.debounceMs` | `250` | Delay after a selection or tab change before reporting it. |

Commands: **Sofia: editor bridge status** (prints the last report to the `Sofia` output channel) and
**Sofia: reconnect the editor bridge**.

## What it sends

`POST /api/ide/state` with one report per window:

- `editorId` (stable per window), `editorName`, `kind: "vscode"`;
- `workspaceFolders`: the folders open in this window; the server drops files outside them;
- `files`: every open tab — absolute path, language, `active`, `dirty`, line count, caret line, and up to 8 selections
  with their 1-based line range and the selected text (capped at 200 000 characters per selection).

The extension also long-polls `GET /api/ide/commands?editorId=…` and applies the commands Sofia sends back — today
`open` with a path and a line, which is what clicking an editor chip in the Sofia client does.

The full protocol is documented in [`docs/server_api.md`](../../docs/server_api.md), section "Editor bridge".

## Privacy

- The bridge is off with a single setting, and the harness has its own switch (Settings → General → Server → Editor bridge).
- The server never reads a file from disk on behalf of the bridge: every character of code comes from this extension.
- Selections are only sent to a model when the owner keeps the file switched on and presses send in Sofia.
