# Sofia

<p align="center">
  <img src="brand/logo.png" alt="Sofia logo" width="200">
</p>
<p align="center">
  <img src="https://img.shields.io/badge/C%23-blue.svg" alt="C#" />
  <img src="https://img.shields.io/badge/SQLite-blue.svg" alt="SQLite" />
  <img src="https://img.shields.io/badge/TypeScript-blue.svg" alt="TypeScript" />
  <img src="https://img.shields.io/badge/Vue-blue.svg" alt="Vue" />
  <img src="https://img.shields.io/badge/Vite-cyan.svg" alt="Vite" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-AGPL--3.0-blue.svg" alt="License: AGPL-3.0" /></a>
</p>
<p align="center">
  <img src="https://flagcdn.com/br.svg" alt="Brazil" height="28" /><br/>
  Made in Brazil.
</p>

Sofia is a local AI harness—an ASP.NET Core agent server and a Vue web interface, built from scratch (following [pi.dev](https://pi.dev)). It provides a comprehensive environment for AI development, featuring workspaces, parallel subagents, MCP support, change tracking, and local model discovery (Ollama, Unsloth, etc.).

<p align="center">
  <img src="brand/screenshot.png" alt="Sofia screenshot" />
</p>

## How it fits together

```
Sofia.UI (Vue 3.5 + Vite + TypeScript) ──REST + SignalR
├─ Sofia.Server (ASP.NET, .NET 10)
├─ SQLite (~/.sofia/sofia.sqlite)
├─ local runtimes: Unsloth, Ollama, LM Studio, llama.cpp, vLLM
├─ cloud: OpenAI-compatible and Anthropic APIs
└─ MCP servers (stdio and HTTP)
```

Local model runtimes are discovered automatically, together with each model's
context window.

## Download and run

Grab the zip for your OS from the
[latest release](https://github.com/icavalheiro/sofia/releases/latest). Builds
are self-contained: no .NET install needed.

| OS | Asset |
| --- | --- |
| Windows (x64) | `sofia-<version>-win-x64.zip` |
| Linux (x64) | `sofia-<version>-linux-x64.zip` |
| macOS Apple Silicon | `sofia-<version>-osx-arm64.zip` |
| macOS Intel | `sofia-<version>-osx-x64.zip` |

Verify (optional): download `SHA256SUMS` next to the zips and run
`sha256sum -c SHA256SUMS --ignore-missing` (macOS: `shasum -a 256 -c SHA256SUMS --ignore-missing`).

```powershell
# Windows
Expand-Archive sofia-<version>-win-x64.zip .
.\sofia-<version>-win-x64\Sofia.Server.exe
```

```bash
# Linux / macOS
unzip sofia-<version>-<rid>.zip
./sofia-<version>-<rid>/Sofia.Server
```

Then open http://127.0.0.1:5199. No pairing code is needed on the same machine.
Data lives in `~/.sofia`.

Environment variables the server reads:

- `SOFIA_HOME` — data folder (default `~/.sofia`).
- `SOFIA_URLS` — listen address; set it to expose the server (remote clients must pair).
- `SOFIA_LOCAL_ENDPOINTS` — extra local model runtimes to discover.
- Provider keys: `OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, `OPENROUTER_API_KEY`,
  `GEMINI_API_KEY`, `DEEPSEEK_API_KEY`, `GROQ_API_KEY`, `MISTRAL_API_KEY`,
  `XAI_API_KEY`, `OPENCODE_API_KEY`, `QWENCLOUD_API_KEY` (or set keys in Settings).

Optional dependencies: `git`, `ripgrep` and an installed browser are not required;
without them the related features degrade. The `browser` tool drives a browser
**already installed on the machine running the server** — Google Chrome, Microsoft
Edge, Brave, Vivaldi, Opera, Chromium or Firefox, looked up in the platform's
standard install locations and on `PATH` (override one with
`SOFIA_BROWSER_CHROME=/path/to/chrome`). It opens a **real window** on that
machine's desktop, with a dedicated Sofia profile under
`<SOFIA_HOME>/browsers/`, so the user can log in and keep using it; the agent
drives the same window. Firefox is supported over WebDriver BiDi and is
experimental. Chrome 136+ cannot be remote-debugged on your daily-driver profile,
so Sofia always uses its own. With no display (Docker, CI) or
`SOFIA_BROWSER_HEADLESS=1` the browser runs headless — the agent keeps working
through snapshots and screenshots, and only then may Playwright download its own
Chromium if no browser is installed at all. On Windows, the `screen` tool can also list native
OS windows and screenshot one; capturing brings the window to the front and asks your approval
for that specific window (remembered for the session). macOS and Linux window capture are not
implemented yet.

Unsigned builds: on Windows, SmartScreen may warn ("More info" → "Run anyway").
On macOS, if Gatekeeper blocks it run
`xattr -dr com.apple.quarantine sofia-<version>-osx-arm64`, and
`chmod +x Sofia.Server` if the executable bit was lost.

## Run with Docker

The easiest way to try Sofia is the Docker image, which bundles the server and
the UI. CI publishes it to `ghcr.io/icavalheiro/sofia` on every push to `main`.

```bash
docker compose up -d            # or: docker compose up -d --build  (build from this checkout)
docker compose exec sofia curl -s -X POST http://127.0.0.1:5199/api/pair
```

Open http://localhost:5199. Because the browser is outside the container, the
UI asks for a pairing code: paste the `code` printed by the second command
(choose "Pairing code" in the connect panel). Data lives in the `sofia-data`
volume; put the folders the agent should work on in `./workspaces` (mounted at
`/workspaces`, override with `SOFIA_WORKSPACES`). Host runtimes such as Ollama
are reachable at `host.docker.internal` (see `SOFIA_LOCAL_ENDPOINTS` in
`docker-compose.yml`). Per-platform self-contained builds ship with every
release tag (see above). A native desktop shell (`src/Sofia.Desktop`) wraps the
server and renders the web UI in the OS native WebView (WebView2 on Windows,
WebKit on macOS, WebKitGTK on Linux); a single-click installer remains future
work.

## Quickstart

```bash
# 1. Server (http://127.0.0.1:5199)
dotnet run --project src/Sofia.Server

# 2a. Built UI served by the server
cd src/Sofia.UI && npm install && npm run build   # then open http://127.0.0.1:5199

# 2b. Or the Vite dev server (proxies /api and /hubs to the server)
cd src/Sofia.UI && npm run dev                    # http://localhost:5183
```

Production: `dotnet publish src/Sofia.Server -c Release -o out` also builds
Sofia.UI (`npm ci` when `node_modules` is missing, then `npm run build`) and
ships it as `out/wwwroot`, so the published server serves the UI on the same
URL. Skip the UI build with `-p:BuildUiOnPublish=false` (Node.js is required
otherwise).

Self-contained build for one platform (what releases ship):

```bash
dotnet publish src/Sofia.Server -c Release -r win-x64 --self-contained true -p:InvariantGlobalization=true
```

Checks:

```bash
dotnet test Sofia.slnx
cd src/Sofia.UI && npm run typecheck
```

## Desktop app

A native desktop shell (`src/Sofia.Desktop`) wraps the server and renders the web
UI in the OS native WebView (WebView2 on Windows, WebKitGTK on Linux, WKWebView
on macOS). It launches the published `Sofia.Server` binary as a child process
(or, if one is already answering on port 5199, connects to it as an external,
permanent service that it does not own or stop).

### Prerequisites

- **.NET 10 SDK** (to build).
- **OS WebView runtime**:
  - Windows: WebView2 (preinstalled on Windows 10 1803+ with Edge).
  - Linux: WebKitGTK (`sudo apt install libwebkit2gtk-4.1-dev`).
  - macOS: WKWebView (built-in).

### Run from source

```bash
# Build the web UI first (so the server serves wwwroot)
cd src/Sofia.UI && npm run build

# Or run the Vite dev server in a separate terminal:
# cd src/Sofia.UI && npm run dev

# Run the desktop app
dotnet run --project src/Sofia.Desktop
```

The shell probes `http://127.0.0.1:5199/api/health`: if healthy it connects to
that server as an external, permanent service (it never owns or stops it),
otherwise it launches the resolved `Sofia.Server` binary and owns its lifecycle.
Set `SOFIA_SERVER_PATH` to override server discovery (useful in dev when the
binary cannot be located automatically).

### Build a distributable desktop app

```bash
# Publish for your platform
dotnet publish src/Sofia.Desktop -c Release -r win-x64 --self-contained true -o out-desktop
# Linux: use -r linux-x64, macOS Apple Silicon: -r osx-arm64, macOS Intel: -r osx-x64

# Run the published binary
./out-desktop/Sofia.Desktop
```

## Layout

- `src/Sofia.Desktop/` — Avalonia 12 native shell hosting the web UI in a platform WebView
- `src/Sofia.Server/` — the harness backend (agent loop, tools, providers, MCP, storage, API)
- `src/Sofia.Server.Tests/` — xUnit tests, including an in-process agent-loop test
- `src/Sofia.UI/` — the web interface
- `docs/server_api.md` — REST + SignalR contract between UI and server
- `docs/project_init.md` — server architecture
- `docs/front_end_init.md` — frontend architecture and conventions
- `brand/` — logo and visual identity

## Use Sofia from your editor (ACP)

Sofia ships an ACP bridge (`sofia-acp`) so editors like Zed, JetBrains IDEs and Neovim can drive it over stdio. See `docs/acp.md`.

## Know what you have open (VS Code editor bridge)

`ide/vscode/` is a small companion extension that tells Sofia which files your VS Code window has open, which one you
are looking at and what you selected — unsaved buffers included. The composer then shows one chip per open file of the
workspace, you switch off whatever should not travel, and the agent receives the exact path, line range and code.
Two tools cover the rest: `ide_state` (what is open right now) and `ide_open` (jump to a file/line from Sofia).

```bash
cd ide/vscode && npm install && npm run build && npx vsce package
code --install-extension sofia-editor-bridge-0.1.0.vsix
```

See [`ide/vscode/README.md`](ide/vscode/README.md) and `docs/server_api.md` → "Editor bridge".

## License

Sofia is free software: you can redistribute it and/or modify it under the terms
of the GNU Affero General Public License as published by the Free Software
Foundation, version 3 of the License. The full text is in [LICENSE](LICENSE).

Sofia is distributed in the hope that it will be useful, but WITHOUT ANY
WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
PARTICULAR PURPOSE. See the GNU Affero General Public License for more details.

The AGPL covers use over a network: if you run a modified Sofia and let other
people interact with it remotely, you must offer them the corresponding source
of your version (section 13).

Copyright (C) 2026 Ivan S Cavalheiro.

Third-party dependencies keep their own licenses (MIT, Apache-2.0, BSD, ...);
they are listed in `src/Sofia.UI/package-lock.json` and in the NuGet restore
graph.
