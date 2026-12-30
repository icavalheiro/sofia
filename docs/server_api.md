# Sofia.Server API

`src/Sofia.Server` is Sofia's own harness backend (ASP.NET Core, .NET 10,
minimal APIs, SQLite, SignalR). `src/Sofia.UI` is its only client. This file is
the contract between the two: REST for commands and queries, one SignalR hub
for live events.

- Default address: `http://127.0.0.1:5199` (loopback only). Override with
  `--urls` or the `SOFIA_URLS` environment variable.
- JSON is camelCase. Timestamps are ISO-8601 UTC strings.
- Errors: non-2xx with `{ "error": "human readable message" }`.
- The server serves the built UI (`src/Sofia.UI/dist`) at `/` when present. In
  dev, Vite proxies `/api` and `/hubs` to the server, so the UI always uses
  same-origin relative URLs unless the user connects to another server.

## Auth and pairing

Requests from loopback need no credentials. Any other client must send
`Authorization: Bearer <token>` (SignalR: `?access_token=<token>`).

| Method | Path | Body | Response |
| --- | --- | --- | --- |
| `POST` | `/api/pair` (loopback only) | – | `{ code, expiresIn }` (seconds) |
| `POST` | `/api/pair/connect` | `{ code }` | `{ token }` (code is single-use) |
| `GET` | `/api/health` | – | `{ status: "ok", name: "sofia", version }` |
| `GET` | `/api/server` | – | `{ version, urls: string[], dataDir, remoteAuth: boolean, networkReachable: boolean }` — `urls` are the machine's network addresses (never loopback); `networkReachable` is false while the server only listens on loopback |

## Live events (SignalR)

Hub: `/hubs/events`. The server pushes every event to every connected client
with the client method **`event`** and one argument:

```ts
interface SofiaEvent {
  type: string
  sessionId?: string
  workspaceId?: string
  data: unknown
}
```

| `type` | `data` | Meaning |
| --- | --- | --- |
| `workspace.updated` | `WorkspaceDto` (without `conversations`) | Created or changed |
| `workspace.deleted` | `{ id }` | |
| `session.created` | `SessionDto` (no `messages`) | New conversation (also subagent children, `parentId` set) |
| `session.updated` | `SessionDto` (no `messages`) | Title, model, usage, skills… changed |
| `session.deleted` | `{ id, workspaceId }` | |
| `session.status` | `{ status: SessionStatus, error?: string }` | Run state changed |
| `session.metrics` | `MetricsDto` | Live run readouts (≈2/s while running, and once when a request ends) |
| `session.prompt_progress` | `{ percent: number \| null }` | Prompt prefill progress (0–100); `null` hides the indicator. Only providers that expose it (currently llama.cpp with `return_progress`) send numeric values |
| `message.created` | `MessageDto` | Append to the transcript |
| `message.updated` | `MessageDto` | Replace the message with the same `id` |
| `message.delta` | `{ messageId, field: "text" \| "reasoning", delta }` | Append `delta` to that field |
| `message.deleted` | `{ ids: string[] }` | Removed (revert / compaction cleanup) |
| `mcp.updated` | `McpServerDto` | MCP server status changed |
| `lsp.status` | `LspServerView` | Language server status changed (started, crashed, shut down, restarted) |
| `models.updated` | `{}` | Re-fetch `/api/models` and `/api/providers` |
| `config.changed` | `{ scope: 'global' \| 'project', directory }` | Command / prompt / skill / agent Markdown or `AGENTS.md` / `CLAUDE.md` changed on disk (debounced per root, ≈400ms). `directory` is the harness home (`~/.sofia`) for `global` or the workspace folder for `project`; re-fetch `/api/commands`, `/api/agents` and — for `global` — `/api/skills` |
| `browser.updated` | `{ open: boolean, agent: boolean, url?: string, engine: string, title: string }` (`sessionId` = root conversation) | The conversation's browser window was opened or used by the agent (`agent: true`), or it was closed |
| `tasks.updated` | `{ sessionId, tasks: TaskDto[] }` | The conversation's task list changed (managed by the `tasks` tool) |
| `ide.updated` | `IdeUpdateDto` | An editor bridge client reported new state, or went away (`editor` absent) |

`SessionStatus = 'idle' | 'working' | 'waiting' (queued behind another conversation for a single-client model; clients show no spinner) | 'permission' | 'question' | 'error'`.

## Shared DTOs

```ts
type WorkspaceKind = 'folder' | 'chat'

interface WorkspaceDto {
  id: string
  name: string
  path: string            // '' for chat groups
  kind: WorkspaceKind
  icon: string
  modelId: string         // 'providerId/modelId' or ''
  expanded: boolean
  order: number
  conversations: ConversationSummaryDto[]   // newest first
}

interface ConversationSummaryDto {
  id: string              // = session id
  workspaceId: string
  title: string
  createdAt: string
  updatedAt: string
  status: SessionStatus
  parentId?: string       // set for subagent sessions
  archived?: boolean      // parked in the workspace's "Archived" folder
  archivedAt?: string     // set while archived
  pinned?: boolean        // kept at the top of the workspace's list
  lastTurnMs?: number     // how long the last request took, start to finish (waiting on the
                          // user's answers excluded); persisted in SQLite, so it survives a reload
  lastTurnAt?: string     // when that request finished
}

interface UsageDto {
  input: number; output: number; reasoning: number
  cacheRead: number; cacheWrite: number; cost: number
}
// `input` is the whole prompt (cached + uncached) for every provider, so
// cache hit % = cacheRead / input.

interface SessionDto extends ConversationSummaryDto {
  modelId: string
  agent: string           // 'build' | 'plan' | custom
  permissionMode: 'read-only' | 'ask' | 'plan' | 'workspace' | 'full'
  reasoningMode: 'off' | 'low' | 'medium' | 'high' | 'xhigh'
  usage: UsageDto
  context: { used: number; limit: number; systemTokens?: number; toolTokens?: number }
          // tokens of the last request / model window; the optional split is an estimate of the frozen prefix
          // (system prompt / tool schemas) — `used` covers them plus the messages. The prefix is frozen per
          // conversation, so the split keeps its last values across steps (only a session that never ran has none)
  activeSkills: string[]
  queued: number          // follow-ups waiting in the inbox
  queuedMessages: { id: string; text: string; delivery: 'steer' | 'queue'; attachments: AttachmentDto[] }[]
                          // the same prompts, steer first; they become real messages (same id) once sent to the model
  messages?: MessageDto[] // only on GET /api/sessions/{id}
}

interface AttachmentDto {
  id: string
  name: string
  kind: 'image' | 'video' | 'audio' | 'file'
  mime: string
  size: string            // human readable
  bytes: number
  url: string             // '/api/attachments/{id}' (relative to the server)
}

interface ToolCallDto {
  id: string
  name: string
  status: 'running' | 'success' | 'error'
  summary: string         // one line (main argument)
  input?: string          // pretty JSON arguments
  output?: string
  error?: string
  duration: string        // largest unit that has started: '873ms' / '1.2s' / '2.25m' / '1.05h', or 'running…'
  childSessionId?: string // task tool: the subagent session
  childModelId?: string  // task tool: model used by the subagent
  childBackground?: boolean // task tool: whether the subagent was spawned in the background
  images?: AttachmentDto[] // media the tool produced: screenshots, or images/audio/video from `read` (served from /api/attachments/{id})
  shown?: ShowItemDto[]  // items the `show_user` tool presented in the chat popup; also drives the reopen buttons
}

interface ShowItemDto {
  id: string             // 'show_…'; used in the content/asset URLs
  kind: 'image' | 'video' | 'audio' | 'html' | 'text' | 'markdown' | 'url'
  title: string
  caption?: string
  name: string           // file name or host
  mime: string
  size: string           // human readable
  bytes: number
  url: string            // '/api/show/{id}/content', '/api/show/{id}/asset/{path}', or an absolute http(s) URL
}

interface MessageDto {
  id: string
  sessionId: string
  role: 'user' | 'assistant'
  text: string
  createdAt: string
  model?: string          // display label of the model
  reasoning?: string
  reasoningMode?: 'off' | 'low' | 'medium' | 'high' | 'xhigh'
  attachments?: AttachmentDto[]
  toolCalls?: ToolCallDto[]
  permission?: {
    tool: string; description: string; choices: string[]
    resolved?: string; requestId: string
  }
  question?: {
    prompt: string; options: string[]; resolved?: string
    formId: string; fieldKey: string; multi: boolean
    extra?: string          // optional note the user added ("Anything else you want to add?"); absent when skipped
  }
  questionSet?: {
    questions: { prompt: string; options: string[]; fieldKey: string; multi: boolean }[]
    answers?: (string | null)[]; confirmed?: boolean; formId: string
    extra?: string          // optional note the user added ("Anything else you want to add?"); absent when skipped
  }
  error?: string
  summary?: boolean       // compaction summary card
  compaction?: { status: 'running'|'done'|'failed'|'skipped', auto: boolean, before: number, after?: number, error?: string, result?: string }  // system notice card: compaction progress/result (token counts are estimates)
  retry?: { attempt: number, attempts: number, error?: string }  // transient provider failure being retried (499/408/429/5xx, dropped socket, timeout, empty stream): set while the next attempt runs, cleared by the attempt that succeeds. `attempts` is 4 (one try + three retries); when they run out the failure becomes `error` and the session goes to `status: 'error'`
  knowledge?: KnowledgeEntryDto[]  // card-only message: notes learned from the conversation
  contextNotes?: string[] // user messages only: one line per change (notes, branch, date, mode, language, context files, skills) noticed since the conversation's system prompt was frozen; replayed to the model inside a `<context_updates>` block appended to that user turn
  editorContext?: EditorContextRef[] // user messages only: editor selections attached to this prompt (see "Editor bridge"); also rendered for the model inside an `<editor_context>` block
  usage?: UsageDto
  durationMs?: number
}

// The frozen system prompt (Session.FrozenPrompt / FrozenAgent / FrozenTools) and the
// volatile facts it was built from (Session.PromptFacts) are persisted but server-side
// only ([JsonIgnore]): they never appear in SessionDto, MessageDto, exports or SignalR events.

interface KnowledgeEntryDto {
  id: string
  scope: 'workspace' | 'agent'
  text: string
  why?: string            // utility argument the reviewer gave for keeping the note
  deleted?: boolean       // the user removed the note after it was announced
}

interface TaskDto {
  id: string
  title: string
  status: 'pending' | 'in_progress' | 'completed' | 'cancelled'
  createdAt: string
  updatedAt: string
}

interface MetricsDto {
  durationMs: number      // clock of the request in flight (0 between runs)
  lastTurnMs: number      // what the last finished request took (user-waiting time excluded)
  lastTurnAt?: string
  tokensPerSec: number
  usage: UsageDto         // session totals
  cost: number
  costAvailable: boolean  // false for free/local models
  context: { used: number; limit: number; systemTokens?: number; toolTokens?: number }
          // same shape as SessionDto.context: last request / model window plus the estimated frozen-prefix split
}
```

Permission cards carry three choices. They are `['Allow once', 'Allow for this session', 'Deny']`,
except native window capture, whose cards use
`['Allow once', 'Always allow this window', 'Deny']`: the second choice grants that one window
for the session (`Session.AllowedWindows`), not the whole tool.

Permission modes: `read-only` and `plan` block every write/command; `ask` prompts for writes,
commands, the browser and MCP tools; `workspace` allows reads, writes, commands, web tools and
the browser without prompting **inside the workspace root** — the workspace folder, or the
user's home folder for a chat workspace (a chat has no folder of its own, and its file/shell
tools work in the home folder) — and asks for any file tool path that resolves outside it; `full`
never asks. `browser` asks in every mode but `full` and `workspace`, and MCP tools ask in every
mode but `full`. `screen` (native windows) asks for **each window in every mode, including `full`**;
an approved window is remembered in that session only.

The `question` tool attaches its `question` / `questionSet` card to the assistant
message that made the call, so the prompt renders inside that reply (next to its
tool-call cards) instead of as a separate message. If that message already hosts
a card (several `question` calls in one step), the extra card gets its own
synthetic message. Such card-only messages are never replayed to the model.
Every question card (the tool's and the loop guard's) shows an optional
"Anything else you want to add?" note: the answer request may carry it as `extra`
(blank/whitespace is skipped), the server stores it on the card (`question.extra`
/ `questionSet.extra`, shown in the resolved summary) and the `question` tool
result appends `Additional note from the user: <note>` after its `Q:` / `A:`
lines when the note is non-blank. The loop guard forwards the note on Continue
(`The user added: <note>`: appended to the stream-cut nudge, or sent as a
steering user message after the step's tool results).

## Workspaces and sessions

| Method | Path | Body | Response |
| --- | --- | --- | --- |
| `GET` | `/api/workspaces` | – | `WorkspaceDto[]` (ordered) |
| `POST` | `/api/workspaces` | `{ kind, path?, name?, icon?, modelId? }` | `WorkspaceDto` (folder: path must exist; one empty conversation is created) |
| `PATCH` | `/api/workspaces/{id}` | `{ name?, icon?, modelId?, expanded?, order? }` | `WorkspaceDto` |
| `DELETE` | `/api/workspaces/{id}` | – | `204` (sessions removed, files untouched) |
| `POST` | `/api/workspaces/{id}/sessions` | `{ title? }` | `SessionDto` (the new chat starts on the workspace's base model; permission/reasoning modes are copied from the workspace's most recent chat. A model that is unknown or switched off in Settings falls back to the server default) |
| `GET` | `/api/sessions/status` | – | `{ [sessionId]: SessionStatus }` (non-idle only) |
| `GET` | `/api/sessions/{id}` | – | `SessionDto` with `messages` |
| `PATCH` | `/api/sessions/{id}` | `{ title?, modelId?, agent?, permissionMode?, reasoningMode?, sandbox? }` | `SessionDto` |
| `DELETE` | `/api/sessions/{id}` | – | `204` |
| `POST` | `/api/sessions/{id}/archive` | – | `SessionDto` (aborts a live run, sets `archived: true`; the UI parks it in the workspace's **Archived** folder) |
| `POST` | `/api/sessions/{id}/unarchive` | – | `SessionDto` (`archived` cleared) |
| `POST` | `/api/sessions/{id}/pin` | – | `SessionDto` (`pinned: true`; first among the pinned) |
| `POST` | `/api/sessions/{id}/unpin` | – | `SessionDto` (`pinned` cleared) |
| `PUT` | `/api/workspaces/order` | `{ ids: string[] }` | `204` (manual order of the sidebar tree: first id = top, workspace folders first and chat groups after them; ids the server does not know are ignored and the workspaces it knows but the client omitted keep their place at the end) |
| `PUT` | `/api/workspaces/{id}/sessions/order` | `{ ids: string[] }` | `204` (manual order, first id = top; lists are sorted pinned first, then by this order, then by recency) |
| `POST` | `/api/sessions/{id}/prompt` | `PromptRequest` | `{ messageId }` |
| `POST` | `/api/sessions/{id}/command` | `{ name, arguments?, attachments?: string[] }` | `{ messageId }` |
| `POST` | `/api/sessions/{id}/abort` | – | `204` |
| `DELETE` | `/api/sessions/{id}/queued/{messageId}` | – | `204` (removes a follow-up that is still waiting in the inbox — steer or queued — before it reaches the model; `404` when it is already sent, `409` when the run has ended) |
| `POST` | `/api/sessions/{id}/compact` | – | `204` (summary arrives as a `message.created` with `summary: true`) |
| `POST` | `/api/sessions/{id}/revert` | `{ messageId }` | `{ removed: string[], restoredFiles: string[] }` (every message from `messageId` on goes away; a compaction whose summary is removed is undone, so the messages it had folded are replayed to the model again, and `context.used` is recomputed from what survives) |
| `POST` | `/api/sessions/{id}/continue` | – | `{ messageId }` (regenerates the next assistant step from the current history without adding a user turn) |
| `POST` | `/api/sessions/{id}/retry` | `{ messageId }` | `{ messageId }` (retries the exact message: a user message is removed and re-sent, an LLM message is regenerated from the history up to it; files restored) |
| `POST` | `/api/sessions/{id}/branch` | `{ messageId }` | `SessionDto` with `messages` (new session in the same workspace titled "<title> (branch)", holding a copy of the history up to and including `messageId`; subagent conversations and file snapshots are copied too, workspace files are not forked; branching before a compaction unfolds the messages that summary had folded; `409` while a reply is running; the new session also arrives as `session.created`) |
| `POST` | `/api/sessions/{id}/permissions/{requestId}` | `{ decision: 'once' \| 'always' \| 'reject' }` | `204` |
| `POST` | `/api/sessions/{id}/questions/{formId}` | `{ answers: (string \| string[] \| null)[], extra?: string }` | `204` (`extra` is the optional "Anything else you want to add?" note; omitted or blank means skipped) |
| `GET` | `/api/sessions/{id}/diff` | – | `FileDiffDto[]` (files changed by this session; the ones Git ignores through `.gitignore` are left out — their snapshots stay, so reverting still restores them) |
| `POST` | `/api/sessions/{id}/skills` | `{ skillId }` | `SessionDto` |
| `DELETE` | `/api/sessions/{id}/skills/{skillId}` | – | `SessionDto` |
| `GET` | `/api/sessions/{id}/tasks` | – | `TaskDto[]` (the conversation's task list, managed by the `tasks` tool) |
| `DELETE` | `/api/sessions/{id}/tasks` | – | `204` (clears the conversation's task list; broadcasts `tasks.updated`) |
| `GET` | `/api/sessions/{id}/export` | – | `{ version: 1, info: SessionDto, messages: MessageDto[] }` |
| `GET` | `/api/search` | `q, workspaceId?, includeArchived?, includeSubagents?, limit?` | `{ results: [{ sessionId, workspaceId, title, updatedAt, archived, score, hits: [{ messageId, seq, role, createdAt, snippet, highlights:[[start,len]] }] }] }` (400 on empty q, 404 unknown workspaceId) |
| `POST` | `/api/sessions/import` | `{ workspaceId?, info, messages }` | `SessionDto` |
| `GET` | `/api/stats` | – | `{ sessions, prompts, steps, tokens: { input, output }, cost, activeDays, streak }` |

A new conversation is named by its own model from its first user prompt, **before the reply starts working on it**: the
run persists the user message, then sends one tiny one-shot request (a constant naming instruction as the system
message, the prompt as the user message, no tools, reasoning off) and waits for the answer before its own first model
request — so a single-slot runtime (a local model) serves the title first instead of after the whole reply. The user
message is the text the model will actually read: a slash command contributes its expanded instructions instead of the
bare `/name` the user typed. The answer is published as `session.updated` with the new `title`; until it lands the
session keeps the default title ("New conversation"). The wait is bounded (60 s): if the call fails, times out or
returns nothing, the first line of the prompt (≤ 60 characters) names the conversation and the run goes ahead. A
conversation renamed in the meantime is never overwritten, and it is named only once. Subagent conversations
(`parentId` set) keep the first-line title.

```ts
interface PromptRequest {
  text: string
  attachments?: string[]        // ids from POST /api/attachments
  delivery?: 'prompt' | 'steer' | 'queue'
  modelId?: string              // applied to the session before the run
  agent?: string
  permissionMode?: string
  reasoningMode?: string
  sandbox?: boolean | null
  sandboxEffective?: boolean
  references?: { kind: 'session', id: string, title: string }[]
}
```

Delivery semantics (pi.dev): `steer` is injected after the tool call that is
running and skips the remaining queued tool calls of that step; `queue` waits
until the agent finishes, then runs as the next turn. `prompt` on a busy session
behaves like `queue`. While waiting, both appear in `SessionDto.queuedMessages`
(carried by `session.updated`); the UI shows them greyed out under the
transcript. A steer is stored as a normal user message, but the model history
folds it into the tool results it interrupted (no new user turn) so the prompt
cache of the earlier steps survives.

## Models and providers

| Method | Path | Body | Response |
| --- | --- | --- | --- |
| `GET` | `/api/models` | – | `ModelDto[]` (each with `enabled`; disabled models stay listed so they can be switched back on) |
| `POST` | `/api/models/enabled` | `{ id?, ids?, enabled }` | `204` (`id` and/or `ids` for bulk changes; persisted in the server config; disabled models are hidden from pickers and the available-models list, skipped as default and rejected when chosen for a session — Settings → Models → provider card → "Manage models" switches them back on) |
| `POST` | `/api/models/single-client` | `{ id?, ids?, enabled }` | `204` (marks models as serving one conversation at a time — runs queue, subagents first, and a conversation keeps the model until its run ends. **Local models are single client by default**; switching one off stores it in `config.MultiClientModels`, switching it back on clears that and returns to the default. Cloud models stay opt-in via `config.SingleClientModels`.) |
| `GET` | `/api/providers` | – | `ProviderDto[]` |
| `GET` | `/api/providers/presets` | – | `ProviderPresetDto[]` |
| `POST` | `/api/providers` | `{ name, type, baseUrl, apiKey?, models?: string[], presetId? }` | `ProviderDto` |
| `PATCH` | `/api/providers/{id}` | `{ enabled?, apiKey?, baseUrl?, name?, preserveThinking?, icon? }` | `ProviderDto` (`preserveThinking` = resend earlier reasoning as `reasoning_content`; default on for deepseek/opencode-go, off elsewhere. `icon` = Lucide key shown in Settings; an **empty string resets it to the automatic icon**, an absent field leaves the choice untouched) |
| `DELETE` | `/api/providers/{id}` | – | `204` (discovered local providers are disabled instead) |
| `POST` | `/api/providers/refresh` | – | `ProviderDto[]` (re-runs local discovery and model listing) |
| `POST` | `/api/providers/probe` | `{ type, baseUrl, apiKey? }` | `{ models: ModelDto[] }` (does not save) |
| `POST` | `/api/providers/github-copilot/login` | – | `CopilotDeviceFlow` (starts the GitHub OAuth device flow) |
| `POST` | `/api/providers/github-copilot/login/poll` | `{ deviceCode }` | `{ status: 'pending' \| 'success' \| 'expired' \| 'denied', interval?, provider? }` (on `success` the GitHub token is stored on the `github-copilot` provider, which is created/enabled) |

```ts
interface ModelDto {
  id: string               // 'providerId/modelId'
  providerId: string
  modelId: string
  label: string
  provider: string         // provider display name
  providerIcon?: string    // icon key inherited from the provider (see the provider's `icon`)
  local: boolean
  contextLength: number
  maxOutput: number
  context: string          // '128K ctx'
  connected: boolean
  reasoning: boolean
  vision: boolean          // accepts image input (runtime modalities or known family)
  audio: boolean           // accepts audio input (runtime modalities or known family)
  video: boolean           // accepts video input (runtime modalities only)
  loaded?: boolean         // local runtimes that report it
  enabled: boolean         // false when switched off in Settings
  singleClient?: boolean   // one conversation at a time; true by default for local models
}

interface ProviderDto {
  id: string
  name: string
  kind: 'local' | 'cloud'
  type: 'openai' | 'openai-responses' | 'anthropic'
  baseUrl: string
  status: 'connected' | 'disconnected' | 'error'
  detail: string
  enabled: boolean
  custom: boolean
  discovered: boolean
  hasKey: boolean
  models: number
  icon: string            // effective icon key: user choice, else preset/runtime default, else local/cloud
  iconOverride?: string | null  // the user's choice; omitted when the icon is automatic
}

interface ProviderPresetDto {
  id: string; name: string; type: 'openai' | 'openai-responses' | 'anthropic'; baseUrl: string; envKey?: string
  auth?: 'github-device'   // sign in through the GitHub device flow instead of pasting a key
  note?: string
}

interface CopilotDeviceFlow { deviceCode: string; userCode: string; verificationUri: string; interval: number; expiresIn: number }
```

Local discovery probes Unsloth Studio (`:8888`), Ollama (`:11434`), llama.cpp
(`:8080`), vLLM (`:8000`) and LM Studio (`:1234`) on start and on refresh.
Context windows come from each runtime's own metadata (`context_length`,
`max_model_len`, `/props` `n_ctx`, Ollama `/api/show`), then a built-in table
for cloud models, then a 32K fallback. Cloud providers are enabled from
`OPENAI_API_KEY`, `ANTHROPIC_API_KEY`, `OPENROUTER_API_KEY`, `GEMINI_API_KEY`,
`DEEPSEEK_API_KEY`, `GROQ_API_KEY`, `MISTRAL_API_KEY`, `XAI_API_KEY`,
`OPENCODE_API_KEY`, `QWENCLOUD_API_KEY`, `COPILOT_GITHUB_TOKEN` or keys
saved through the API. Every model of a `local` provider is single client by
default — the runtime rebuilds its context whenever it switches conversations
— and Settings → Models can switch that off per model.

Provider presets with specific behaviour:

- **DeepSeek Platform** (`deepseek`, `https://api.deepseek.com`): thinking is
  toggled with `thinking: { type }` + `reasoning_effort`, and each assistant
  turn's `reasoning_content` is sent back (the API rejects tool conversations
  that drop it).
- **OpenCode Go** (`opencode-go`, subscription): models are listed from
  `/inference/go/v1/models`; each model is routed to Chat Completions
  (`/inference/go/openai/v1`) or Anthropic Messages (`/inference/go/anthropic`,
  Claude, Qwen and MiniMax M2/M3). Models only served through the Responses or
  Google APIs (GPT, Grok, Muse Spark, Gemini) are not offered. Go rejects
  third-party requests that do not identify themselves: it gets the
  `sofia/<version>` agent user agent and `x-opencode-session`, without which the
  gateway answers `MissingSessionID`.
- **QwenCloud Token Plan** (`qwencloud`, subscription, Singapore region):
  OpenAI-compatible endpoint; reasoning is switched with `enable_thinking`.
- **GitHub Copilot** (`github-copilot`, subscription): signs in with the OAuth
  device flow (client id overridable with `SOFIA_GITHUB_CLIENT_ID`) or a
  pasted GitHub token; the server exchanges it for a short-lived Copilot token
  in memory. Only models that support `/chat/completions` are listed.

Subscription providers report zero per-token cost.

Session identity (`Providers/ProviderIdentity.cs`) applies to **every** provider, so a Sofia conversation keeps one
id through any gateway in front of a model. Each LLM request carries the same conversation id under the generic and
proxy-specific names — `x-session-id`, `x-litellm-trace-id` (LiteLLM's highest-priority session header),
`x-claude-code-session-id` (Claude Code compatible gateways; LiteLLM also auto-detects any
`x-<vendor>-session-id`) and `x-dynamo-session-id` (NVIDIA Dynamo) — plus the vendor's own name where it differs:
`x-opencode-session` for Go, and `x-amzn-bedrock-agentcore-runtime-session-id` (padded to AWS's 33-character
minimum) with `x-amzn-bedrock-agentcore-policy-session-id` for a Bedrock AgentCore endpoint. Names an endpoint does
not know are inert; `x-claude-code-session-id` is omitted when the endpoint is Anthropic itself. Requests with no
conversation (model discovery, probes) fall back to one stable per-process `harness_…` id, so none leaves unidentified.

## Agents, commands, skills

| Method | Path | Response |
| --- | --- | --- |
| `GET` | `/api/agents?directory=` | `{ id, name, description, mode: 'primary' \| 'subagent' \| 'all', source: 'builtin' \| 'global' \| 'project', path? }[]` (built-ins first; `directory` adds the workspace's agents) |
| `GET` | `/api/commands?directory=` | `{ name, description, source: 'builtin' \| 'global' \| 'project', agent?, model?, subtask?, path? }[]` |
| `GET` | `/api/skills?directory=` | `{ id, name, description, path, content, source }[]` (the Settings → Skills tab omits `directory`, so it lists only global skills) |
| `GET` | `/api/files?directory=` | `string[]` of workspace-relative file paths (recursive, capped at 2000, ignored/build folders excluded) |

Agents are the built-ins (`build`, `plan`, `general`, `explore`) plus Markdown
files in `~/.sofia/agents`, `<workspace>/.agents/agents` and
`<workspace>/.sofia/agents` (other harnesses' folders are not read; `.sofia`
wins over `.agents`): frontmatter `description`, `mode` (`subagent` default |
`primary` | `all`), `tools` (comma list, e.g. `read, grep, bash`), `mcp`,
`model` (default model id), `reasoning` (default reasoning mode); the body
is the system-prompt addendum. `primary`/`all` agents show in the agent picker
(`PATCH /api/sessions/{id}` `{ agent }`); `subagent`/`all` ones are `task`
targets and can be called with `@name` in a prompt: the server keeps the text
as typed and gives the model a hidden note to delegate through `task`.

Commands are Markdown prompt templates in `~/.sofia/commands`,
`~/.sofia/prompts`, `<workspace>/.agents/commands`, `.agents/prompts`,
`<workspace>/.sofia/commands`, `.sofia/prompts` (project overrides global, and
`.sofia` overrides `.agents`) plus the
built-ins `compact` and `init`. Sub-folders are part of the name (`git/pr` →
`/git/pr`). Frontmatter: `description`, `agent` (a primary agent takes over the
session; a subagent gets the work delegated), `model` (`providerId/modelId`,
switches the session), `subtask: true` (delegate instead of running inline).
`POST /api/sessions/{id}/command` expands `$ARGUMENTS` / `$1`…`$9`, ``!`cmd` ``
(output injected — only when the session's permission mode is `full` or `workspace`, otherwise
left as text) and `@path` (a file inside the workspace is appended as a
`<file>` block). Unknown command → `404`, unknown `agent` / `model` → `400`.

Skills are `SKILL.md` folders under `~/.sofia/skills`,
`<workspace>/.agents/skills` (the shared agentskills folder) and
`<workspace>/.sofia/skills`.

All of these files are read on every message, so edits need no restart. The
server also watches them — the harness home recursively (filtered to the
folders above, never the database or attachments) plus each workspace's root for
`AGENTS.md` / `CLAUDE.md` and its `.sofia` and `.agents` folders recursively —
and publishes a debounced `config.changed`, which is what makes a command
written seconds ago show up in the composer palette. Other harnesses' folders
are neither read nor watched.

The read-only `sofia_info` tool (topics `overview`, `skills`, `commands`,
`agents`, `mcp`, `providers`, `config`, `context`) tells agents where all of
this lives and how to change it; API keys, MCP tokens/env values and URL
credentials are never included.

## Knowledge notes

Short learnings the harness distils from a finished conversation (see
`docs/project_init.md`). Each note is scoped to a **workspace** (project facts) or
an **agent** (how that agent should behave, e.g. user preferences) and is injected
into the matching system prompts. The reviewer must justify every note as useful —
items it does not mark `"useful": true` with a `why` argument are dropped, so only
notes that earned their place are stored. When notes are generated the session gets
a card-only assistant message with `knowledge: KnowledgeEntryDto[]` (never replayed
to the model); the card shows each note's utility argument. Deleting a note marks
its entry `deleted: true` on that card and publishes `message.updated`.

Agents can also read and write notes through the `notes` tool (actions `list`,
`save`, `delete`). Scope `workspace` uses the same notes as above (so they show up
in `GET /api/knowledge` and the system prompt). Scope `chat` is a per-conversation
scratchpad (`scope: 'chat'`, `sessionId` = the chat, or its parent for subagents)
that is **not** returned by `GET /api/knowledge`, never injected into the prompt
and removed together with the session.

### Memory tool

Agents also have a `memory` tool: a per-workspace key/value store (no HTTP
endpoint, no event, not injected into the prompt). Actions: `list` (default),
`get` (`key`), `set` (`key`, `value`; an empty value deletes the key). Keys are
≤ 100 characters of `[A-Za-z0-9._:/-]`, values ≤ 20 000 characters, ≤ 200 keys per
workspace; violations come back as a tool error. Entries are shared by all chats
and subagents of the workspace and removed with it. Allowed in every permission
mode (`ToolKind.Read`).

| Method | Path | Response |
| --- | --- | --- |
| `GET` | `/api/knowledge?workspaceId=&agent=` | `KnowledgeNote[]`, newest first. `workspaceId` keeps that workspace's notes plus all agent notes; `agent` keeps that agent's notes plus all workspace notes |
| `DELETE` | `/api/knowledge/{id}` | `204` (`404` when unknown) |

```ts
interface KnowledgeNote {
  id: string
  scope: 'workspace' | 'agent'
  workspaceId: string     // workspace the note was learned in
  agent: string           // agent that was running
  text: string
  why: string             // utility argument from the review ('' on notes saved by the `notes` tool)
  sessionId: string
  messageId: string       // the card that announced it
  createdAt: string
}
```

## Session search

`GET /api/search` runs an in-memory inverted index (BM25) over user/assistant message text, rebuilt from SQLite on startup and kept current by `message.created`, debounced `message.updated`, `message.deleted` and `session.deleted` events. Tokenizer: lowercase + diacritic folding; the last query term matches by prefix (`sess` -> `session`); quoted phrases are matched verbatim. Results are grouped by session (best score first, up to 3 snippets per session, each with `[start, len]` highlight ranges relative to its snippet) and filtered by `workspaceId` (all workspaces when omitted), `includeArchived` (default false) and `includeSubagents` (default false: sessions whose parent is another session are excluded).

Agents get two read-only tools over the same index (available to every built-in agent, allowed in plan mode):

- `session_search` - `query`, `scope` (`workspace` default | `all`), `limit` (<= 50). Session-grouped snippets; the calling session is excluded.
- `session_read` - `sessionId`, optional `fromSeq`, `around` (a message id: reads a window around it), `maxMessages` (<= 40), `scope`. Returns the transcript as `[role #seq] text` lines wrapped in `<session_transcript>`; restricted to the calling session's workspace unless `scope: 'all'`.

Both redact secret-like strings (API keys, tokens, `api_key = ...` assignments) from their output.

The composer's `@session` mention sends `references: [{ kind: 'session', id, title }]` with the prompt; the server appends a hidden hint - one `<session_reference id="..." title="..." />` per reference - instructing the model to fetch the referenced session with `session_read`.

## MCP servers

| Method | Path | Body | Response |
| --- | --- | --- | --- |
| `GET` | `/api/mcp` | – | `McpServerDto[]` |
| `POST` | `/api/mcp` | `{ name, transport: 'command' \| 'web', command?, url?, token?, env? }` | `McpServerDto` (connects right away) |
| `POST` | `/api/mcp/{id}/connect` | – | `McpServerDto` |
| `POST` | `/api/mcp/{id}/disconnect` | – | `McpServerDto` |
| `DELETE` | `/api/mcp/{id}` | – | `204` |

```ts
interface McpServerDto {
  id: string; name: string; transport: 'command' | 'web'
  command: string; url: string; hasToken: boolean; enabled: boolean
  status: 'connected' | 'error' | 'stopped' | 'pending'
  error?: string; tools: number; toolNames: string[]
}
```

## Language servers (LSP)

Code intelligence through the Language Server Protocol. Four built-in servers
are known (`typescript`, `html`, `css`, `csharp`); each is started lazily per
workspace folder on first use and shut down after ~10 idle minutes. The agent
gets two tools from this: `lsp` (read: diagnostics, definition, references,
hover, document_symbols, workspace_symbols) and `lsp_rename` (write: applies
the server's WorkspaceEdit text edits; resource operations are refused).
`edit`/`write` append the new LSP errors of the touched files to their result
(`\n\nLSP errors:\n…`, capped at 20 entries / 2 KB) when a server is available —
never failing or hanging the write.

| Method | Path | Body | Response |
| --- | --- | --- | --- |
| `GET` | `/api/lsp` | – | `LspServerView[]` (one per built-in server, aggregated over all workspaces) |
| `POST` | `/api/lsp/{id}/install` | – | `{ ok: boolean, output: string, status: string }` (runs the server's install command through the user's shell; the UI must confirm first) |
| `POST` | `/api/lsp/{id}/restart` | – | `LspServerView` (drops the live clients; they come back on next use) |

```ts
interface LspServerView {
  id: string                      // 'typescript' | 'html' | 'css' | 'csharp'
  name: string                    // display name
  command: string                 // effective command line (user override or built-in)
  executable: string | null       // resolved path on PATH, null when not installed
  enabled: boolean                // global switch + per-server setting
  status: 'missing' | 'disabled' | 'stopped' | 'starting' | 'running' | 'error'
  error?: string                  // last start/crash failure (status = 'error')
  installCommand: string          // e.g. `npm i -g typescript-language-server typescript`
  installHint: string             // short human-readable hint
  extensions: string[]            // file extensions the server handles
  runningIn: string[]             // workspace roots with a live client right now
}
```

Settings live in the global config (see below): `lsp = { enabled, autoDiagnostics, servers: { [id]: { enabled, command? } } }` — per-server `command` overrides the built-in command line. Config changes apply to new clients; use restart to pick them up on running ones.

## Godot tools (`godot`, `godot_editor`)

Native Godot 4 support, a superset of the `@coding-solo/godot-mcp` MCP server
the same features are usually reached through. Both tools are folder-workspace
only and appear for the `build` and `general` agents.

`godot` (`ToolKind.Execute`, so it asks for permission; not available in plan
mode) covers the engine, the project, the game process and scene **files**:

- `version`, `list_projects` (`directory`, `recursive`), `project_info`;
- `launch_editor` (starts `godot -e --path …` and tracks the process),
  `editors`, `run` (`scene?`, `headless?`, `args?`), `stop`, `output` (`tail`);
- `create_scene`, `add_node`, `set_property`, `remove_node`, `tree`,
  `load_sprite`, `save_scene`, `export_mesh_library`, `get_uid`,
  `resave_resources`.

Scene actions shell out to a bundled GDScript (embedded in the server assembly,
extracted to `<dataDir>/godot/scripts/godot_operations.gd`) exactly like the MCP:

```text
godot --headless --path <project> --script <script> <operation> '<json>'
```

It uses `PackedScene.pack()` + `ResourceSaver.save()`, so Godot itself writes the
`.tscn`; the script prints one machine line `__SOFIA__ {"ok":true,"data":{…}}`
and exits non-zero on failure, which is what the tool reads (no `stderr`
substring guessing). Each call has a timeout (default 120 s, `timeout` up to
600 s) and kills the whole process tree on expiry.

Property values are typed: `"Vector2(64, 32)"`, `"Color(1,0,0,1)"`,
`"NodePath(\"../Player\")"`, `&"group"`, `"res://icon.svg"`, or the explicit
`{"__type":"Vector2","value":[64,32]}` form; enums accept the member name. Every
property is validated against the node's property list and reported in
`warnings` when it does not exist or its type does not match.

`godot_editor` (`ToolKind.Write`) edits the scene **open in the running Godot
editor** — including unsaved changes — through the `sofia_bridge` addon:
`status`, `install`, `uninstall`, `open_scene`, `scenes`, `tree`, `node`,
`add_node`, `set_property`, `delete_node`, `duplicate_node`, `select`, `save`,
`reload`, `close_scene`, `play` (`main|current|scene`), `stop_play`. Node
creation/removal/duplication and property changes go through
`EditorUndoRedoManager`, so the user can undo them with Ctrl+Z.

### Editor bridge protocol

`install` writes `<project>/addons/sofia_bridge/{plugin.cfg,plugin.gd,commands.gd,bridge.json}`
from embedded resources and adds `res://addons/sofia_bridge/plugin.cfg` to
`project.godot`'s `[editor_plugins] enabled=` list (backup:
`project.godot.sofia.bak`; no other line is touched). The addon is **never**
installed automatically and must be enabled by restarting the editor; Godot reads
the plugin list at startup.

The addon **dials out** to the server on `127.0.0.1:<godotBridgePort>` (nothing
listens inside the project, several editors can connect at once). Messages are
newline-delimited JSON:

```text
plugin → server  {"t":"hello","protocol":1,"token":"…","project":"D:/proj","engine":"4.7.2.stable.mono"}
server → plugin  {"t":"welcome","protocol":1}
server → plugin  {"id":"7","op":"scene.tree","params":{…}}
plugin → server  {"id":"7","ok":true,"result":{…}} | {"id":"7","ok":false,"error":{"code":"…","message":"…"}}
```

The token is generated per project on first install and stored in
`<dataDir>/godot/bridges.json`; a connection with an unknown project or a wrong
token is rejected. All editor API calls run in the plugin's `_process` (main
thread). Structured errors: `no_scene`, `scene_unsaved`, `unknown_class`,
`bad_property`, `not_found`, `unknown_op`, plus `auth`/`protocol_mismatch` at
handshake time; the tool turns "not connected" into an actionable message
(addon missing vs editor closed vs restart needed).

Limits: the bridge cannot read the running game's scene tree or console (the
editor's debugger docks own those messages and do not expose them to plugins);
use `godot run`/`output` for game output. `godot_editor` and `godot` should not
edit the same scene at the same time.

## Background processes

Long-running commands (dev servers, watchers) started by the agent's processes
tool (actions start, list, output, kill). They are killed with their
conversation and on server shutdown.

- `GET /api/processes?sessionId=` → `[{id, command, cwd, sessionId, pid, status (running|exited|killed), exitCode, startedAt, endedAt}]`
- `GET /api/processes/{id}/output?tail=200` → `{info, output}`
- `POST /api/processes/{id}/kill` → the updated process (404 if unknown)
- `POST /api/processes/clear` → `{ removed }` (forgets the finished ones — exited or killed — and keeps the running ones)

## Browser window

Each conversation can own **one real browser window** on the machine running the
server: an installed Chrome-family browser (`chrome`, `edge`, `brave`, `vivaldi`,
`opera`, `chromium`) that Sofia starts itself and drives over CDP, or the
installed Firefox driven over WebDriver BiDi (channel `moz-firefox`). The agent's
`browser` tool drives it; the user works in the same window natively (right-click
menu, DevTools, native `<select>`/file pickers, their own keyboard layout).
Nothing is streamed to the UI — screenshots in the chat are how a remote user
sees the page. Subagent conversations share their parent's window (`parentId` is
resolved to the root).

| Method | Path | Body | Response |
| --- | --- | --- | --- |
| `GET` | `/api/browsers` | – | `{ engines: [{ id, kind, path, version }], auto: string \| null, default: string, headless: boolean }` |
| `GET` | `/api/sessions/{id}/browser` | – | `{ open: boolean, engine?: string, url?: string, title?: string }` |
| `POST` | `/api/sessions/{id}/browser/open` | `{ browser?: string }` | `{ open: true, engine, url, title }` (`400` when that engine is not installed) |
| `POST` | `/api/sessions/{id}/browser/close` | – | `204` (closes the window) |

Engine ids are `auto`, `chrome`, `edge`, `brave`, `vivaldi`, `opera`, `chromium`
and `firefox`; `kind` is `chromium` (CDP) or `firefox` (BiDi). `auto` resolves to
the first installed Chromium-family engine, else Firefox — asking for an engine
that is not installed fails with a message listing what is. Detection uses the
platform install paths (plus `PATH`); `SOFIA_BROWSER_<ID>` (for example
`SOFIA_BROWSER_CHROME=C:\tools\chrome.exe`) overrides the executable.

- **Profiles**: one per conversation and engine, `<SOFIA_HOME>/browsers/<sessionId>/<engine>/`,
  so cookies and logins survive a restart. The daily-driver profile is never used (Chrome 136+
  refuses remote debugging on it, and a running Chrome holds the profile lock). Deleting a
  conversation closes its window and removes its profiles.
- **Launch**: Chromium gets `--user-data-dir=<profile> --remote-debugging-port=0` plus
  `--no-first-run --no-default-browser-check --no-service-autorun --disable-backgrounding-occluded-windows
  --disable-renderer-backgrounding --disable-background-timer-throttling
  --disable-features=Translate,CalculateNativeWinOcclusion --remote-allow-origins=*` (a covered window stays
  visible to the page: Chrome's occlusion tracking would otherwise mark it hidden, no frames, 1 Hz timers);
  Chromium picks the free loopback port itself and writes it into `<profile>/DevToolsActivePort` (an explicit
  port writes no such file), and Sofia then connects with `ConnectOverCDP(NoDefaults: true)`, so the window
  carries no Playwright automation flags and uses the default browser context. Firefox is
  opened with `LaunchPersistentContext(Channel: "moz-firefox")`.
- **Re-attach**: `<profile>/instance.json` (`{ engine, executable, pid, port, sessionId, startedAt }`)
  lets a restarted server re-attach to a window the user still has open; `DevToolsActivePort`
  makes the profile directory alone enough, so a lost `instance.json` does not open a second
  window. Records whose conversation is gone are killed (only when the pid still runs the
  recorded executable) and records that point at nothing are pruned. A failed attach never
  kills a window that still answers on its port, and a launch that finds its profile locked
  attaches to the live window instead of retrying. Firefox is launch-only (Playwright owns the
  process), so it cannot be re-attached.
- **Taking control back**: the `browser` tool has `windows` (every Sofia window of this data
  dir with its conversation, engine, pid/port and idle/busy state) and `attach`
  (`latest` by default, `session:<id>` or `port:<n>`). A window may be claimed by the same
  conversation, by any conversation when the owning one was deleted, and by another
  conversation only when no tool call is running and none ran for 30 s; otherwise the call is
  refused naming the owner. A claim moves the window (tabs, console log and emulated viewport
  included) to the claiming conversation and publishes `browser.updated` for both. Several
  server processes sharing a `SOFIA_HOME` see each other's windows and follow the same rule.
- **Uploads**: `upload` (`ref` + `files`, at most 10 files of 25 MB each) fills a
  `<input type=file>` directly, intercepts the native picker when the ref is a button, and
  falls back to a synthetic `drop` for drop-zone uploaders. Paths are resolved against the
  workspace; a file outside it asks for approval even in `workspace` mode.
- **Headless**: `SOFIA_BROWSER_HEADLESS=1`, or no display at all (Docker/CI, Linux without
  `DISPLAY`/`WAYLAND_DISPLAY`), starts the same installed browser with `--headless=new`; the
  agent still works through snapshots and screenshots. With no engine installed, the headless
  path falls back to Playwright's bundled Chromium (downloaded once).
- **Lifetime**: the window stays open until the agent's `close` action, the user closes it
  (the next request reports `open: false`), or the conversation is deleted. There is no idle
  timer — the user may be browsing in it.

Only `http(s)` pages (and `about:blank`) can be opened; bare hosts get a scheme
and plain text becomes a web search.

## Workspace files, VCS, attachments

| Method | Path | Body | Response |
| --- | --- | --- | --- |
| `GET` | `/api/vcs?directory=` | – | `{ isRepo, branch, branches: string[] }` |
| `GET` | `/api/vcs/diff?directory=` | – | `FileDiffDto[]` (working tree vs `HEAD`, untracked included, gitignored paths excluded) |
| `GET` | `/api/worktrees?directory=` | – | `{ root, worktrees: { directory, branch, isMain }[] }` |
| `POST` | `/api/worktrees` | `{ directory, name }` | `{ directory, branch, isMain }` |
| `DELETE` | `/api/worktrees` | `{ directory, worktree, force? }` | `204` |
| `POST` | `/api/attachments` | multipart `file` | `AttachmentDto` |
| `GET` | `/api/attachments/{id}` | – | file bytes |
| `POST` | `/api/open` | `{ path, app: 'folder' \| 'vscode' \| 'terminal' }` | `204` (loopback only; `terminal` opens the OS-native terminal — Windows Terminal/PowerShell, Terminal.app, or the first Linux emulator found — in the folder) |

```ts
interface FileDiffDto {
  file: string            // path relative to the workspace
  patch: string           // unified diff
  additions: number
  deletions: number
  status: 'added' | 'deleted' | 'modified'
}
```

## Presentations (`show_user`)

The `show_user` tool (`ToolKind.Interactive`, no approval card; available to the
builtin `build` and `plan` agents) presents images, videos, audio, HTML pages,
text/Markdown documents and web pages to the user in a Lightroom-style popup
inside the chat window. A successful call stores its items on
`ToolCallDto.shown` (persisted with the message, so the reopen buttons work
after a reload or restart), and the web UI opens the popup automatically for a
live call in the active conversation. The tool returns only a short
confirmation to the model — never the content.

Arguments (give one of `path`/`url`/`html`, or up to 12 items in `items`):
`path` (local image, video, audio, HTML, `.txt` text or `.md`/`.markdown`
document; relative to the working directory or absolute), `url` (absolute
http(s) URL), `html` (inline HTML document), and optional `title` / `caption`
per item. `.txt` items (`kind: 'text'`) and Markdown items (`kind: 'markdown'`)
are fetched as UTF-8 text and shown in a scrollable reading pane; Markdown has
a Rendered / Source toggle in the popup (rendered by default with GFM, escaped
raw HTML, filtered links and KaTeX math).

| Method | Path | Response |
| --- | --- | --- |
| `GET` | `/api/show/{id}/content` | Local image/video/audio/HTML/text/Markdown file (range-enabled; `?download=1` sets an attachment disposition) |
| `GET` | `/api/show/{id}/asset/{path}` | HTML entry page or a relative asset, confined to the page's root folder (the workspace root when the page is inside it, else the page's own folder; traversal is rejected with 404) |

Notes:
- Metadata lives in `~/.sofia/show/<id>.json` (and inline HTML in `<id>.html`);
  there is no SQLite table.
- HTML and SVG responses carry `Content-Security-Policy: sandbox allow-scripts
  allow-forms allow-modals allow-popups allow-downloads allow-presentation` and
  the popup iframe uses the same sandbox **without** `allow-same-origin`, so a
  shown page can never read the harness UI, storage or loopback API.
- Remote clients pass the pairing token through `serverUrl()`; the HTML entry
  URL carries it, but relative assets loaded by the iframe cannot send it, so
  multi-file HTML with relative assets is only fully functional on loopback.
- External pages that refuse embedding (`X-Frame-Options` / CSP) can always be
  opened in a new tab from the popup.

## Server config

| Method | Path | Body | Response |
| --- | --- | --- | --- |
| `GET` | `/api/config` | – | `ConfigDto` |
| `PATCH` | `/api/config` | partial `ConfigDto` | `ConfigDto` |

```ts
interface ConfigDto {
  defaultModel: string          // '' = first connected model
  imageFallbackModel: string    // vision model that describes images for chats whose model cannot see them; '' = disabled
  shell: string                 // '' = pwsh/powershell on Windows, bash elsewhere
  autoCompact: boolean
  compactThreshold: number      // fraction of the context window, e.g. 0.8
  pruneToolResults: boolean     // replace large old tool results with a one-line placeholder in model history
  pruneThreshold: number        // context fraction that triggers pruning (clamped to [0.2, compactThreshold - 0.05])
  pruneKeepSteps: number        // assistant steps whose tool results stay intact (1–50)
  pruneMinChars: number         // results shorter than this are never pruned (200–100000)
  loopGuard: boolean            // stop a run that repeats itself and ask the user whether to continue (default true)
  loopToolRepeats: number       // identical tool steps without a file change before the loop card appears (2–10, default 3)
  loopReasoningRepeats: number  // repetitions of one line/sentence inside a streamed reply before the stream is cut (3–50, default 8)
  discovery: boolean            // probe local runtimes
  maxToolOutput: number         // bytes kept per tool result
  keepScreenAwake: boolean      // hold the display awake while any agent run is active (server machine)
  knowledge: boolean            // distil knowledge notes after each finished conversation
  searchProvider: 'duckduckgo' | 'searxng'  // backend of the web_search tool
  searxngUrl: string            // SearXNG instance base URL ('' when unused)
  sandbox: boolean              // run shell/process commands in an OS sandbox by default
  sandboxNetwork: boolean       // allow network access inside the sandbox
  applyPatch: 'auto' | 'always' | 'never'  // exposure of the apply_patch tool (default 'auto')
  readBeforeEdit: boolean       // require a fresh read before edit/apply_patch/write-over-existing (default true)
  defaultBrowser: string        // browser the `browser` tool opens: 'auto' (first installed Chromium-family) or an engine id (default 'auto')
  godotPath: string             // Godot executable used by the `godot`/`godot_editor` tools; '' = auto-discover (GODOT_PATH, PATH, usual install folders)
  godotBridgePort: number       // loopback port of the Godot editor bridge (0–65535, default 6515; 0 = pick a free port at startup)
  sandboxStatus: { available: boolean; backend: string; reason?: string }  // read-only
  lsp: {                        // language servers (see "Language servers (LSP)")
    enabled: boolean            // global switch for all LSP features
    autoDiagnostics: boolean    // append fresh LSP errors to edit/write results
    servers: Record<string, { enabled: boolean; command?: string | null }>  // per-server overrides ('' or missing command = built-in)
  }
  ide: {                        // editor bridge (see "Editor bridge")
    enabled: boolean            // global switch: off = no reports, no chips, the tools answer "disabled"
    maxSelectionChars: number   // selected code sent per file/selection (200–200000, default 20000); longer selections are truncated
  }
  dataDir: string               // read-only
  configPath: string            // read-only
}
```

## File editing: apply_patch and read-before-edit

The agent's file-writing tools are `write`, `edit` and `apply_patch`. All three go through the same
permission gating (`ToolKind.Write`) and capture their files in the change tracker, so every change is
revertible from the session diff.

### `apply_patch` tool

Applies an OpenAI Codex-style patch to one or more files at once (argument: `input`, aliases `patch` /
`patchText`):

```
*** Begin Patch
*** Add File: b.ts
+line one
+line two
*** Update File: a.ts
*** Move to: a2.ts
@@ context line
-old line
+new line
*** Delete File: c.txt
*** End Patch
```

- **Atomic**: every hunk is validated and the new content computed in memory first; if any hunk fails, no file
  on disk is touched and the result lists all errors (with patch line numbers).
- **Tolerant matching** (like Codex): context is matched per line through four passes — exact, right-trimmed,
  trimmed, Unicode-punctuation normalised (dashes, curly quotes, NBSP) — starting after the previous chunk.
  `*** End of File` anchors the chunk at the end of the file. CRLF and a missing final newline are preserved.
- **Result**: `Applied patch: N files (+a -d)` followed by a unified diff per file (the same shape as `edit`,
  which is what the UI's diff card renders).

Exposure is controlled by `ConfigDto.applyPatch`: `auto` (default) offers it only for OpenAI-family models —
provider type `openai-responses`, an openai-flavoured provider, or a model id containing `gpt-` / `codex` /
an o-series name (this catches OpenRouter-style `openai/gpt-*` ids on proxy providers); `always` offers it for
every model; `never` hides it. Changing the tool set re-freezes the session's system prompt, as with any model
switch.

### Read-before-edit policy

When `ConfigDto.readBeforeEdit` is true (default), `edit`, `apply_patch` (Update/Delete/Move) and `write` over an
existing file fail unless the file was read through the `read` tool in this conversation **and** it has not
changed on disk since:

- Not read: `You must 'read' <rel> in this conversation before editing it.`
- Changed: `<rel> changed on disk since you last read it (modified <time>). Read it again before editing.`
- Unreadable: `` `<rel>` could not be read to verify it has not changed since you last read it (<reason>). Try again, or read it again before editing. ``

Rules: reads are tracked per session and persisted across server restarts (`file_reads` collection, removed when
the session is deleted); a subagent tracks its own reads; partial reads (offset/limit) count; the tools' own
writes refresh the tracked state, so consecutive edits work without re-reading; new files are exempt. Change
detection compares length + mtime first and falls back to SHA-256, so a touch-only rewrite is not reported as a
change. The hashes cover the file's bytes: reads store the SHA-256 of the raw bytes (a UTF-8 BOM included) and
writes record the hash of the content they wrote without re-opening the file, so a transient lock cannot leave a
stale record; an unreadable file yields the distinct "could not be read" message above. When the toggle is off
everything passes, but reads keep being recorded so turning it back on works immediately.

## Fallback vision model (`imageFallbackModel`)

When a conversation runs on a model that cannot see images (a text-only model, or one whose provider refused image
input at runtime), the model configured in `ConfigDto.imageFallbackModel` describes each image instead and its
description reaches the conversation in place of the pixels. The setting is global (Settings → Server); `''` disables
the feature and leaves the previous behavior intact ("the current model cannot see images").

- A non-empty value must resolve to an available model that could see images, or `PATCH /api/config` returns 400.
- Each image is analysed once with a faithful-description prompt (verbatim text/OCR, layout, exact values); the result
  is stored on the attachment (`Analysis`) and reused by every later step, so it is never re-billed. Changing the
  configured fallback re-analyses on next use.
- The description is injected inside an `<image_description name=… path=…>` block labelled as untrusted visual content;
  audio/video attachments and vision-capable chat models are untouched (pixels go through as before).
- If a provider rejects image input despite claiming vision, the step is retried in blind mode: same model, no pixels,
  descriptions from the fallback. Detection is wording-based ("not supported" / "cannot accept" near "image" / "vision"
  / "multimodal") and accepts either an HTTP 400/415/422 or a status-less in-stream error — llama.cpp-family runtimes
  (Unsloth Studio, Ollama, LM Studio) report this inside a 200 SSE stream. A missing or broken fallback never fails a
  run — it only removes the descriptions. The blind flag is per run: a model reloaded with vision support is retried
  with pixels on the next run.

## Session origin

`SessionDto` / `ConversationSummaryDto` now include an optional `origin` field (`'ui'` default, `'acp'` for editor-created sessions).

## Session-scoped MCP (ACP)

- `POST /api/sessions/{id}/mcp` — register an ephemeral MCP server for one session.
- `DELETE /api/sessions/{id}/mcp` — remove all ephemeral MCP servers for the session.

## Editor bridge

Live editor state from the machine that runs the harness: which files the user has open in their editor, which one is
active and what they have selected. The reference client is the VS Code extension in `ide/vscode`; the protocol is
editor-agnostic (`kind` + `editorName` only), so other editors can report the same shape.

| Method | Path | Body | Response |
| --- | --- | --- | --- |
| `POST` | `/api/ide/state` | `IdeStateReport` | `204` (409 when the bridge is disabled) |
| `DELETE` | `/api/ide/state/{editorId}` | – | `204` (removes the window) |
| `GET` | `/api/ide/state?path=` | – | `IdeStateView` (404 when `path` is not a folder workspace) |
| `GET` | `/api/ide/commands?editorId=` | – | `IdeCommand` or `204` after ~25 s (long-poll) |
| `POST` | `/api/ide/open` | `{ path, line?, editorId?, workspacePath? }` | `{ delivered, path, line }` (400 outside every workspace) |

```ts
interface IdeStateReport {          // what an editor pushes, one report per window
  editorId: string                  // stable per window; DELETE removes it
  editorName: string                // 'VS Code'
  kind: string                      // 'vscode'
  workspaceFolders: string[]        // absolute; files outside them are dropped
  activeFile?: string
  files: IdeFileState[]
}

interface IdeFileState {
  path: string                      // absolute
  relPath?: string                  // server-computed, relative to the folder
  languageId?: string
  active?: boolean                  // the file the user is looking at
  dirty?: boolean                   // unsaved buffer: line numbers may not match the disk
  lines?: number
  cursorLine?: number               // 1-based caret line when nothing is selected
  selections: IdeSelection[]
}

interface IdeSelection {
  startLine: number                 // 1-based, inclusive
  endLine: number
  startColumn?: number
  endColumn?: number
  text?: string                     // capped to 2000 chars in views/events; the store keeps the full text
  chars?: number                    // full length before that cap
  truncated?: boolean
}

interface IdeStateView { editors: IdeEditorView[] }   // IdeEditorView = the report + updatedAt
interface IdeUpdateDto { editorId: string; editor?: IdeEditorView }   // `ide.updated`; editor absent = gone
interface IdeCommand { kind: 'open'; path: string; line?: number; requestId: string }
```

Semantics:

- **Memory only.** Nothing is persisted; a restarted server simply waits for the next report (clients heartbeat every
  20 s). A window silent for 90 s is dropped and an `ide.updated` with `editor: null` is published.
- **Scoped by folder.** The composer only shows the files of the open conversation's workspace folder, and a prompt can
  only reference files inside it. An editor reporting several folders has its files matched per folder.
- **Disabled** (`ConfigDto.ide.enabled = false`): `POST` answers 409, `GET /api/ide/state` answers an empty view, the
  long-poll answers 204 and both tools report that the bridge is off.
- **No disk reads.** The server never opens a file because of the bridge: every character of code comes from the client.

### Editor selections on a prompt

`POST /api/sessions/{id}/prompt` accepts `editorContext`, the items the user left switched on in the composer:

```ts
interface EditorContextInput {
  path: string                      // must be inside the session's workspace folder (400 otherwise)
  startLine?: number                // 1-based; defaults to 1
  endLine?: number                  // defaults to startLine
  text?: string                     // omit it: the server fills the code from the live editor state
  languageId?: string
  dirty?: boolean
  editorId?: string                 // which window to read the selection from
  editorName?: string
}
```

The server resolves each item against the live state (so the code matches what the user is looking at, unsaved buffers
included), caps it at `ConfigDto.ide.maxSelectionChars`, stores the result on the message as `MessageDto.editorContext`
(`path`, `relPath`, `languageId`, `startLine`, `endLine`, `text`, `dirty`, `editorName`, `truncated`) and appends an
`<editor_context>` block to what the model sees. `MessageDto.text` stays exactly what the user typed, so the transcript
shows the prose plus compact chips.

### Tools

| Tool | Kind | What it does |
| --- | --- | --- |
| `ide_state` | read | Lists the files open in the workspace's editor (active first), each with its selections and selected code. Answers a friendly "no editor is reporting" message when nothing is connected. |
| `ide_open` | read | Focuses a file at a line in the connected editor (folder workspaces only; refused outside the workspace). |

Both are unavailable in chat (non-folder) workspaces and when the bridge is disabled.

