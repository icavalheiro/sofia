import * as vscode from 'vscode'

// Sofia editor bridge: reports the files this window has open, the active one and the current selections to a local
// Sofia harness (protocol v1, see docs/server_api.md → "Editor bridge"), then long-polls for commands such as "open
// this file at that line". Nothing is sent while `sofia.enabled` is off, and the text always comes from the editor
// buffer, so unsaved changes travel too.

/** Upper bound per selection; the server also caps what it forwards to the model. */
const MaxSelectionChars = 200_000

/** Idle time between state reports, so a restarted server picks the window up again. */
const HeartbeatMs = 20_000

/** The server holds the long-poll ~25 s; the client gives up a little later. */
const PollTimeoutMs = 30_000

const RetryDelayMs = 5_000

interface SelectionState
{
  startLine: number
  endLine: number
  startColumn?: number
  endColumn?: number
  text?: string
}

interface FileState
{
  path: string
  languageId?: string
  active?: boolean
  dirty?: boolean
  lines?: number
  cursorLine?: number
  selections: SelectionState[]
}

interface StateReport
{
  editorId: string
  editorName: string
  kind: string
  workspaceFolders: string[]
  activeFile?: string
  files: FileState[]
}

interface Command
{
  kind: string
  path: string
  line?: number
  requestId?: string
}

let output: vscode.OutputChannel
let debounce: NodeJS.Timeout | undefined
let heartbeat: NodeJS.Timeout | undefined
let polling = false
let lastReport: { at: number; files: number; ok: boolean } | undefined
let bridgeDisabledLogged = false

/** One id per window: the same editor keeps it, and DELETE /api/ide/state/{id} removes it. */
const editorId = `vscode-${vscode.env.sessionId}`

export function activate(context: vscode.ExtensionContext): void
{
  output = vscode.window.createOutputChannel( 'Sofia' )
  context.subscriptions.push( output )

  context.subscriptions.push( vscode.commands.registerCommand( 'sofia.bridge.status', showStatus ) )
  context.subscriptions.push( vscode.commands.registerCommand( 'sofia.bridge.reconnect', () => {
    log( 'Reconnecting…' )
    restart()
    void vscode.window.showInformationMessage( 'Sofia: editor bridge reconnecting.' )
  } ) )

  for ( const listener of [
    vscode.window.onDidChangeTextEditorSelection,
    vscode.window.onDidChangeVisibleTextEditors,
    vscode.window.onDidChangeActiveTextEditor,
    vscode.window.tabGroups.onDidChangeTabs,
    vscode.window.tabGroups.onDidChangeTabGroups,
    vscode.workspace.onDidChangeWorkspaceFolders,
    vscode.workspace.onDidChangeTextDocument,
  ] )
  {
    context.subscriptions.push( listener( () => schedule( ) ) )
  }
  context.subscriptions.push( vscode.workspace.onDidChangeConfiguration( ( e ) => {
    if ( !e.affectsConfiguration( 'sofia' ) ) return
    log( 'Settings changed; restarting the bridge.' )
    restart()
  } ) )

  restart()
}

export function deactivate(): void
{
  stopTimers()
  stopPoll()
  // Best effort: the server would drop the window after 90 s anyway.
  void request( 'DELETE', `/api/ide/state/${ encodeURIComponent( editorId ) }` ).catch( () => undefined )
}

function restart(): void
{
  stopTimers()
  stopPoll()
  bridgeDisabledLogged = false
  if ( !enabled() )
  {
    log( 'Disabled: nothing is reported to Sofia.' )
    return
  }
  schedule( true )
  heartbeat = setInterval( () => void push(), HeartbeatMs )
  void poll()
}

function stopTimers(): void
{
  if ( debounce ) clearTimeout( debounce )
  debounce = undefined
  if ( heartbeat ) clearInterval( heartbeat )
  heartbeat = undefined
}

// --- settings ------------------------------------------------------------------

function config(): vscode.WorkspaceConfiguration
{
  return vscode.workspace.getConfiguration( 'sofia' )
}

function enabled(): boolean
{
  return config().get<boolean>( 'enabled', true )
}

function serverUrl(): string
{
  return config().get<string>( 'serverUrl', 'http://127.0.0.1:5199' ).trim().replace( /\/+$/, '' )
}

function headers(): Record<string, string>
{
  const headers: Record<string, string> = { 'content-type': 'application/json' }
  const token = config().get<string>( 'token', '' ).trim()
  if ( token ) headers.authorization = `Bearer ${ token }`
  return headers
}

// --- reporting -----------------------------------------------------------------

function schedule( immediate = false ): void
{
  if ( !enabled() ) return
  if ( debounce ) clearTimeout( debounce )
  const wait = immediate ? 0 : Math.max( 50, config().get<number>( 'debounceMs', 250 ) )
  debounce = setTimeout( () => void push(), wait )
}

/** Builds the report of this window and posts it. Every failure is logged, never thrown. */
async function push(): Promise<void>
{
  if ( !enabled() ) return
  try
  {
    const report = collect()
    const response = await request( 'POST', '/api/ide/state', report )
    if ( response.status === 409 )
    {
      // The harness owner switched the bridge off in Settings; stop reporting until something changes.
      if ( !bridgeDisabledLogged ) log( 'The editor bridge is disabled in Sofia Settings; not reporting.' )
      bridgeDisabledLogged = true
      lastReport = { at: Date.now(), files: report.files.length, ok: false }
      return
    }
    if ( !response.ok ) throw new Error( `${ response.status } ${ response.statusText }` )
    bridgeDisabledLogged = false
    lastReport = { at: Date.now(), files: report.files.length, ok: true }
  } catch ( error )
  {
    log( `Report failed: ${ message( error ) }. Is Sofia running at ${ serverUrl() }?` )
    lastReport = { at: Date.now(), files: 0, ok: false }
  }
}

function collect(): StateReport
{
  const folders = vscode.workspace.workspaceFolders ?? []
  const roots = folders.filter( ( f ) => f.uri.scheme === 'file' ).map( ( f ) => f.uri.fsPath )
  const files = new Map<string, FileState>()
  const active = vscode.window.activeTextEditor

  // Visible editors carry the live selections and the buffer text (dirty or not).
  for ( const editor of vscode.window.visibleTextEditors )
  {
    const document = editor.document
    if ( document.uri.scheme !== 'file' ) continue
    const path = document.uri.fsPath
    const selections = editor.selections
      .filter( ( s ) => !s.isEmpty || true )
      .slice( 0, 8 )
      .map( ( s ) => selectionState( document, s ) )
    files.set( path, {
      path,
      languageId: document.languageId,
      active: active?.document.uri.fsPath === path,
      dirty: document.isDirty,
      lines: document.lineCount,
      cursorLine: editor.selection.active.line + 1,
      selections,
    } )
  }

  // Every other open tab is listed with its path (and whether it has unsaved changes).
  for ( const group of vscode.window.tabGroups.all )
  {
    for ( const tab of group.tabs )
    {
      const input = tab.input
      const uri = input instanceof vscode.TabInputText ? input.uri
        : input instanceof vscode.TabInputTextDiff ? input.original
          : undefined
      if ( !uri || uri.scheme !== 'file' ) continue
      const path = uri.fsPath
      if ( files.has( path ) ) continue
      files.set( path, { path, dirty: tab.isDirty, selections: [] } )
    }
  }

  return {
    editorId,
    editorName: 'VS Code',
    kind: 'vscode',
    workspaceFolders: roots,
    activeFile: active && active.document.uri.scheme === 'file' ? active.document.uri.fsPath : undefined,
    files: [ ...files.values() ],
  }
}

/** One selection, capped: the text comes from the buffer, so unsaved changes are what the agent sees. */
function selectionState( document: vscode.TextDocument, selection: vscode.Selection ): SelectionState
{
  const text = selection.isEmpty ? '' : document.getText( selection ).slice( 0, MaxSelectionChars )
  return {
    startLine: selection.start.line + 1,
    endLine: selection.end.line + 1,
    startColumn: selection.start.character + 1,
    endColumn: selection.end.character + 1,
    text,
  }
}

// --- commands from Sofia --------------------------------------------------------

async function poll(): Promise<void>
{
  if ( polling || !enabled() ) return
  polling = true
  try
  {
    while ( enabled() )
    {
      try
      {
        const response = await request(
          'GET',
          `/api/ide/commands?editorId=${ encodeURIComponent( editorId ) }`,
          undefined,
          PollTimeoutMs,
        )
        if ( response.status === 204 ) continue
        if ( !response.ok ) throw new Error( `${ response.status } ${ response.statusText }` )
        const command = ( await response.json() ) as Command
        await run( command )
      } catch ( error )
      {
        // Offline (Sofia not running) or aborted: wait and try again, without spamming the log every 25 s.
        if ( !polling || !enabled() ) return
        log( `Command poll failed: ${ message( error ) }` )
        await delay( RetryDelayMs )
      }
    }
  } finally
  {
    polling = false
  }
}

function stopPoll(): void
{
  polling = false
}

async function run( command: Command ): Promise<void>
{
  if ( command.kind !== 'open' ) return
  try
  {
    const uri = vscode.Uri.file( command.path )
    const document = await vscode.workspace.openTextDocument( uri )
    const line = Math.max( 0, Math.min( document.lineCount - 1, ( command.line ?? 1 ) - 1 ) )
    const position = new vscode.Position( line, 0 )
    await vscode.window.showTextDocument( document, {
      preview: false,
      selection: new vscode.Range( position, position ),
    } )
    log( `Opened ${ command.path }:${ command.line ?? 1 }` )
    schedule()
  } catch ( error )
  {
    log( `Could not open ${ command.path }: ${ message( error ) }` )
  }
}

// --- plumbing ------------------------------------------------------------------

async function request(
  method: string,
  path: string,
  body?: unknown,
  timeoutMs = 10_000,
): Promise<Response>
{
  // `AbortSignal.timeout` exists in the Node runtime VS Code ships; the poll uses a longer window than a POST.
  return await fetch( `${ serverUrl() }${ path }`, {
    method,
    headers: headers(),
    body: body === undefined ? undefined : JSON.stringify( body ),
    signal: AbortSignal.timeout( timeoutMs ),
  } )
}

function delay( ms: number ): Promise<void>
{
  return new Promise( ( resolve ) => setTimeout( resolve, ms ) )
}

function message( error: unknown ): string
{
  return error instanceof Error ? error.message : String( error )
}

function log( line: string ): void
{
  output?.appendLine( `[${ new Date().toLocaleTimeString() }] ${ line }` )
}

function showStatus(): void
{
  const lines = [
    `Server: ${ serverUrl() }`,
    `Enabled: ${ enabled() ? 'yes' : 'no' }`,
    `Window id: ${ editorId }`,
    `Workspace folders: ${ ( vscode.workspace.workspaceFolders ?? [] ).map( ( f ) => f.uri.fsPath ).join( ', ' ) || '(none)' }`,
    lastReport
      ? `Last report: ${ new Date( lastReport.at ).toLocaleTimeString() } · ${ lastReport.files } file(s) · ${ lastReport.ok ? 'ok' : 'failed' }`
      : 'Last report: nothing sent yet',
  ]
  log( lines.join( '\n' ) )
  output.show( true )
}
