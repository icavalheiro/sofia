<script setup lang="ts">
import { computed, nextTick, reactive, ref, watch } from 'vue'

import logoUrl from '@/assets/logo_31.png'
import MarkdownText from '@/components/MarkdownText.vue'
import SofiaIcon from '@/components/SofiaIcon.vue'
import { useHarness } from '@/composables/useHarness'
import { useQuestionDrafts } from '@/composables/useQuestionDrafts'
import { useShowViewer } from '@/composables/useShowViewer'
import { useI18n } from '@/i18n'
import { api, serverUrl } from '@/services/sofia'
import { cacheDiagnosisTemplate } from '@/services/cacheHealth'
import { parseUnifiedPatch } from '@/services/diff'
import type {
  Attachment,
  AttachmentKind,
  CacheBreakInfo,
  DiffLine,
  EditorContextDto,
  KnowledgeEntryDto,
  Message,
  ShowItem,
  ToolCall,
} from '@/types'

const props = defineProps<{
  message: Message
  streaming?: boolean
  pending?: 'steer' | 'queue'
  /** Set when this step's prompt was almost fully re-billed (see `services/cacheHealth`). */
  cacheBreak?: CacheBreakInfo | null
}>()
const { t } = useI18n()
const { resolvePermissionRequest, answerFormQuestion, confirmFormQuestions, revertMessage, branchMessage, retryMessage, openConversation, removeQueuedMessage, openEditorFile } =
  useHarness()
const { openShow } = useShowViewer()

/** Hover text of an editor-context chip: the file, its language and the code the model saw. */
function editorContextTitle(e: EditorContextDto): string {
  const parts = [e.path, e.languageId ?? 'text']
  if (e.dirty) parts.push(t('composer.editorDirty'))
  if (e.truncated) parts.push(t('chat.editorTruncated'))
  if (e.text) parts.push(e.text.length > 600 ? `${e.text.slice(0, 600)}…` : e.text)
  return parts.join(' · ')
}

/** Opens the file at the range the message carried (no editor connected is not an error worth reporting here). */
function revealEditorContext(e: EditorContextDto): void {
  void openEditorFile(e.path, e.startLine, undefined)
}

// Reasoning is "live" while this message is still streaming and the model has
// not yet moved on to its answer or a tool call.
const reasoningActive = computed(
  () => !!props.streaming && !props.message.text && !props.message.toolCalls?.length,
)

// Finished reasoning starts collapsed; live reasoning starts open and folds
// itself once the agent stops reasoning. The user can toggle at any time.
const reasoningCollapsed = ref(!reasoningActive.value)

watch(reasoningActive, (active, wasActive) => {
  if (wasActive && !active) reasoningCollapsed.value = true
})

function toggleReasoning(): void {
  reasoningCollapsed.value = !reasoningCollapsed.value
}

// Tool cards are expanded by default; only the ids the user folded are tracked.
const collapsedTools = reactive(new Set<string>())

// Tools that render their own card in the message (the question prompt, or the
// show_user presentation card) fold their call away by default, so the card —
// not the raw arguments — reads first.
const SELF_CARD_TOOLS = new Set(['question', 'show_user'])

function toggleTool(id: string): void {
  if (!collapsedTools.delete(id)) collapsedTools.add(id)
}

// A tool call's raw input and output stay folded until the user opens them.
const openInputs = reactive(new Set<string>())
const openOutputs = reactive(new Set<string>())

function toggleInput(id: string): void {
  if (!openInputs.delete(id)) openInputs.add(id)
}

function toggleOutput(id: string): void {
  if (!openOutputs.delete(id)) openOutputs.add(id)
}

/** Effective open state: `collapsedTools` holds user toggles, which flip the default. */
function toolOpen(tc: ToolCall): boolean {
  const flipped = collapsedTools.has(tc.id)
  return SELF_CARD_TOOLS.has(tc.name) ? flipped : !flipped
}

/** Preview source: the local object URL, else the server attachment URL. */
function previewSrc(a: Attachment): string {
  return a.previewUrl ?? (a.url ? serverUrl(a.url) : '')
}

// Image attachments with a preview render as a thumbnail gallery; everything
// else stays a compact file chip.
const imageAtts = computed(() =>
  (props.message.attachments ?? []).filter((a) => a.kind === 'image' && previewSrc(a)),
)
const otherAtts = computed(() =>
  (props.message.attachments ?? []).filter((a) => !(a.kind === 'image' && previewSrc(a))),
)

const ICON_FOR_KIND: Record<AttachmentKind, string> = {
  image: 'image',
  video: 'video',
  audio: 'music',
  file: 'file',
}

function toolIcon(name: string): string {
  if (name === 'show_user') return 'image'
  if (name.startsWith('read') || name.startsWith('write') || name.includes('file')) return 'file'
  if (name.includes('command') || name.includes('run') || name.includes('shell')) return 'terminal'
  if (name.includes('search') || name.includes('fetch') || name === 'browser') return 'globe'
  if (name.includes('edit') || name === 'apply_patch') return 'code'
  return 'box'
}

function showKindIcon(kind: ShowItem['kind']): string {
  switch (kind) {
    case 'image': return 'image'
    case 'video': return 'video'
    case 'audio': return 'music'
    case 'html': return 'code'
    case 'text': return 'file'
    case 'markdown': return 'book'
    default: return 'globe'
  }
}

/** Reopens the popup on one item of a show_user call's gallery. */
function openShown(tc: ToolCall, index: number): void {
  if (tc.shown?.length) openShow(tc.shown, index)
}

// --- diff-coloured output for file-writing tools ------------------------------
// Successful edit/write/apply_patch results carry a unified diff in the output;
// render it with + green / − red (the same tokens as DiffViewer) instead of plain text.
const DIFF_TOOLS = new Set(['edit', 'write', 'apply_patch'])

function isDiffTool(tc: ToolCall): boolean {
  return tc.status === 'success' && DIFF_TOOLS.has(tc.name) && !!tc.output
}

// The template reads diffLines() more than once per call (v-if + v-for); cache the
// parse on the tool-call object (keyed by its output text) so streaming re-renders
// do not re-split the output and a growing stream invalidates the entry.
const diffCache = new WeakMap<ToolCall, { output: string; lines: DiffLine[] | null }>()

/** The unified-diff lines of a tool output, or null when it carries no diff. */
function diffLines(tc: ToolCall): DiffLine[] | null {
  if (!isDiffTool(tc)) return null
  const cached = diffCache.get(tc)
  if (cached && cached.output === tc.output) return cached.lines
  // The output starts with prose summary lines ("Edited x (+1 -2)."); keep only the
  // real hunk body — `---`/`+++`/`@@` headers plus the +/-/blank body lines that follow.
  const raw = (tc.output ?? '').replace(/\r/g, '').split('\n')
  const start = raw.findIndex((l) => l.startsWith('--- '))
  if (start < 0) {
    diffCache.set(tc, { output: tc.output!, lines: null })
    return null
  }
  const body = raw.slice(start).filter((l) => l === '' || l[0] === '+' || l[0] === '-' || l.startsWith('@@'))
  const value = parseUnifiedPatch(body.join('\n'))
  diffCache.set(tc, { output: tc.output!, lines: value.length > 0 ? value : null })
  return value.length > 0 ? value : null
}

function diffClass(line: DiffLine): string {
  return line.type === 'add' ? 'diffline--add' : line.type === 'del' ? 'diffline--del' : 'diffline--ctx'
}

// --- permission card -------------------------------------------------------
function resolvePermission(choice: string): void {
  void resolvePermissionRequest(props.message, choice)
}

function permAllowed(choice: string | undefined): boolean {
  if (!choice) return false
  return !choice.toLowerCase().startsWith('deny')
}

// --- single question card ---------------------------------------------------
// Optional "anything else you want to add?" note: sent with whichever answer the
// user submits; left empty it is simply skipped.
const singleExtra = ref('')
function answerQuestion(option: string | string[]): void {
  void answerFormQuestion(props.message, option, singleExtra.value)
}

// Multi-select single question: like the carousel it keeps the picks locally and
// only answers when the user confirms, so several options can be chosen.
const singlePicks = ref<string[]>([])
function singlePicked(option: string): boolean {
  return singlePicks.value.includes(option)
}
function pickSingle(option: string): void {
  const q = props.message.question
  if (!q || q.resolved) return
  if (!q.multi) {
    answerQuestion(option)
    singleExtra.value = ''
    return
  }
  singlePicks.value = singlePicked(option)
    ? singlePicks.value.filter((o) => o !== option)
    : [...singlePicks.value, option]
}
function submitSingle(): void {
  if (!singlePicks.value.length) return
  answerQuestion([...singlePicks.value])
  singlePicks.value = []
  singleExtra.value = ''
}

// Free-text answer: an extra option at the end of every question.
const singleFree = ref('')
function answerFree(): void {
  const text = singleFree.value.trim()
  if (!text) return
  if (props.message.question?.multi) {
    if (!singlePicked(text)) singlePicks.value = [...singlePicks.value, text]
    singleFree.value = ''
    return
  }
  answerQuestion(text)
  singleFree.value = ''
  singleExtra.value = ''
}
const freeText = reactive<Record<number, string>>({})
function submitFree(index: number): void {
  const text = (freeText[index] ?? '').trim()
  const q = questionSet.value?.questions[index]
  if (!text || !q) return
  freeText[index] = ''
  if (q.multi) {
    const current = picks.value[index] ?? []
    if (!current.includes(text)) picks.value[index] = [...current, text]
    return
  }
  picks.value[index] = [text]
  goTo(index + 1)
}

// --- multi-question form ----------------------------------------------------
// Pages walk each question, then an optional "anything else you want to add?"
// slide, then a review page; nothing is sent until the user confirms there.
// Picks live in a draft store (not on the message) because server updates
// replace the message object.
const { draftFor, clearDraft } = useQuestionDrafts()
const slide = ref(0)
const slideDir = ref<'fwd' | 'back'>('fwd')

const questionSet = computed(() => props.message.questionSet)
const questionCount = computed(() => questionSet.value?.questions.length ?? 0)
const extraNote = ref('')
const totalSlides = computed(() => questionCount.value + 2) // +1 extra note slide, +1 review page
const onExtra = computed(() => slide.value === questionCount.value)
const onReview = computed(() => slide.value >= questionCount.value + 1)
const picks = computed(() => (questionSet.value ? draftFor(questionSet.value.formId) : []))
const allAnswered = computed(
  () => questionCount.value > 0 && Array.from({ length: questionCount.value }, (_, i) => picks.value[i]?.length).every(Boolean),
)
// The extra note slide can be skipped empty; question slides need a pick first.
const nextDisabled = computed(() => onReview.value || (!onExtra.value && !picks.value[slide.value]?.length))

function goTo(index: number): void {
  const next = Math.max(0, Math.min(index, totalSlides.value - 1))
  if (next === slide.value) return
  slideDir.value = next > slide.value ? 'fwd' : 'back'
  slide.value = next
}

function isPicked(index: number, option: string): boolean {
  return !!picks.value[index]?.includes(option)
}

function pickOption(index: number, option: string): void {
  const q = questionSet.value?.questions[index]
  if (!q) return
  const current = picks.value[index] ?? []
  if (q.multi) {
    picks.value[index] = current.includes(option) ? current.filter((o) => o !== option) : [...current, option]
    return
  }
  picks.value[index] = [option]
  goTo(index + 1)
}

function confirmQuestions(): void {
  const qset = questionSet.value
  if (!qset || !allAnswered.value) return
  const formId = qset.formId
  void confirmFormQuestions(props.message, picks.value.map((p) => [...(p ?? [])]), extraNote.value).then(() => {
    if (props.message.questionSet?.confirmed) {
      clearDraft(formId)
      extraNote.value = ''
    }
  })
}

// --- per-message revert / retry ----------------------------------------------
// Revert: the server drops this message and everything after it, and restores
// the workspace files. Two-step confirm so a stray click can't rewrite the tree.
// Failed messages offer Retry instead; it rewinds the session too, so it asks
// for confirmation in a modal first.
const failed = computed(() => !!props.message.error)
// A transient provider failure Sofia is repeating: the card says which attempt is running and why, until one succeeds.
const providerRetryText = computed(() => {
  const notice = props.message.retry
  if ( !notice ) return ''
  const base = t( 'chat.providerRetrying', { attempt: notice.attempt, attempts: notice.attempts } )
  return notice.error ? `${base} — ${notice.error}` : base
})
const revertArmed = ref(false)
const reverting = ref(false)
const retrying = ref(false)
const retryConfirmOpen = ref(false)
const retryConfirmBtn = ref<HTMLButtonElement | null>(null)
const revertError = ref<string | null>(null)
const branching = ref(false)
const removingQueued = ref(false)

async function removeQueued(): Promise<void> {
  if (removingQueued.value) return
  removingQueued.value = true
  const err = await removeQueuedMessage(props.message.id)
  if (err) revertError.value = err
  removingQueued.value = false
}

async function branchOut(): Promise<void> {
  if (branching.value || props.message.local) return
  branching.value = true
  revertError.value = await branchMessage(props.message.id)
  branching.value = false
}

async function confirmRevert(): Promise<void> {
  if (reverting.value || props.message.local) return
  if (!revertArmed.value) {
    revertArmed.value = true
    window.setTimeout(() => {
      if (!reverting.value) revertArmed.value = false
    }, 2600)
    return
  }
  reverting.value = true
  revertError.value = await revertMessage(props.message.id)
  reverting.value = false
  revertArmed.value = false
}

function askRetry(): void {
  if (retrying.value) return
  retryConfirmOpen.value = true
  void nextTick(() => retryConfirmBtn.value?.focus())
}

async function retry(): Promise<void> {
  retryConfirmOpen.value = false
  if (retrying.value) return
  retrying.value = true
  revertError.value = await retryMessage(props.message.id)
  retrying.value = false
}

// --- knowledge card ---------------------------------------------------------
// Notes the harness learned from the conversation. The user can read them and
// delete any; the server then strikes the entry through a `message.updated`.
const knowledgeOpen = ref(false)
const contextOpen = ref(false)
/** Strip the leading bullet marker the server puts on each context note. */
function contextLine(note: string): string {
  return note.replace(/^\s*[-*]\s+/, '')
}
const knowledgeError = ref<string | null>(null)
const deletingNote = ref<string | null>(null)
const liveNotes = computed(() => (props.message.knowledge ?? []).filter((k) => !k.deleted).length)

const compactionOpen = ref(false)
const compactionBody = computed(() => {
  const c = props.message.compaction
  if (!c) return ''
  return c.status === 'failed' ? c.error ?? '' : c.result ?? ''
})
const canExpandCompaction = computed(() => compactionBody.value.length > 0)

const compactionText = computed(() => {
  const c = props.message.compaction
  if (!c) return ''
  const before = c.before.toLocaleString()
  switch (c.status) {
    case 'running': return t(c.auto ? 'chat.compact.runningAuto' : 'chat.compact.running', { before })
    case 'done': return t('chat.compact.done', { before, after: (c.after ?? 0).toLocaleString() })
    case 'failed': return t('chat.compact.failed', { before, error: c.error ?? '' })
    default: return t('chat.compact.skipped', { before })
  }
})

async function deleteNote(note: KnowledgeEntryDto): Promise<void> {
  if (deletingNote.value) return
  deletingNote.value = note.id
  knowledgeError.value = null
  try {
    await api('DELETE', `/api/knowledge/${encodeURIComponent(note.id)}`)
    note.deleted = true
  } catch {
    knowledgeError.value = t('knowledge.error')
  } finally {
    deletingNote.value = null
  }
}

// --- low prompt cache warning ----------------------------------------------
// The suspects come from `services/cacheHealth`; the copy button hands the user a
// ready-made prompt asking the model why this step re-billed its own prefix.
const diagnosisCopied = ref(false)
let diagnosisCopiedTimer: number | undefined

function diagnosisText(info: CacheBreakInfo): string {
  return cacheDiagnosisTemplate()
    .replace('{pct}', String(info.pct))
    .replace('{cached}', info.cached.toLocaleString())
    .replace('{input}', info.input.toLocaleString())
    .replace('{reasons}', info.reasons.map((key) => `- ${t(key)}`).join('\n'))
}

async function copyDiagnosis(info: CacheBreakInfo): Promise<void> {
  try {
    await navigator.clipboard.writeText(diagnosisText(info))
    diagnosisCopied.value = true
    if (diagnosisCopiedTimer !== undefined) window.clearTimeout(diagnosisCopiedTimer)
    diagnosisCopiedTimer = window.setTimeout(() => {
      diagnosisCopied.value = false
    }, 2000)
  } catch {
    diagnosisCopied.value = false
  }
}

// --- copy message source ---------------------------------------------------
const sourceCopied = ref(false)
let sourceCopiedTimer: number | undefined

async function copySource(): Promise<void> {
  const text = (props.message.text || props.message.reasoning || '').trim()
  if (!text) return
  try {
    await navigator.clipboard.writeText(text)
    sourceCopied.value = true
    if (sourceCopiedTimer !== undefined) window.clearTimeout(sourceCopiedTimer)
    sourceCopiedTimer = window.setTimeout(() => {
      sourceCopied.value = false
    }, 2000)
  } catch {
    sourceCopied.value = false
  }
}

// --- fullscreen image lightbox ----------------------------------------------
const lightbox = reactive<{ open: boolean; src: string; name: string }>({
  open: false,
  src: '',
  name: '',
})

function openLightbox(a: Attachment): void {
  const src = previewSrc(a)
  if (!src) return
  lightbox.src = src
  lightbox.name = a.name
  lightbox.open = true
}

function closeLightbox(): void {
  lightbox.open = false
}
</script>

<template>
  <div class="msg" :class="[`msg--${message.role}`, { 'msg--pending': pending }]">
    <!-- Only the assistant gets an avatar; user messages align without one. -->
    <div v-if="message.role === 'assistant' && !message.compaction" class="msg-avatar msg-avatar--ai">
      <img :src="logoUrl" alt="" />
    </div>

    <div class="msg-body">
      <!-- Compaction notice: a system line, not a chat bubble. -->
      <div v-if="message.compaction" class="compact-card" :class="`compact-notice--${message.compaction.status}`">
        <component
          :is="canExpandCompaction ? 'button' : 'div'"
          class="compact-notice"
          :class="`compact-notice--${message.compaction.status}`"
          role="status"
          :type="canExpandCompaction ? 'button' : undefined"
          :aria-expanded="canExpandCompaction ? compactionOpen : undefined"
          @click="canExpandCompaction && (compactionOpen = !compactionOpen)"
        >
          <SofiaIcon :name="message.compaction.status === 'failed' ? 'alert' : 'book'" :size="'0.85rem'" />
          <span class="compact-text">{{ compactionText }}</span>
          <SofiaIcon
            v-if="canExpandCompaction"
            :name="compactionOpen ? 'chevronUp' : 'chevronDown'"
            :size="'0.75rem'"
          />
        </component>
        <MarkdownText v-if="compactionOpen && canExpandCompaction" class="summary-text compact-result" :source="compactionBody" />
      </div>
      <template v-else>
      <div class="msg-meta">
        <span class="msg-author">{{ message.role === 'assistant' ? 'Sofia' : 'You' }}</span>
        <span v-if="message.model" class="msg-model">{{ message.model }}</span>
        <!-- Waiting for the model: steer lands after the running tool call, queued after the reply. -->
        <span v-if="pending" class="msg-time msg-pending-tag">
          <SofiaIcon name="clock" :size="'0.7rem'" />
          {{ pending === 'steer' ? t('chat.pendingSteer') : t('chat.pendingQueue') }}
        </span>
        <button
          v-if="pending"
          class="msg-revert msg-revert--remove-queued"
          type="button"
          title="Remove this queued message"
          :disabled="removingQueued"
          @click="removeQueued"
        >
          <SofiaIcon name="x" :size="'0.8rem'" />
          <span>{{ removingQueued ? 'Removing…' : 'Remove' }}</span>
        </button>
        <span v-else class="msg-time">{{ message.time }}</span>
      </div>

      <!-- Provider hiccup being retried: the step restarts, nothing has failed yet. -->
      <div v-if="message.retry" class="msg-retry" role="status" aria-live="polite">
        <SofiaIcon name="retry" :size="'0.95rem'" />
        <div class="msg-retry-text">{{ providerRetryText }}</div>
      </div>

      <!-- Connection / runtime error banner. -->
      <div v-if="message.error" class="msg-error">
        <SofiaIcon name="alert" :size="'0.95rem'" />
        <div class="msg-error-text">{{ message.error }}</div>
      </div>
      <div v-if="revertError" class="msg-error">
        <SofiaIcon name="alert" :size="'0.95rem'" />
        <div class="msg-error-text">{{ revertError }}</div>
      </div>

      <div v-if="message.reasoning" class="reasoning" :class="{ 'reasoning--collapsed': reasoningCollapsed }">
        <button
          class="reasoning-toggle"
          type="button"
          :aria-expanded="!reasoningCollapsed"
          @click="toggleReasoning"
        >
          <SofiaIcon name="zap" :size="'0.75rem'" />
          <span class="reasoning-label">{{ t('chat.reasoning') }} · {{ message.reasoningMode }}</span>
          <SofiaIcon class="reasoning-chevron" :name="reasoningCollapsed ? 'chevronDown' : 'chevronUp'" :size="'0.75rem'" />
        </button>
        <div class="collapsible" :class="{ 'collapsible--closed': reasoningCollapsed }">
          <div class="collapsible-inner">
            <p class="reasoning-text">{{ message.reasoning }}</p>
          </div>
        </div>
      </div>

      <!-- Message text comes before the tool cards: the model speaks, then acts. -->
      <template v-if="!message.knowledge?.length">
        <MarkdownText
          v-if="message.text && message.role === 'assistant'"
          class="msg-text msg-text--md"
          :source="message.text"
        />
        <p v-else-if="message.text" class="msg-text">{{ message.text }}</p>
      </template>

      <!-- Tool invocations (success + failure); each card folds to its header. -->
      <div v-if="message.toolCalls?.length" class="tool-list">
        <template v-for="tc in message.toolCalls" :key="tc.id">
          <!-- show_user presentation card: a persistent reopen button per shown item. -->
          <div v-if="tc.name === 'show_user' && tc.shown?.length" class="show-card">
            <div class="show-card-head">
              <SofiaIcon name="image" :size="'0.9rem'" />
              <span class="show-card-label">{{ t('show.cardTitle') }}</span>
              <span v-if="tc.shown.length > 1" class="show-card-count">{{ tc.shown.length }}</span>
            </div>
            <div class="show-card-list">
              <button
                v-for="(show, index) in tc.shown"
                :key="show.id"
                class="show-card-item"
                type="button"
                :title="show.title"
                @click="openShown(tc, index)"
              >
                <span class="show-card-thumb" :class="`show-card-thumb--${show.kind}`">
                  <img
                    v-if="show.kind === 'image'"
                    :src="serverUrl(show.url)"
                    alt=""
                    loading="lazy"
                    draggable="false"
                  />
                  <SofiaIcon v-else :name="showKindIcon(show.kind)" :size="'1rem'" />
                </span>
                <span class="show-card-text">
                  <span class="show-card-title sofia-truncate">{{ show.title }}</span>
                  <span class="show-card-sub sofia-truncate">{{ show.caption || show.name || show.kind }}</span>
                </span>
                <SofiaIcon class="show-card-go" name="chevronRight" :size="'0.8rem'" />
              </button>
            </div>
          </div>

          <div v-else class="tool" :class="`tool--${tc.status}`">
          <div
            class="tool-head"
            role="button"
            tabindex="0"
            :aria-expanded="toolOpen(tc)"
            @click="toggleTool(tc.id)"
            @keydown.enter.prevent="toggleTool(tc.id)"
            @keydown.space.prevent="toggleTool(tc.id)"
          >
            <SofiaIcon class="tool-icon" :name="toolIcon(tc.name)" :size="'0.9rem'" />
            <span class="tool-name sofia-mono">{{ tc.name }}</span>
            <span class="tool-status" :class="`tool-status--${tc.status}`">
              <SofiaIcon
                :name="tc.status === 'success' ? 'check' : tc.status === 'running' ? 'clock' : 'x'"
                :size="'0.7rem'"
              />
              {{ tc.status === 'success' ? t('tool.success') : tc.status === 'running' ? t('tool.running') : t('tool.fail') }}
            </span>
            <span class="tool-dur">{{ tc.duration }}</span>
            <SofiaIcon class="tool-chevron" :name="toolOpen(tc) ? 'chevronUp' : 'chevronDown'" :size="'0.75rem'" />
          </div>

          <div class="collapsible" :class="{ 'collapsible--closed': !toolOpen(tc) }">
            <div class="collapsible-inner">
              <div class="tool-summary">{{ tc.summary }}</div>

              <!-- Subagent run spawned by this call: open its own conversation. -->
              <div v-if="tc.childSessionId" class="tool-child-wrap">
                <button
                  class="tool-child"
                  type="button"
                  @click="openConversation(tc.childSessionId)"
                >
                  <SofiaIcon name="chat" :size="'0.75rem'" />
                  {{ t('tool.openSubagent') }}
                </button>
                <span v-if="tc.childModelId" class="tool-child-model">{{ tc.childModelId.split('/').pop() }}</span>
                <span class="tool-child-status" :class="tc.childBackground ? 'tool-child-status--bg' : 'tool-child-status--blocking'">
                  {{ tc.childBackground ? 'background' : 'blocking' }}
                </span>
              </div>

              <div v-if="tc.input" class="tool-block tool-block--input" :class="{ 'tool-block--folded': !openInputs.has(tc.id) }">
                <button
                  class="tool-block-label tool-block-toggle"
                  type="button"
                  :aria-expanded="openInputs.has(tc.id)"
                  @click="toggleInput(tc.id)"
                >
                  <span>{{ t('tool.input') }}</span>
                  <SofiaIcon :name="openInputs.has(tc.id) ? 'chevronUp' : 'chevronDown'" :size="'0.7rem'" />
                </button>
                <pre v-if="openInputs.has(tc.id)" class="sofia-mono">{{ tc.input }}</pre>
              </div>
              <!-- edit/write/apply_patch: the output carries a unified diff; show it colour-coded. -->
              <div v-if="tc.output && diffLines(tc)" class="tool-block tool-block--ok">
                <div class="diffcard">
                  <div
                    v-for="(line, i) in diffLines(tc)"
                    :key="i"
                    class="diffline"
                    :class="diffClass(line)"
                  >
                    <span class="diffline-sign">{{ line.type === 'add' ? '+' : line.type === 'del' ? '-' : ' ' }}</span>
                    <pre class="sofia-mono diffline-text">{{ line.text }}</pre>
                  </div>
                </div>
              </div>
              <div v-else-if="tc.output" class="tool-block tool-block--ok" :class="{ 'tool-block--folded': !openOutputs.has(tc.id) }">
                <button
                  class="tool-block-label tool-block-toggle"
                  type="button"
                  :aria-expanded="openOutputs.has(tc.id)"
                  @click="toggleOutput(tc.id)"
                >
                  <span>{{ t('tool.output') }}</span>
                  <SofiaIcon :name="openOutputs.has(tc.id) ? 'chevronUp' : 'chevronDown'" :size="'0.7rem'" />
                </button>
                <pre v-if="openOutputs.has(tc.id)" class="sofia-mono">{{ tc.output }}</pre>
              </div>
              <div v-if="tc.images?.length" class="img-gallery">
                <figure v-for="a in tc.images" :key="a.id" class="img-item">
                  <video v-if="a.kind === 'video'" class="img-thumb img-thumb--media" :src="previewSrc(a)" controls preload="metadata" />
                  <audio v-else-if="a.kind === 'audio'" class="img-audio" :src="previewSrc(a)" controls preload="none" />
                  <img
                    v-else
                    class="img-thumb"
                    :src="previewSrc(a)"
                    :alt="a.name"
                    role="button"
                    tabindex="0"
                    @click="openLightbox(a)"
                    @keydown.enter="openLightbox(a)"
                  />
                  <figcaption class="img-cap sofia-truncate">{{ a.name }} · {{ a.size }}</figcaption>
                </figure>
              </div>
              <div v-if="tc.error" class="tool-block tool-block--err">
                <div class="tool-block-label">{{ t('tool.error') }}</div>
                <pre class="sofia-mono">{{ tc.error }}</pre>
              </div>
            </div>
          </div>
          </div>
        </template>
      </div>

      <!-- Image attachments render as thumbnails (click to open fullscreen). -->
      <div v-if="imageAtts.length" class="img-gallery">
        <figure v-for="a in imageAtts" :key="a.id" class="img-item">
          <img
            class="img-thumb"
            :src="previewSrc(a)"
            :alt="a.name"
            role="button"
            tabindex="0"
            @click="openLightbox(a)"
            @keydown.enter="openLightbox(a)"
          />
          <figcaption class="img-cap sofia-truncate">{{ a.name }} · {{ a.size }}</figcaption>
        </figure>
      </div>

      <!-- Non-image attachments stay as compact chips. -->
      <div v-if="otherAtts.length" class="attachments">
        <component
          :is="a.url ? 'a' : 'div'"
          v-for="a in otherAtts"
          :key="a.id"
          class="attach-chip"
          :href="a.url ? serverUrl(a.url) : undefined"
          :download="a.url ? a.name : undefined"
        >
          <SofiaIcon :name="ICON_FOR_KIND[a.kind]" :size="'0.9rem'" />
          <span class="attach-name sofia-truncate">{{ a.name }}</span>
          <span class="attach-size">{{ a.size }}</span>
        </component>
      </div>

      <!-- Editor selections the user attached (click a chip to focus that place in the editor). -->
      <div v-if="message.editorContext?.length" class="msg-editor-chips">
        <button
          v-for="(e, i) in message.editorContext"
          :key="`${e.path}-${i}`"
          class="msg-editor-chip"
          type="button"
          :title="editorContextTitle(e)"
          @click="revealEditorContext(e)"
        >
          <SofiaIcon name="code" :size="'0.8rem'" />
          <span class="msg-editor-path sofia-truncate">{{ e.relPath }}</span>
          <span class="msg-editor-range">{{ e.startLine === e.endLine ? e.startLine : `${e.startLine}-${e.endLine}` }}</span>
          <span v-if="e.dirty" class="msg-editor-dirty" aria-hidden="true">•</span>
        </button>
      </div>

      <!-- Compaction summary: the earlier conversation, condensed. -->
      <div v-if="message.summary" class="summary-card">
        <div class="summary-head">
          <SofiaIcon name="book" :size="'0.85rem'" />
          <span>{{ t('chat.summary') }}</span>
        </div>
        <MarkdownText class="summary-text" :source="message.text" />
      </div>

      <!-- Knowledge the harness distilled from the conversation (viewable, deletable). -->
      <div v-if="message.knowledge?.length" class="knowledge-card">
        <div class="knowledge-head">
          <SofiaIcon name="sparkles" :size="'0.85rem'" />
          <span>{{ t('knowledge.title') }}</span>
          <span class="knowledge-count">{{ liveNotes }}</span>
          <button class="knowledge-toggle" type="button" :aria-expanded="knowledgeOpen" @click="knowledgeOpen = !knowledgeOpen">
            {{ knowledgeOpen ? t('knowledge.hide') : t('knowledge.view') }}
          </button>
        </div>
        <ul v-if="knowledgeOpen" class="knowledge-list">
          <li
            v-for="note in message.knowledge"
            :key="note.id"
            class="knowledge-note"
            :class="{ 'knowledge-note--deleted': note.deleted }"
          >
            <span class="knowledge-scope">{{ t(`knowledge.scope.${note.scope}`) }}</span>
            <span class="knowledge-body">
              <span class="knowledge-text">{{ note.text }}</span>
              <span v-if="note.why && !note.deleted" class="knowledge-why">{{ note.why }}</span>
            </span>
            <span v-if="note.deleted" class="knowledge-gone">{{ t('knowledge.deleted') }}</span>
            <button
              v-else
              class="knowledge-delete"
              type="button"
              :title="t('knowledge.delete')"
              :aria-label="t('knowledge.delete')"
              :disabled="deletingNote === note.id"
              @click="deleteNote(note)"
            >
              <SofiaIcon name="trash" :size="'0.8rem'" />
            </button>
          </li>
        </ul>
        <p v-if="knowledgeError" class="knowledge-error">{{ knowledgeError }}</p>
      </div>

      <!-- Context updates the server attached to a user message (collapsed by default). -->
      <div v-if="message.role === 'user' && message.contextNotes?.length" class="context-card">
        <div class="context-head">
          <SofiaIcon name="sparkles" :size="'0.85rem'" />
          <span>{{ t('contextUpdates.title') }}</span>
          <span class="context-count">{{ message.contextNotes.length }}</span>
          <button class="context-toggle" type="button" :aria-expanded="contextOpen" @click="contextOpen = !contextOpen">
            {{ contextOpen ? t('contextUpdates.hide') : t('contextUpdates.view') }}
          </button>
        </div>
        <ul v-if="contextOpen" class="context-list">
          <li v-for="(note, i) in message.contextNotes" :key="i" class="context-note">{{ contextLine(note) }}</li>
        </ul>
      </div>

      <!-- Structured report produced by a deep-search run (with its file). -->
      <div v-if="message.report" class="report">
        <div class="report-head">
          <SofiaIcon class="report-icon" name="book" :size="'1rem'" />
          <span class="report-title">{{ message.report.title }}</span>
          <span class="report-badge">{{ t('report.badge') }}</span>
        </div>

        <p class="report-summary">{{ message.report.summary }}</p>

        <div class="report-sections">
          <section v-for="s in message.report.sections" :key="s.heading" class="report-section">
            <h4 class="report-heading">{{ s.heading }}</h4>
            <p class="report-body">{{ s.body }}</p>
          </section>
        </div>

        <div v-if="message.report.file" class="report-file">
          <SofiaIcon name="file" :size="'0.95rem'" />
          <span class="report-file-name sofia-truncate">{{ message.report.file.name }}</span>
          <span class="report-file-size">{{ message.report.file.size }}</span>
          <button class="report-open" type="button">
            <SofiaIcon name="upload" :size="'0.85rem'" />
            {{ t('report.open') }}
          </button>
        </div>
      </div>

      <!-- Permission request the model is waiting on. -->
      <div v-if="message.permission" class="perm-card" :class="message.permission.resolved ? 'perm-card--resolved' : ''">
        <div class="perm-head" :class="`perm-head--${message.permission.resolved ? (permAllowed(message.permission.resolved) ? 'allowed' : 'denied') : 'pending'}`">
          <SofiaIcon name="shield" :size="'0.95rem'" />
          <span class="perm-title">
            {{ message.permission.resolved ? (permAllowed(message.permission.resolved) ? t('perm.approved') : t('perm.denied')) : t('perm.title') }}
          </span>
          <span class="perm-tool sofia-mono">{{ message.permission.tool }}</span>
        </div>
        <p class="perm-desc">{{ message.permission.description }}</p>

        <div v-if="!message.permission.resolved" class="perm-choices">
          <button
            v-for="(c, i) in message.permission.choices"
            :key="c"
            class="perm-btn"
            :class="i === message.permission.choices.length - 1 ? 'perm-btn--deny' : 'perm-btn--allow'"
            type="button"
            @click="resolvePermission(c)"
          >{{ c }}</button>
        </div>
        <div v-else class="perm-resolved" :class="permAllowed(message.permission.resolved) ? 'perm-resolved--ok' : 'perm-resolved--err'">
          <SofiaIcon :name="permAllowed(message.permission.resolved) ? 'check' : 'x'" :size="'0.9rem'" />
          <span>{{ message.permission.resolved }}</span>
        </div>
      </div>

      <!-- Clarifying question with quick replies. -->
      <div v-if="message.question && !message.question.resolved" class="q-card">
        <div class="q-head">
          <SofiaIcon name="help" :size="'0.95rem'" />
          <span class="q-title">{{ message.question.prompt }}</span>
        </div>
        <div class="q-options">
          <button
            v-for="o in message.question.options"
            :key="o"
            class="q-opt"
            :class="{
              'q-opt--chosen': message.question.multi ? singlePicked(o) : message.question.resolved === o,
              'q-opt--multi': message.question.multi,
            }"
            type="button"
            :role="message.question.multi ? 'checkbox' : undefined"
            :aria-checked="message.question.multi ? singlePicked(o) : undefined"
            :disabled="!!message.question?.resolved"
            @click="pickSingle(o)"
          >
            <span v-if="message.question.multi" class="q-opt-box" aria-hidden="true">
              <SofiaIcon v-if="singlePicked(o)" name="check" :size="'0.65rem'" :stroke-width="3" />
            </span>
            <span class="q-opt-label">{{ o }}</span>
          </button>
          <input v-model="singleFree" class="q-free" type="text" :placeholder="t('q.freePlaceholder')" :aria-label="t('q.freePlaceholder')" @keydown.enter.prevent="answerFree()">
        </div>
        <!-- Optional note sent with the answer; left empty it is skipped. -->
        <div class="q-extra">
          <label class="q-extra-label" :for="`q-extra-${message.id}`">{{ t('q.extraPrompt') }}</label>
          <input
            :id="`q-extra-${message.id}`"
            v-model="singleExtra"
            class="q-free q-extra-input"
            type="text"
            :placeholder="t('q.extraPlaceholder')"
            :aria-label="t('q.extraPrompt')"
          >
        </div>
        <!-- Multi-select: picks accumulate until the user confirms them. -->
        <div v-if="message.question.multi" class="q-slide-foot">
          <span class="q-hint">{{ t('q.multiHint') }}</span>
          <button class="q-step-btn" type="button" :disabled="!singlePicks.length" @click="submitSingle">
            <SofiaIcon name="check" :size="'0.8rem'" />
            {{ t('q.confirm') }}
          </button>
        </div>
      </div>

      <!-- Answered single question: same compact card as the multi-question one. -->
      <div v-if="message.question?.resolved" class="q-confirmed">
        <ul class="q-summary q-summary--done">
          <li class="q-summary-row">
            <span class="q-summary-q">{{ message.question.prompt }}</span>
            <span class="q-summary-answers">
              <span class="q-chip">{{ message.question.resolved }}</span>
            </span>
          </li>
          <li v-if="message.question.extra" class="q-summary-row">
            <span class="q-summary-q">{{ t('q.extraPrompt') }}</span>
            <span class="q-summary-answers">
              <span class="q-chip">{{ message.question.extra }}</span>
            </span>
          </li>
        </ul>
      </div>

      <!-- Multi-question carousel with a final confirmation slide. -->
      <div v-if="message.questionSet && !message.questionSet.confirmed" class="q-carousel">
        <div class="q-carousel-head">
          <SofiaIcon name="help" :size="'0.95rem'" />
          <span class="q-carousel-title">{{ t('q.title') }}</span>
          <span class="q-carousel-count">
            {{ onReview ? t('q.review') : `${slide + 1} / ${totalSlides - 1}` }}
          </span>
        </div>

        <div class="q-stage">
          <Transition :name="slideDir === 'fwd' ? 'q-fwd' : 'q-back'" mode="out-in">
            <!-- Question page. -->
            <div v-if="!onExtra && !onReview" :key="slide" class="q-slide">
              <div class="q-slide-prompt">{{ message.questionSet.questions[slide].prompt }}</div>
              <div class="q-options">
                <button
                  v-for="o in message.questionSet.questions[slide].options"
                  :key="o"
                  class="q-opt"
                  :class="{
                    'q-opt--chosen': isPicked(slide, o),
                    'q-opt--multi': message.questionSet.questions[slide].multi,
                  }"
                  type="button"
                  :role="message.questionSet.questions[slide].multi ? 'checkbox' : undefined"
                  :aria-checked="message.questionSet.questions[slide].multi ? isPicked(slide, o) : undefined"
                  @click="pickOption(slide, o)"
                >
                  <!-- Multi-select questions show a checkbox so the "pick several"
                       affordance is obvious; single-select stays a plain button. -->
                  <span v-if="message.questionSet.questions[slide].multi" class="q-opt-box" aria-hidden="true">
                    <SofiaIcon v-if="isPicked(slide, o)" name="check" :size="'0.65rem'" :stroke-width="3" />
                  </span>
                  <span class="q-opt-label">{{ o }}</span>
                </button>
                <input v-model="freeText[slide]" class="q-free" type="text" :placeholder="t('q.freePlaceholder')" :aria-label="t('q.freePlaceholder')" @keydown.enter.prevent="submitFree(slide)">
              </div>
              <div v-if="message.questionSet.questions[slide].multi" class="q-slide-foot">
                <span class="q-hint">{{ t('q.multiHint') }}</span>
                <button class="q-step-btn" type="button" :disabled="!picks[slide]?.length" @click="goTo(slide + 1)">
                  {{ t('q.next') }}
                  <SofiaIcon name="chevronRight" :size="'0.8rem'" />
                </button>
              </div>
            </div>

            <!-- Extra note slide: optional "anything else you want to add?"; skippable empty. -->
            <div v-else-if="onExtra" key="extra" class="q-slide">
              <div class="q-slide-prompt">{{ t('q.extraPrompt') }}</div>
              <textarea
                v-model="extraNote"
                class="q-free q-extra-input q-extra-note"
                rows="2"
                :placeholder="t('q.extraPlaceholder')"
                :aria-label="t('q.extraPrompt')"
              />
              <div class="q-slide-foot q-slide-foot--end">
                <button class="q-step-btn" type="button" @click="goTo(slide + 1)">
                  {{ extraNote.trim() ? t('q.next') : t('q.extraSkip') }}
                  <SofiaIcon name="chevronRight" :size="'0.8rem'" />
                </button>
              </div>
            </div>

            <!-- Review page: nothing is sent until confirmed here. -->
            <div v-else key="review" class="q-slide q-slide--confirm">
              <div class="q-slide-prompt">{{ t('q.reviewPrompt') }}</div>
              <ul class="q-summary">
                <li v-for="(q, i) in message.questionSet.questions" :key="i" class="q-summary-row">
                  <span class="q-summary-q">{{ q.prompt }}</span>
                  <span class="q-summary-answers">
                    <span v-for="a in picks[i] ?? []" :key="a" class="q-chip">{{ a }}</span>
                    <span v-if="!picks[i]?.length" class="q-summary-empty">—</span>
                  </span>
                  <button class="q-edit" type="button" :title="t('q.edit')" :aria-label="t('q.edit')" @click="goTo(i)">
                    <SofiaIcon name="code" :size="'0.8rem'" />
                  </button>
                </li>
                <li v-if="extraNote.trim()" class="q-summary-row">
                  <span class="q-summary-q">{{ t('q.extraPrompt') }}</span>
                  <span class="q-summary-answers">
                    <span class="q-chip">{{ extraNote.trim() }}</span>
                  </span>
                  <button class="q-edit" type="button" :title="t('q.edit')" :aria-label="t('q.edit')" @click="goTo(questionCount)">
                    <SofiaIcon name="code" :size="'0.8rem'" />
                  </button>
                </li>
              </ul>
              <button class="q-confirm-btn" type="button" :disabled="!allAnswered" @click="confirmQuestions">
                <SofiaIcon name="send" :size="'0.85rem'" />
                {{ t('q.confirm') }}
              </button>
            </div>
          </Transition>
        </div>

        <!-- Carousel controls: dots + prev/next. -->
        <div class="q-carousel-nav">
          <button class="q-nav-arrow" type="button" :disabled="slide === 0" :aria-label="t('q.back')" @click="goTo(slide - 1)">
            <SofiaIcon name="chevronLeft" :size="'0.9rem'" />
          </button>
          <div class="q-dots">
            <span
              v-for="n in totalSlides"
              :key="n"
              class="q-dot"
              :class="{ 'q-dot--active': n - 1 === slide }"
            />
          </div>
          <button
            class="q-nav-arrow"
            type="button"
            :disabled="nextDisabled"
            :aria-label="t('q.next')"
            @click="goTo(slide + 1)"
          >
            <SofiaIcon name="chevronRight" :size="'0.9rem'" />
          </button>
        </div>
      </div>

      <!-- Multi-question confirmed state. -->
      <div v-if="message.questionSet?.confirmed" class="q-confirmed">
        <ul class="q-summary q-summary--done">
          <li v-for="(q, i) in message.questionSet.questions" :key="i" class="q-summary-row">
            <span class="q-summary-q">{{ q.prompt }}</span>
            <span class="q-summary-answers">
              <span class="q-chip">{{ message.questionSet.answers?.[i] || '—' }}</span>
            </span>
          </li>
          <li v-if="message.questionSet.extra" class="q-summary-row">
            <span class="q-summary-q">{{ t('q.extraPrompt') }}</span>
            <span class="q-summary-answers">
              <span class="q-chip">{{ message.questionSet.extra }}</span>
            </span>
          </li>
        </ul>
      </div>

      <!-- Prompt cache re-billed almost the whole context: warn under the reply and
           offer a ready-made prompt that asks the model why. -->
      <div v-if="cacheBreak && !pending" class="cache-warn" role="note">
        <SofiaIcon name="alert" :size="'0.9rem'" />
        <div class="cache-warn-body">
          <p class="cache-warn-title">{{ t('cache.lowTitle', { pct: cacheBreak.pct }) }}</p>
          <ul class="cache-warn-reasons">
            <li v-for="key in cacheBreak.reasons" :key="key">{{ t(key) }}</li>
          </ul>
          <button class="cache-warn-copy" type="button" @click="copyDiagnosis(cacheBreak)">
            <SofiaIcon :name="diagnosisCopied ? 'check' : 'copy'" :size="'0.75rem'" />
            {{ diagnosisCopied ? t('pair.copied') : t('cache.copyPrompt') }}
          </button>
        </div>
      </div>

      <!-- Message actions, bottom-right: Copy source, Branch out, plus Retry for failed messages or Revert otherwise. -->
      <div v-if="!pending && !message.compaction" class="msg-actions">
        <button
          v-if="message.text || message.reasoning"
          class="msg-revert msg-revert--copy"
          type="button"
          title="Copy the message source as Markdown"
          @click="copySource"
        >
          <SofiaIcon :name="sourceCopied ? 'check' : 'copy'" :size="'0.8rem'" />
          <span>{{ sourceCopied ? 'Copied' : 'Copy' }}</span>
        </button>
        <button
          v-if="!message.local"
          class="msg-revert msg-revert--branch"
          type="button"
          title="Branch out: copies the conversation up to this message into a new one"
          :disabled="branching"
          @click="branchOut"
        >
          <SofiaIcon name="branch" :size="'0.8rem'" />
          <span>{{ branching ? 'Branching…' : 'Branch out' }}</span>
        </button>
        <button
          v-if="failed && !message.local"
          class="msg-revert msg-revert--retry"
          type="button"
          title="Retry: retries this exact message (regenerates an LLM reply, or resends a user prompt)"
          :disabled="retrying"
          @click="askRetry"
        >
          <SofiaIcon name="retry" :size="'0.8rem'" />
          <span>{{ retrying ? 'Retrying…' : 'Retry' }}</span>
        </button>
        <button
          v-else-if="!message.local"
          class="msg-revert"
          type="button"
          title="Revert the session here: removes this message and everything after, restores files"
          :class="{ 'msg-revert--armed': revertArmed }"
          @click="confirmRevert"
        >
          <SofiaIcon name="undo" :size="'0.8rem'" />
          <span>{{ reverting ? 'Reverting…' : revertArmed ? 'Confirm' : 'Revert' }}</span>
        </button>
      </div>
      </template>
    </div>

    <Teleport to="body">
      <div
        v-if="retryConfirmOpen"
        class="retry-overlay"
        @click.self="retryConfirmOpen = false"
        @keydown.esc="retryConfirmOpen = false"
      >
        <div class="retry-modal" role="alertdialog" aria-modal="true" aria-labelledby="retry-title">
          <h2 id="retry-title" class="retry-title">Retry this message?</h2>
          <p class="retry-text">
            This rewinds the session to the prompt that triggered the failure, discarding this message and everything
            after it, then sends the prompt again.
          </p>
          <div class="retry-actions">
            <button class="retry-btn" type="button" @click="retryConfirmOpen = false">Cancel</button>
            <button ref="retryConfirmBtn" class="retry-btn retry-btn--primary" type="button" @click="retry">Retry</button>
          </div>
        </div>
      </div>
    </Teleport>

    <!-- Fullscreen image lightbox with close + download. -->
    <Teleport to="body">
      <div v-if="lightbox.open" class="lightbox" role="dialog" aria-modal="true" @click="closeLightbox">
        <button class="lightbox-close" type="button" :aria-label="t('img.close')" :title="t('img.close')" @click.stop="closeLightbox">
          <SofiaIcon name="x" :size="'1.1rem'" />
        </button>
        <img class="lightbox-img" :src="lightbox.src" :alt="lightbox.name" @click.stop />
        <a class="lightbox-download" :href="lightbox.src" :download="lightbox.name" :title="t('img.download')" @click.stop>
          <SofiaIcon name="upload" :size="'0.95rem'" />
          {{ t('img.download') }}
        </a>
      </div>
    </Teleport>
  </div>
</template>

<style scoped>
.msg {
  display: flex;
  gap: 0.75rem;
  padding: 0.75rem 0;
}

.msg--user {
  flex-direction: row-reverse;
}

.msg-avatar {
  flex-shrink: 0;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 32px;
  height: 32px;
  border-radius: 10px;
  overflow: hidden;
  border: 1px solid var(--sofia-border-strong);
}

.msg-avatar--ai {
  background: var(--sofia-primary-soft);
}

.msg-avatar--ai img {
  width: 100%;
  height: 100%;
  object-fit: cover;
}

/* Assistant body fills the chat column so tool cards span the full width;
   the prose itself is capped separately for readability. User stays a bubble. */
.msg-body {
  min-width: 0;
  flex: 1;
}

.msg--user .msg-body {
  display: flex;
  flex-direction: column;
  align-items: flex-end;
  flex: 0 1 auto;
  max-width: min(952px, 82%);
}

.msg-meta {
  display: flex;
  align-items: baseline;
  gap: 0.5rem;
  margin-bottom: 0.3rem;
  font-size: 0.75rem;
}

.msg-author {
  font-weight: 600;
  color: var(--sofia-text);
}

.msg--user .msg-author {
  color: var(--sofia-primary);
}

.msg-model {
  color: var(--sofia-text-faint);
}

.msg-time {
  margin-left: auto;
  color: var(--sofia-text-faint);
}

/* Revert / retry sit bottom-right under the message, hidden until the row is
   hovered so the transcript stays quiet. Armed state (first click) is a confirm. */
.msg-actions {
  display: flex;
  justify-content: flex-end;
  gap: 0.35rem;
  margin-top: 0.3rem;
}

.msg-revert {
  display: inline-flex;
  align-items: center;
  gap: 0.2rem;
  padding: 0.05rem 0.35rem;
  border: 1px solid transparent;
  border-radius: 999px;
  background: transparent;
  color: var(--sofia-text-faint);
  font-size: 0.625rem;
  font-weight: 600;
  cursor: pointer;
  opacity: 0;
  transition: opacity 0.15s ease, background 0.15s ease, color 0.15s ease;
}

.msg:hover .msg-revert,
.msg-revert:focus-visible,
.msg-revert--armed,
.msg-revert--retry {
  opacity: 1;
}

.msg-revert:hover,
.msg-revert--armed {
  border-color: var(--sofia-border-strong);
  background: var(--sofia-surface-2);
  color: var(--sofia-err);
}

.msg-revert--retry {
  color: var(--sofia-text-muted);
}

.msg-revert--branch:hover:not(:disabled) {
  color: var(--sofia-primary);
}

.msg-revert--copy:hover:not(:disabled) {
  color: var(--sofia-primary);
}

.msg-revert--retry:hover:not(:disabled) {
  border-color: var(--sofia-primary);
  background: var(--sofia-surface-2);
  color: var(--sofia-primary);
}

.retry-overlay {
  position: fixed;
  inset: 0;
  z-index: 2100;
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 2rem;
  background: rgba(0, 0, 0, 0.45);
}

.retry-modal {
  width: min(400px, 100%);
  display: flex;
  flex-direction: column;
  gap: 0.6rem;
  padding: 1rem;
  background: var(--sofia-surface);
  border: 1px solid var(--sofia-border-strong);
  border-radius: 14px;
  box-shadow: 0 24px 60px rgba(0, 0, 0, 0.5);
}

.retry-title {
  margin: 0;
  font-size: 0.9375rem;
  font-weight: 600;
  color: var(--sofia-primary);
}

.retry-text {
  margin: 0;
  font-size: 0.8125rem;
  line-height: 1.5;
  color: var(--sofia-text-muted);
}

.retry-actions {
  display: flex;
  justify-content: flex-end;
  gap: 0.5rem;
  margin-top: 0.3rem;
}

.retry-btn {
  padding: 0.3rem 0.8rem;
  border: 1px solid var(--sofia-border-strong);
  border-radius: 8px;
  background: var(--sofia-surface);
  color: var(--sofia-text-muted);
  font-size: 0.75rem;
  cursor: pointer;
}

.retry-btn:hover {
  border-color: var(--sofia-primary);
  color: var(--sofia-primary);
}

.retry-btn--primary {
  border-color: var(--sofia-primary);
  color: var(--sofia-primary);
}

.msg-revert:disabled {
  cursor: wait;
  opacity: 0.6;
}

.msg--user .msg-meta .msg-time {
  margin-left: 0;
}

/* A follow-up the server accepted but has not sent to the model yet. */
.msg--pending {
  opacity: 0.55;
}

.msg--pending .msg-text {
  border-style: dashed;
}

.msg-pending-tag {
  display: inline-flex;
  align-items: center;
  gap: 0.25rem;
}

.msg-text {
  margin: 0;
  /* A little air below the text so the block that follows never touches it. */
  padding-bottom: 2px;
  font-size: 0.9375rem;
  line-height: 1.6;
  color: var(--sofia-text);
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}

/* Keep prose at a readable measure even though the body spans full width.
   Widened by 40% (74ch -> 104ch) so markdown tables get more room. */
.msg--assistant .msg-text {
  max-width: 104ch;
}

.msg-text--md {
  white-space: normal;
}

.msg--user .msg-text {
  background: var(--sofia-surface-2);
  border: 1px solid var(--sofia-border);
  border-radius: 14px;
  padding: 0.6rem 0.85rem;
  /* Everything the message carries (chips, thumbnails, images, context
     updates) sits below the box and must not touch its border: the body is a
     flex column, so one margin here separates the box from any of them. */
  margin-bottom: 0.4rem;
}

/* --- reasoning (the one beige "detail") ---------------------------------- */
.reasoning {
  margin-bottom: 0.5rem;
  padding: 0.55rem 0.75rem;
  border-left: 2px solid var(--sofia-detail);
  background: var(--sofia-detail-soft);
  border-radius: 0 8px 8px 0;
}

.reasoning-toggle {
  display: flex;
  align-items: center;
  gap: 0.35rem;
  width: 100%;
  padding: 0;
  border: 0;
  background: none;
  font: inherit;
  color: var(--sofia-detail);
  text-align: left;
  cursor: pointer;
}

.reasoning-label {
  font-size: 0.6875rem;
  font-weight: 600;
  letter-spacing: 0.06em;
  text-transform: uppercase;
}

.reasoning-chevron {
  margin-left: auto;
}

.reasoning-text {
  margin: 0;
  padding-top: 0.25rem;
  font-size: 0.8125rem;
  line-height: 1.55;
  color: var(--sofia-text-muted);
  font-style: italic;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
}

/* Height-animated fold: grid rows go 1fr -> 0fr without a fixed max-height. */
.collapsible {
  display: grid;
  grid-template-rows: 1fr;
  transition: grid-template-rows 0.2s ease-in-out;
}

.collapsible--closed {
  grid-template-rows: 0fr;
}

.collapsible-inner {
  min-height: 0;
  overflow: hidden;
}

/* --- tool calls --------------------------------------------------------- */
.msg-text + .tool-list {
  margin-top: 0.6rem;
}

/* An assistant answer has no box, so a chip row rendered right under its text
   would still touch it. */
.msg--assistant .msg-text + .img-gallery,
.msg--assistant .msg-text + .attachments,
.msg--assistant .msg-text + .msg-editor-chips {
  margin-top: 0.4rem;
}

.tool-list {
  display: flex;
  flex-direction: column;
  gap: 0.5rem;
  margin-bottom: 0.6rem;
}

/* --- show_user presentation card (reopens the popup) --------------------- */
.show-card {
  border: 1px solid var(--sofia-border);
  border-left: 2px solid var(--sofia-primary);
  border-radius: 10px;
  background: var(--sofia-surface-2);
  padding: 0.5rem 0.65rem;
  overflow: hidden;
}

.show-card-head {
  display: flex;
  align-items: center;
  gap: 0.4rem;
  margin-bottom: 0.45rem;
  font-size: 0.6875rem;
  font-weight: 600;
  letter-spacing: 0.06em;
  text-transform: uppercase;
  color: var(--sofia-text-muted);
}

.show-card-head svg {
  color: var(--sofia-primary);
}

.show-card-count {
  margin-left: auto;
  padding: 0 0.4rem;
  border-radius: 999px;
  background: var(--sofia-surface-3);
  letter-spacing: 0;
  font-size: 0.65rem;
}

.show-card-list {
  display: flex;
  flex-direction: column;
  gap: 0.35rem;
}

.show-card-item {
  display: flex;
  align-items: center;
  gap: 0.6rem;
  width: 100%;
  padding: 0.35rem 0.45rem;
  border: 1px solid var(--sofia-border);
  border-radius: 8px;
  background: var(--sofia-surface);
  color: var(--sofia-text);
  text-align: left;
  cursor: pointer;
  transition: border-color 0.15s ease, background 0.15s ease;
}

.show-card-item:hover {
  border-color: var(--sofia-primary);
  background: var(--sofia-primary-soft);
}

.show-card-thumb {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
  width: 3.25rem;
  height: 2.25rem;
  overflow: hidden;
  border: 1px solid var(--sofia-border);
  border-radius: 6px;
  background: #111;
  color: #d8c0a8;
}

.show-card-thumb img {
  display: block;
  width: 100%;
  height: 100%;
  object-fit: cover;
}

.show-card-text {
  display: flex;
  flex-direction: column;
  gap: 0.1rem;
  min-width: 0;
  flex: 1;
}

.show-card-title {
  font-size: 0.8125rem;
  font-weight: 600;
}

.show-card-sub {
  font-size: 0.6875rem;
  color: var(--sofia-text-faint);
}

.show-card-go {
  flex-shrink: 0;
  color: var(--sofia-text-faint);
}

.show-card-item:hover .show-card-go {
  color: var(--sofia-primary);
}

.tool {
  border: 1px solid var(--sofia-border);
  border-left-width: 2px;
  border-radius: 10px;
  background: var(--sofia-surface-2);
  padding: 0.5rem 0.65rem;
  overflow: hidden;
}

.tool--success {
  border-left-color: var(--sofia-ok);
}

.tool--error {
  border-left-color: var(--sofia-err);
}

.tool-head {
  display: flex;
  align-items: center;
  gap: 0.45rem;
  font-size: 0.75rem;
  cursor: pointer;
  user-select: none;
}

.tool-chevron {
  color: var(--sofia-text-faint);
  flex-shrink: 0;
}

.tool-icon {
  color: var(--sofia-text-muted);
  flex-shrink: 0;
}

.tool-name {
  color: var(--sofia-text);
  font-weight: 600;
}

.tool-status {
  display: inline-flex;
  align-items: center;
  gap: 0.2rem;
  font-size: 0.6875rem;
  font-weight: 600;
  padding: 0.05rem 0.4rem;
  border-radius: 999px;
  margin-left: auto;
}

.tool-status--success {
  color: var(--sofia-ok);
  background: var(--sofia-ok-soft);
}

.tool-status--error {
  color: var(--sofia-err);
  background: var(--sofia-err-soft);
}

.tool-dur {
  color: var(--sofia-text-faint);
  flex-shrink: 0;
}

.tool-summary {
  margin-top: 0.25rem;
  font-size: 0.8125rem;
  color: var(--sofia-text-muted);
}

.tool-status--running {
  color: var(--sofia-primary);
  background: var(--sofia-primary-soft);
}

.tool--running {
  border-left-color: var(--sofia-primary);
}

.tool-child-wrap {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.4rem;
  margin-top: 0.5rem;
}

.tool-child {
  display: inline-flex;
  align-items: center;
  gap: 0.3rem;
  padding: 0.2rem 0.55rem;
  border: 1px solid var(--sofia-border-strong);
  border-radius: 999px;
  background: var(--sofia-surface);
  color: var(--sofia-text-muted);
  font-size: 0.7rem;
  font-weight: 600;
  line-height: 1.4;
  cursor: pointer;
}

.tool-child:hover {
  border-color: var(--sofia-primary);
  color: var(--sofia-primary);
}

/* Subagent model tag: compact mono pill so it never runs into the status. */
.tool-child-model {
  display: inline-flex;
  align-items: center;
  padding: 0.1rem 0.45rem;
  border: 1px solid var(--sofia-border);
  border-radius: 6px;
  background: var(--sofia-surface-2);
  color: var(--sofia-text-muted);
  font-family: 'SFMono-Regular', Menlo, Consolas, 'Liberation Mono', monospace;
  font-size: 0.65rem;
  line-height: 1.5;
  white-space: nowrap;
  max-width: 100%;
  overflow: hidden;
  text-overflow: ellipsis;
}

.tool-child-status {
  display: inline-flex;
  align-items: center;
  padding: 0.1rem 0.45rem;
  border-radius: 999px;
  font-size: 0.65rem;
  font-weight: 600;
  line-height: 1.5;
  white-space: nowrap;
}

.tool-child-status--bg {
  color: var(--sofia-info);
  background: var(--sofia-info-soft);
}

.tool-child-status--blocking {
  color: var(--sofia-primary);
  background: var(--sofia-primary-soft);
}

/* --- compaction summary ---------------------------------------------------- */
.compact-card {
  display: flex;
  flex-direction: column;
  gap: 0.4rem;
  max-width: 74ch;
  width: 100%;
  margin-inline: auto;
}

.compact-notice {
  width: 100%;
  text-align: left;
  font: inherit;
  font-size: 0.78rem;
  display: flex;
  align-items: center;
  gap: 0.4rem;
  padding: 0.35rem 0.7rem;
  border: 1px dashed var(--sofia-border-strong);
  border-radius: 8px;
  color: var(--sofia-text-muted);
  background: var(--sofia-surface-2);
}

button.compact-notice {
  cursor: pointer;
}

.compact-text {
  flex: 1;
  min-width: 0;
}

.compact-result {
  padding: 0.55rem 0.75rem;
  border: 1px dashed var(--sofia-border-strong);
  border-radius: 10px;
  background: var(--sofia-surface-2);
}

.compact-notice--failed {
  color: var(--sofia-danger, #d9534f);
  border-color: currentColor;
}

.compact-notice--running .compact-text {
  animation: compact-pulse 1.4s ease-in-out infinite;
}

@keyframes compact-pulse {
  50% { opacity: 0.55; }
}
.summary-card {
  max-width: 74ch;
  padding: 0.55rem 0.75rem;
  border: 1px dashed var(--sofia-border-strong);
  border-radius: 10px;
  background: var(--sofia-surface-2);
}

.summary-head {
  display: flex;
  align-items: center;
  gap: 0.35rem;
  margin-bottom: 0.3rem;
  font-size: 0.6875rem;
  font-weight: 600;
  letter-spacing: 0.06em;
  text-transform: uppercase;
  color: var(--sofia-text-faint);
}

.summary-text {
  margin: 0;
  font-size: 0.8125rem;
  line-height: 1.55;
  color: var(--sofia-text-muted);
  white-space: normal;
}

/* --- context updates ---------------------------------------------------------- */
.context-card {
  max-width: 74ch;
  padding: 0.45rem 0.75rem;
  border: 1px dashed var(--sofia-border-strong);
  border-radius: 10px;
  background: var(--sofia-surface-2, var(--sofia-surface));
}

.context-head {
  display: flex;
  align-items: center;
  gap: 0.35rem;
  font-size: 0.6875rem;
  font-weight: 600;
  letter-spacing: 0.06em;
  text-transform: uppercase;
  color: var(--sofia-text-muted);
}

.context-count {
  padding: 0 0.4rem;
  border-radius: 999px;
  background: var(--sofia-surface-3);
  letter-spacing: 0;
}

.context-toggle {
  margin-left: auto;
  padding: 0.15rem 0.5rem;
  border: 1px solid var(--sofia-border-strong);
  border-radius: 7px;
  background: var(--sofia-surface);
  color: var(--sofia-text-muted);
  font-size: 0.6875rem;
  letter-spacing: 0;
  text-transform: none;
  cursor: pointer;
}

.context-toggle:hover {
  border-color: var(--sofia-primary);
  color: var(--sofia-primary);
}

.context-list {
  display: flex;
  flex-direction: column;
  gap: 0.25rem;
  margin: 0.45rem 0 0;
  padding: 0 0 0 1.1rem;
  font-size: 0.8125rem;
  line-height: 1.5;
  color: var(--sofia-text);
}

/* --- knowledge notes ---------------------------------------------------------- */
.knowledge-card {
  max-width: 74ch;
  padding: 0.45rem 0.75rem;
  border: 1px dashed var(--sofia-primary);
  border-radius: 10px;
  background: var(--sofia-primary-soft);
}

.knowledge-head {
  display: flex;
  align-items: center;
  gap: 0.35rem;
  font-size: 0.6875rem;
  font-weight: 600;
  letter-spacing: 0.06em;
  text-transform: uppercase;
  color: var(--sofia-primary);
}

.knowledge-count {
  padding: 0 0.4rem;
  border-radius: 999px;
  background: var(--sofia-surface-3);
  color: var(--sofia-text-muted);
  letter-spacing: 0;
}

.knowledge-toggle {
  margin-left: auto;
  padding: 0.15rem 0.5rem;
  border: 1px solid var(--sofia-border-strong);
  border-radius: 7px;
  background: var(--sofia-surface);
  color: var(--sofia-text-muted);
  font-size: 0.6875rem;
  letter-spacing: 0;
  text-transform: none;
  cursor: pointer;
}

.knowledge-toggle:hover {
  border-color: var(--sofia-primary);
  color: var(--sofia-primary);
}

.knowledge-list {
  display: flex;
  flex-direction: column;
  gap: 0.3rem;
  margin: 0.45rem 0 0;
  padding: 0;
  list-style: none;
}

.knowledge-note {
  display: flex;
  align-items: flex-start;
  gap: 0.45rem;
  font-size: 0.8125rem;
  line-height: 1.5;
  color: var(--sofia-text);
}

.knowledge-note--deleted .knowledge-text {
  color: var(--sofia-text-faint);
  text-decoration: line-through;
}

.knowledge-scope {
  flex-shrink: 0;
  margin-top: 0.1rem;
  padding: 0.05rem 0.4rem;
  border-radius: 999px;
  background: var(--sofia-surface-3);
  color: var(--sofia-text-faint);
  font-size: 0.625rem;
  letter-spacing: 0.05em;
  text-transform: uppercase;
}

.knowledge-text {
  min-width: 0;
  overflow-wrap: anywhere;
}

.knowledge-body {
  display: flex;
  flex: 1;
  flex-direction: column;
  min-width: 0;
}

/* The utility argument the reviewer gave for keeping the note. */
.knowledge-why {
  margin-top: 0.1rem;
  font-size: 0.6875rem;
  line-height: 1.4;
  color: var(--sofia-text-faint);
}

.knowledge-gone {
  flex-shrink: 0;
  font-size: 0.6875rem;
  color: var(--sofia-text-faint);
}

.knowledge-delete {
  flex-shrink: 0;
  display: inline-flex;
  padding: 0.2rem;
  border: 0;
  border-radius: 6px;
  background: transparent;
  color: var(--sofia-text-faint);
  cursor: pointer;
}

.knowledge-delete:not(:disabled):hover {
  color: var(--sofia-err);
}

.knowledge-delete:disabled {
  opacity: 0.5;
  cursor: default;
}

.knowledge-error {
  margin: 0.35rem 0 0;
  font-size: 0.75rem;
  color: var(--sofia-err);
}

.tool-block {
  margin-top: 0.4rem;
  border: 1px solid var(--sofia-border);
  border-radius: 8px;
  background: var(--sofia-bg);
  overflow: hidden;
}

.tool-block-label {
  padding: 0.2rem 0.5rem;
  font-size: 0.625rem;
  font-weight: 600;
  letter-spacing: 0.06em;
  text-transform: uppercase;
  color: var(--sofia-text-faint);
  border-bottom: 1px solid var(--sofia-border);
  background: var(--sofia-surface);
}

.tool-block pre {
  margin: 0;
  padding: 0.45rem 0.5rem;
  color: var(--sofia-text-muted);
  max-height: 200px;
  overflow: auto;
}

.tool-block-toggle {
  display: flex;
  align-items: center;
  justify-content: space-between;
  width: 100%;
  border-width: 0 0 1px;
  border-style: solid;
  border-color: var(--sofia-border);
  font-family: inherit;
  text-align: left;
  cursor: pointer;
}

.tool-block-toggle:hover {
  color: var(--sofia-text-muted);
}

.tool-block--folded .tool-block-label {
  border-bottom-width: 0;
}

.tool-block--ok .tool-block-label {
  color: var(--sofia-ok);
}

.tool-block--err .tool-block-label {
  color: var(--sofia-err);
}

.tool-block--err pre {
  color: var(--sofia-err);
}

/* Diff-coloured output of edit/write/apply_patch (same tokens as DiffViewer). */
.diffcard {
  max-height: 260px;
  overflow: auto;
  font-size: 0.78rem;
}

.diffline {
  display: flex;
  align-items: stretch;
  border-bottom: 1px solid color-mix(in srgb, var(--sofia-border) 45%, transparent);
}

.diffline-sign {
  width: 1.2em;
  text-align: center;
  font-weight: 700;
  user-select: none;
  flex-shrink: 0;
  color: var(--sofia-text-faint);
}

.diffline-text {
  margin: 0;
  padding: 0.1rem 0.5rem 0.1rem 0;
  line-height: 1.5;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
  color: var(--sofia-text-muted);
}

.diffline--add {
  background: color-mix(in srgb, var(--sofia-ok) 14%, transparent);
}

.diffline--add .diffline-sign {
  color: var(--sofia-ok);
}

.diffline--del {
  background: color-mix(in srgb, var(--sofia-err) 14%, transparent);
}

.diffline--del .diffline-sign {
  color: var(--sofia-err);
}

/* --- error banner -------------------------------------------------------- */
.msg-error {
  display: flex;
  align-items: flex-start;
  gap: 0.5rem;
  margin-bottom: 0.5rem;
  padding: 0.5rem 0.65rem;
  border: 1px solid var(--sofia-err);
  border-left-width: 3px;
  border-radius: 8px;
  background: var(--sofia-err-soft);
  color: var(--sofia-err);
}

.msg-error svg {
  flex-shrink: 0;
  margin-top: 0.1rem;
}

.msg-error-text {
  font-size: 0.8125rem;
  line-height: 1.5;
}

/* --- provider retry notice --------------------------------------------------- */
.msg-retry {
  display: flex;
  align-items: flex-start;
  gap: 0.5rem;
  max-width: 74ch;
  margin-bottom: 0.5rem;
  padding: 0.45rem 0.65rem;
  border: 1px dashed var(--sofia-warn);
  border-radius: 8px;
  background: var(--sofia-surface-2);
  color: var(--sofia-warn);
}

.msg-retry svg {
  flex-shrink: 0;
  margin-top: 0.1rem;
  animation: msg-retry-spin 1.8s linear infinite;
}

@keyframes msg-retry-spin {
  to { transform: rotate(360deg); }
}

@media (prefers-reduced-motion: reduce) {
  .msg-retry svg {
    animation: none;
  }
}

.msg-retry-text {
  font-size: 0.8125rem;
  line-height: 1.5;
}

/* --- low prompt cache warning --------------------------------------------- */
.cache-warn {
  display: flex;
  align-items: flex-start;
  gap: 0.5rem;
  max-width: 74ch;
  margin-top: 0.6rem;
  padding: 0.5rem 0.65rem;
  border: 1px solid var(--sofia-warn);
  border-left-width: 3px;
  border-radius: 8px;
  background: var(--sofia-warn-soft);
  color: var(--sofia-warn);
}

.cache-warn svg:first-child {
  flex-shrink: 0;
  margin-top: 0.15rem;
}

.cache-warn-body {
  min-width: 0;
}

.cache-warn-title {
  margin: 0;
  font-size: 0.8125rem;
  font-weight: 650;
  line-height: 1.45;
}

.cache-warn-reasons {
  margin: 0.3rem 0 0;
  padding-left: 1.1rem;
  display: flex;
  flex-direction: column;
  gap: 0.15rem;
  font-size: 0.75rem;
  line-height: 1.5;
  color: var(--sofia-text-muted);
}

.cache-warn-copy {
  display: inline-flex;
  align-items: center;
  gap: 0.3rem;
  margin-top: 0.45rem;
  padding: 0.2rem 0.55rem;
  border: 1px solid var(--sofia-border-strong);
  border-radius: 999px;
  background: var(--sofia-surface);
  color: var(--sofia-text-muted);
  font-size: 0.6875rem;
  font-weight: 600;
  cursor: pointer;
}

.cache-warn-copy:hover {
  border-color: var(--sofia-primary);
  color: var(--sofia-primary);
}

/* --- image thumbnails ---------------------------------------------------- */
.img-gallery {
  display: flex;
  flex-wrap: wrap;
  gap: 0.5rem;
  margin-bottom: 0.5rem;
}

.msg--user .img-gallery {
  margin-bottom: 0.75rem;
}

.msg--user .knowledge-card {
  margin-top: 0.5rem;
}

.img-item {
  margin: 0;
  max-width: 240px;
}

.img-thumb {
  display: block;
  width: 100%;
  max-height: 180px;
  object-fit: cover;
  border: 1px solid var(--sofia-border);
  border-radius: 10px;
  background: var(--sofia-surface-2);
  cursor: zoom-in;
  transition: border-color 0.12s ease, transform 0.12s ease;
}

.img-thumb:hover {
  border-color: var(--sofia-primary);
}

.img-thumb--media {
  cursor: default;
}

.img-audio {
  display: block;
  width: 240px;
  max-width: 100%;
}

.img-cap {
  margin-top: 0.25rem;
  font-size: 0.6875rem;
  color: var(--sofia-text-faint);
}

/* --- fullscreen lightbox -------------------------------------------------- */
.lightbox {
  position: fixed;
  inset: 0;
  z-index: 200;
  display: flex;
  align-items: center;
  justify-content: center;
  background: rgba(0, 0, 0, 0.88);
  backdrop-filter: blur(4px);
  padding: 3rem;
}

.lightbox-img {
  max-width: 100%;
  max-height: 100%;
  object-fit: contain;
  border-radius: 8px;
  box-shadow: 0 20px 60px rgba(0, 0, 0, 0.6);
}

.lightbox-close {
  position: fixed;
  top: 1.25rem;
  right: 1.25rem;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 42px;
  height: 42px;
  border-radius: 50%;
  border: 1px solid rgba(255, 255, 255, 0.25);
  background: rgba(255, 255, 255, 0.1);
  color: #fff;
  cursor: pointer;
}

.lightbox-close:hover {
  background: rgba(255, 255, 255, 0.2);
}

.lightbox-download {
  position: fixed;
  bottom: 1.5rem;
  left: 50%;
  transform: translateX(-50%);
  display: inline-flex;
  align-items: center;
  gap: 0.4rem;
  padding: 0.55rem 1rem;
  border-radius: 999px;
  border: 1px solid rgba(255, 255, 255, 0.25);
  background: rgba(255, 255, 255, 0.12);
  color: #fff;
  font-size: 0.8125rem;
  font-weight: 600;
  text-decoration: none;
}

.lightbox-download:hover {
  background: rgba(255, 255, 255, 0.22);
}

/* --- permission request -------------------------------------------------- */
.perm-card {
  margin-top: 0.5rem;
  border: 1px solid var(--sofia-warn);
  border-radius: 10px;
  background: var(--sofia-warn-soft);
  padding: 0.6rem 0.7rem;
}

.perm-card--resolved {
  border-color: var(--sofia-border);
  background: var(--sofia-surface-2);
}

.perm-head {
  display: flex;
  align-items: center;
  gap: 0.4rem;
}

.perm-head--pending {
  color: var(--sofia-warn);
}

.perm-head--allowed {
  color: var(--sofia-ok);
}

.perm-head--denied {
  color: var(--sofia-err);
}

.perm-title {
  font-size: 0.75rem;
  font-weight: 650;
  letter-spacing: 0.02em;
}

.perm-tool {
  margin-left: auto;
  color: var(--sofia-text-faint);
}

.perm-desc {
  margin: 0.35rem 0 0.55rem;
  font-size: 0.8125rem;
  line-height: 1.5;
  color: var(--sofia-text);
}

.perm-choices {
  display: flex;
  flex-wrap: wrap;
  gap: 0.4rem;
}

.perm-btn {
  padding: 0.35rem 0.7rem;
  border-radius: 8px;
  font-size: 0.75rem;
  font-weight: 600;
  cursor: pointer;
}

.perm-btn--allow {
  border: 1px solid var(--sofia-ok);
  background: var(--sofia-ok-soft);
  color: var(--sofia-ok);
}

.perm-btn--allow:hover {
  background: var(--sofia-ok);
  color: #fff;
}

.perm-btn--deny {
  border: 1px solid var(--sofia-border-strong);
  background: var(--sofia-surface-2);
  color: var(--sofia-text-muted);
}

.perm-btn--deny:hover {
  border-color: var(--sofia-err);
  color: var(--sofia-err);
}

.perm-resolved {
  display: inline-flex;
  align-items: center;
  gap: 0.4rem;
  font-size: 0.78rem;
  font-weight: 600;
  padding: 0.3rem 0.6rem;
  border-radius: 8px;
}

.perm-resolved--ok {
  color: var(--sofia-ok);
  background: var(--sofia-ok-soft);
}

.perm-resolved--err {
  color: var(--sofia-err);
  background: var(--sofia-err-soft);
}

/* --- clarifying question ------------------------------------------------- */
.q-card {
  margin-top: 0.5rem;
  border: 1px solid var(--sofia-primary);
  border-radius: 10px;
  background: var(--sofia-primary-soft);
  padding: 0.6rem 0.7rem;
}

.q-head {
  display: flex;
  align-items: center;
  gap: 0.4rem;
  color: var(--sofia-primary);
  margin-bottom: 0.45rem;
}

.q-title {
  font-size: 0.8125rem;
  font-weight: 600;
}

.q-free {
  padding: 0.3rem 0.6rem;
  border: 1px dashed var(--sofia-border-strong);
  border-radius: 8px;
  background: transparent;
  color: var(--sofia-text);
  font-size: 0.75rem;
}

.q-free:focus {
  outline: none;
  border-style: solid;
  border-color: #a9744f;
}

/* Optional "anything else you want to add?" note under the answer options. */
.q-extra {
  display: flex;
  flex-direction: column;
  gap: 0.25rem;
  margin-top: 0.45rem;
}

.q-extra-label {
  font-size: 0.7rem;
  color: var(--sofia-text-faint);
}

.q-extra-input {
  width: 100%;
  box-sizing: border-box;
  font-family: inherit;
}

.q-extra-note {
  resize: vertical;
  min-height: 3.2rem;
}

.q-options {
  display: flex;
  flex-direction: column;
  align-items: stretch;
  gap: 0.3rem;
}

.q-opt {
  padding: 0.3rem 0.6rem;
  border: 1px solid var(--sofia-border-strong);
  border-radius: 8px;
  background: var(--sofia-surface-2);
  color: var(--sofia-text);
  font-size: 0.75rem;
  text-align: left;
  cursor: pointer;
  transition: background 0.12s ease, border-color 0.12s ease;
}

.q-opt:hover:not(:disabled) {
  border-color: var(--sofia-primary);
  background: var(--sofia-primary-soft-strong);
}

.q-opt--multi {
  display: flex;
  align-items: center;
  gap: 0.45rem;
}

.q-opt-label {
  min-width: 0;
}

.q-opt-box {
  flex: 0 0 auto;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 0.95rem;
  height: 0.95rem;
  border: 1.5px solid var(--sofia-border-strong);
  border-radius: 4px;
  background: var(--sofia-surface);
  color: transparent;
  transition: background 0.12s ease, border-color 0.12s ease;
}

.q-opt--multi:hover:not(:disabled) .q-opt-box {
  border-color: var(--sofia-primary);
}

.q-opt--chosen {
  border-color: var(--sofia-primary);
  background: var(--sofia-primary);
  color: #fff;
}

.q-opt--chosen .q-opt-box {
  border-color: #fff;
  background: #fff;
  color: var(--sofia-primary);
}

/* Keep the selected fill on hover (the generic hover rule is lighter, which
   would leave white text on a pale background). */
.q-opt--chosen:hover:not(:disabled) {
  border-color: var(--sofia-primary);
  background: var(--sofia-primary-strong);
  color: #fff;
}

.q-opt:disabled {
  cursor: default;
  opacity: 0.85;
}

.q-answer {
  display: inline-flex;
  align-items: center;
  gap: 0.35rem;
  margin-top: 0.5rem;
  font-size: 0.78rem;
  font-weight: 600;
  color: var(--sofia-primary);
}

/* --- multi-question carousel --------------------------------------------- */
.q-carousel {
  margin-top: 0.5rem;
  border: 1px solid var(--sofia-primary);
  border-radius: 10px;
  background: var(--sofia-primary-soft);
  padding: 0.6rem 0.7rem;
}

.q-carousel-head {
  display: flex;
  align-items: center;
  gap: 0.4rem;
  color: var(--sofia-primary);
  margin-bottom: 0.5rem;
}

.q-carousel-title {
  font-size: 0.8125rem;
  font-weight: 600;
}

.q-carousel-count {
  margin-left: auto;
  font-size: 0.7rem;
  color: var(--sofia-text-faint);
}

.q-slide-prompt {
  font-size: 0.85rem;
  font-weight: 600;
  color: var(--sofia-text);
  margin-bottom: 0.5rem;
}

.q-slide--confirm .q-slide-prompt {
  color: var(--sofia-primary);
}

.q-summary {
  list-style: none;
  margin: 0 0 0.6rem;
  padding: 0;
  display: flex;
  flex-direction: column;
  gap: 0.3rem;
}

.q-summary-row {
  display: grid;
  grid-template-columns: 1fr auto;
  column-gap: 0.5rem;
  row-gap: 0.15rem;
  align-items: center;
  font-size: 0.78rem;
}

.q-summary-q {
  grid-column: 1;
  color: var(--sofia-text-muted);
  min-width: 0;
}

.q-summary-a {
  color: var(--sofia-text-faint);
  font-weight: 600;
}

.q-summary-a--set {
  color: var(--sofia-primary);
}

.q-confirm-btn {
  display: flex;
  align-items: center;
  gap: 0.4rem;
  margin: 1.25rem auto 1rem;
  padding: 0.4rem 0.8rem;
  border-radius: 8px;
  border: none;
  background: var(--sofia-primary);
  color: #fff;
  font-size: 0.78rem;
  font-weight: 600;
  cursor: pointer;
}

.q-confirm-btn:hover {
  background: var(--sofia-primary-strong);
}

.q-carousel-nav {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 0.5rem;
  margin-top: 0.6rem;
}

.q-nav-arrow {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 26px;
  height: 26px;
  border-radius: 7px;
  border: 1px solid var(--sofia-border-strong);
  background: var(--sofia-surface-2);
  color: var(--sofia-text-muted);
  cursor: pointer;
}

.q-nav-arrow:disabled {
  opacity: 0.35;
  cursor: default;
}

.q-nav-arrow:not(:disabled):hover {
  border-color: var(--sofia-primary);
  color: var(--sofia-primary);
}

.q-dots {
  display: flex;
  gap: 0.3rem;
}

.q-dot {
  width: 7px;
  height: 7px;
  border-radius: 50%;
  background: var(--sofia-border-strong);
}

.q-dot--active {
  background: var(--sofia-primary);
}

.q-confirmed {
  margin-top: 0.5rem;
  padding: 0.4rem 0.6rem;
  border-radius: 8px;
  background: var(--sofia-ok-soft);
  color: var(--sofia-ok);
  font-size: 0.78rem;
}

.q-summary--done {
  margin: 0;
}

.q-summary-answers {
  grid-column: 1;
  display: flex;
  flex-wrap: wrap;
  gap: 0.25rem;
}

.q-chip {
  padding: 0;
  background: transparent;
  color: #fff;
  font-weight: 600;
}

.q-chip::before {
  content: '>';
  margin-right: 0.35rem;
}

.q-summary--done .q-chip {
  color: var(--sofia-ok);
}

.q-summary-empty {
  color: var(--sofia-text-faint);
}

.q-edit {
  grid-column: 2;
  grid-row: 1 / span 2;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 22px;
  height: 22px;
  flex-shrink: 0;
  border: none;
  border-radius: 6px;
  background: transparent;
  color: var(--sofia-text-faint);
  cursor: pointer;
}

.q-edit:hover {
  background: var(--sofia-primary-soft-strong);
  color: var(--sofia-primary);
}

.q-slide-foot {
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 0.5rem;
  margin-top: 0.6rem;
}

.q-slide-foot--end {
  justify-content: flex-end;
}

.q-hint {
  font-size: 0.7rem;
  color: var(--sofia-text-faint);
}

.q-step-btn {
  display: inline-flex;
  align-items: center;
  gap: 0.3rem;
  padding: 0.3rem 0.7rem;
  border: none;
  border-radius: 8px;
  background: var(--sofia-primary);
  color: #fff;
  font-size: 0.75rem;
  font-weight: 600;
  cursor: pointer;
}

.q-step-btn:disabled,
.q-confirm-btn:disabled {
  opacity: 0.4;
  cursor: default;
}

/* Pages slide in from the right and out to the left (reversed when going back). */
.q-stage {
  overflow: hidden;
}

.q-fwd-enter-active,
.q-fwd-leave-active,
.q-back-enter-active,
.q-back-leave-active {
  transition: transform 0.22s ease, opacity 0.22s ease;
}

.q-fwd-enter-from,
.q-back-leave-to {
  transform: translateX(32px);
  opacity: 0;
}

.q-fwd-leave-to,
.q-back-enter-from {
  transform: translateX(-32px);
  opacity: 0;
}

@media (prefers-reduced-motion: reduce) {
  .q-fwd-enter-active,
  .q-fwd-leave-active,
  .q-back-enter-active,
  .q-back-leave-active {
    transition: none;
  }
}

/* --- deep-search report card ---------------------------------------------- */
.report {
  margin-top: 0.6rem;
  max-width: 74ch;
  border: 1px solid var(--sofia-border-strong);
  border-radius: 12px;
  background: var(--sofia-surface-2);
  overflow: hidden;
}

.report-head {
  display: flex;
  align-items: center;
  gap: 0.45rem;
  padding: 0.55rem 0.75rem;
  border-bottom: 1px solid var(--sofia-border);
  background: var(--sofia-surface);
}

.report-icon {
  color: var(--sofia-primary);
  flex-shrink: 0;
}

.report-title {
  font-size: 0.875rem;
  font-weight: 650;
  color: var(--sofia-text);
}

.report-badge {
  margin-left: auto;
  padding: 0.1rem 0.5rem;
  border-radius: 999px;
  background: var(--sofia-primary-soft);
  color: var(--sofia-primary);
  font-size: 0.625rem;
  font-weight: 700;
  letter-spacing: 0.06em;
  text-transform: uppercase;
}

.report-summary {
  margin: 0;
  padding: 0.6rem 0.75rem 0;
  font-size: 0.8125rem;
  line-height: 1.55;
  color: var(--sofia-text-muted);
}

.report-sections {
  display: flex;
  flex-direction: column;
  gap: 0.55rem;
  padding: 0.6rem 0.75rem;
}

.report-heading {
  margin: 0 0 0.2rem;
  font-size: 0.78rem;
  font-weight: 650;
  color: var(--sofia-text);
}

.report-body {
  margin: 0;
  font-size: 0.8125rem;
  line-height: 1.6;
  color: var(--sofia-text-muted);
}

.report-file {
  display: flex;
  align-items: center;
  gap: 0.45rem;
  padding: 0.5rem 0.75rem;
  border-top: 1px solid var(--sofia-border);
  background: var(--sofia-surface);
  font-size: 0.75rem;
}

.report-file svg {
  color: var(--sofia-text-muted);
  flex-shrink: 0;
}

.report-file-name {
  flex: 1;
  min-width: 0;
  color: var(--sofia-text);
}

.report-file-size {
  flex-shrink: 0;
  color: var(--sofia-text-faint);
}

.report-open {
  display: inline-flex;
  align-items: center;
  gap: 0.3rem;
  flex-shrink: 0;
  padding: 0.28rem 0.6rem;
  border: 1px solid var(--sofia-border-strong);
  border-radius: 8px;
  background: var(--sofia-surface-2);
  color: var(--sofia-text);
  font-size: 0.72rem;
  font-weight: 600;
  cursor: pointer;
  transition: background 0.12s ease, border-color 0.12s ease, color 0.12s ease;
}

.report-open:hover {
  border-color: var(--sofia-primary);
  background: var(--sofia-primary-soft);
  color: var(--sofia-primary);
}

/* --- attachments -------------------------------------------------------- */
.attachments {
  display: flex;
  flex-wrap: wrap;
  gap: 0.4rem;
  margin-bottom: 0.5rem;
}

/* --- editor selections attached to the prompt ---------------------------- */
.msg-editor-chips {
  display: flex;
  flex-wrap: wrap;
  gap: 0.35rem;
  margin-bottom: 0.5rem;
}

.msg--user .msg-editor-chips {
  justify-content: flex-end;
}

.msg-editor-chip {
  display: inline-flex;
  align-items: center;
  gap: 0.35rem;
  max-width: 20rem;
  padding: 0.2rem 0.5rem;
  background: var(--sofia-surface-2);
  border: 1px solid var(--sofia-border);
  border-radius: 8px;
  color: var(--sofia-text-muted);
  font: inherit;
  font-size: 0.75rem;
  cursor: pointer;
}

.msg-editor-chip:hover {
  border-color: color-mix(in srgb, var(--sofia-primary) 45%, var(--sofia-border));
  color: var(--sofia-text);
}

.msg-editor-path {
  color: var(--sofia-text);
  min-width: 0;
}

.msg-editor-range {
  color: var(--sofia-text-faint);
  flex-shrink: 0;
}

.msg-editor-dirty {
  color: var(--sofia-primary);
  flex-shrink: 0;
  line-height: 1;
}

.msg--user .attachments {
  margin-bottom: 0.75rem;
}

.attach-chip {
  display: inline-flex;
  align-items: center;
  gap: 0.4rem;
  max-width: 14rem;
  padding: 0.3rem 0.55rem;
  background: var(--sofia-surface-2);
  border: 1px solid var(--sofia-border);
  border-radius: 8px;
  color: var(--sofia-text-muted);
  font-size: 0.75rem;
}

.attach-thumb {
  width: 26px;
  height: 26px;
  border-radius: 5px;
  object-fit: cover;
}

.attach-name {
  color: var(--sofia-text);
}

.attach-size {
  color: var(--sofia-text-faint);
  flex-shrink: 0;
}

a.attach-chip {
  text-decoration: none;
}

a.attach-chip:hover {
  border-color: var(--sofia-primary);
}
</style>
