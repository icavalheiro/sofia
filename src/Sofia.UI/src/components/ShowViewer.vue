<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'

import MarkdownText from '@/components/MarkdownText.vue'
import SofiaIcon from '@/components/SofiaIcon.vue'
import { useShowViewer } from '@/composables/useShowViewer'
import { useI18n } from '@/i18n'
import { serverUrl } from '@/services/sofia'
import type { ShowItem } from '@/types'

// Lightroom-style presentation popup: dark fullscreen chrome, a centred stage with
// zoom/pan for images and sandboxed frames for HTML/web pages, and a filmstrip when
// a show_user call presented several items.
const { viewer, closeShow, selectShow, stepShow } = useShowViewer()
const { t } = useI18n()

const FRAME_SANDBOX = 'allow-scripts allow-forms allow-modals allow-popups allow-downloads allow-presentation'
const MIN_ZOOM = 0.25
const MAX_ZOOM = 8

const showRoot = ref<HTMLElement | null>(null)
const zoom = ref(1)
const panX = ref(0)
const panY = ref(0)
const dragging = ref(false)
const mediaError = ref(false)
const retryKey = ref(0)
const frameKey = ref(0)
const textContent = ref('')
const textLoading = ref(false)
const textError = ref(false)
const markdownMode = ref<'rendered' | 'source'>('rendered')
const textCache = new Map<string, string>()
let textRequest = 0

const item = computed<ShowItem | null>(() => viewer.items[viewer.index] ?? null)
const count = computed(() => viewer.items.length)
const isImage = computed(() => item.value?.kind === 'image')
const isVideo = computed(() => item.value?.kind === 'video')
const isAudio = computed(() => item.value?.kind === 'audio')
const isFrame = computed(() => item.value?.kind === 'html' || item.value?.kind === 'url')
const isText = computed(() => item.value?.kind === 'text')
const isMarkdown = computed(() => item.value?.kind === 'markdown')
const isDocument = computed(() => isText.value || isMarkdown.value)
const isExternal = computed(() => item.value?.kind === 'url')
const zoomPercent = computed(() => Math.round(zoom.value * 100))

const mediaSrc = computed(() => {
  const current = item.value
  if (!current) return ''
  const base = serverUrl(current.url)
  if (retryKey.value === 0) return base
  return `${base}${base.includes('?') ? '&' : '?'}_retry=${retryKey.value}`
})

const frameSrc = computed(() => (item.value ? serverUrl(item.value.url) : ''))
const openHref = computed(() => (item.value ? serverUrl(item.value.url) : ''))
const downloadHref = computed(() => {
  const current = item.value
  if (!current) return ''
  const base = serverUrl(current.url)
  return `${base}${base.includes('?') ? '&' : '?'}download=1`
})

const imageStyle = computed(() => ({
  transform: `translate(${panX.value}px, ${panY.value}px) scale(${zoom.value})`,
  cursor: zoom.value <= 1 ? 'zoom-in' : dragging.value ? 'grabbing' : 'grab',
}))

function kindIcon(kind: ShowItem['kind']): string {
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

function resetView(): void {
  zoom.value = 1
  panX.value = 0
  panY.value = 0
  dragging.value = false
}

function setZoom(value: number): void {
  zoom.value = Math.max(MIN_ZOOM, Math.min(MAX_ZOOM, value))
  if (zoom.value <= 1) {
    panX.value = 0
    panY.value = 0
  }
}

function zoomBy(factor: number): void {
  setZoom(zoom.value * factor)
}

function toggleZoom(): void {
  if (zoom.value > 1.01) {
    resetView()
    return
  }
  zoom.value = 2
  panX.value = 0
  panY.value = 0
}

function onWheel(event: WheelEvent): void {
  if (!isImage.value) return
  event.preventDefault()
  zoomBy(event.deltaY < 0 ? 1.15 : 1 / 1.15)
}

function reloadFrame(): void {
  frameKey.value += 1
}

function retryMedia(): void {
  mediaError.value = false
  retryKey.value += 1
}

async function loadText(force = false): Promise<void> {
  const current = item.value
  if (!current || !isDocument.value) {
    textContent.value = ''
    textLoading.value = false
    textError.value = false
    return
  }
  if (force) textCache.delete(current.id)
  const cached = textCache.get(current.id)
  if (cached !== undefined) {
    textContent.value = cached
    textLoading.value = false
    textError.value = false
    return
  }
  const request = ++textRequest
  textLoading.value = true
  textError.value = false
  textContent.value = ''
  try {
    const response = await fetch(serverUrl(current.url))
    if (!response.ok) throw new Error(`HTTP ${response.status}`)
    const body = await response.text()
    if (request !== textRequest) return
    textCache.set(current.id, body)
    textContent.value = body
  } catch {
    if (request === textRequest) textError.value = true
  } finally {
    if (request === textRequest) textLoading.value = false
  }
}

function reloadDocument(): void {
  void loadText(true)
}

function reloadCurrent(): void {
  if (isFrame.value) reloadFrame()
  else reloadDocument()
}

// --- pointer pan (only while zoomed in) ------------------------------------
let dragStart: { x: number; y: number; panX: number; panY: number } | null = null

function onPointerDown(event: PointerEvent): void {
  if (!isImage.value || zoom.value <= 1 || event.button !== 0) return
  event.preventDefault()
  dragging.value = true
  dragStart = { x: event.clientX, y: event.clientY, panX: panX.value, panY: panY.value }
  try {
    (event.currentTarget as HTMLElement).setPointerCapture(event.pointerId)
  } catch {
    /* pointer capture can fail on synthetic events */
  }
}

function onPointerMove(event: PointerEvent): void {
  if (!dragStart) return
  panX.value = dragStart.panX + (event.clientX - dragStart.x)
  panY.value = dragStart.panY + (event.clientY - dragStart.y)
}

function onPointerUp(event: PointerEvent): void {
  if (!dragStart) return
  dragStart = null
  dragging.value = false
  try {
    (event.currentTarget as HTMLElement).releasePointerCapture(event.pointerId)
  } catch {
    /* ignore */
  }
}

// --- keyboard ----------------------------------------------------------------
function onKeydown(event: KeyboardEvent): void {
  if (!viewer.open) return
  if (event.key === 'Escape') {
    event.preventDefault()
    closeShow()
    return
  }
  if (event.key === 'ArrowLeft') {
    event.preventDefault()
    stepShow(-1)
    return
  }
  if (event.key === 'ArrowRight') {
    event.preventDefault()
    stepShow(1)
    return
  }
  if (!isImage.value) return
  if (event.key === '+' || event.key === '=') {
    event.preventDefault()
    zoomBy(1.25)
  } else if (event.key === '-' || event.key === '_') {
    event.preventDefault()
    zoomBy(1 / 1.25)
  } else if (event.key === '0') {
    event.preventDefault()
    resetView()
  }
}

let previousOverflow = ''

function restoreOverflow(): void {
  if (typeof document === 'undefined') return
  document.body.style.overflow = previousOverflow
}

watch(
  () => viewer.open,
  (open) => {
    if (typeof document === 'undefined') return
    if (open) {
      previousOverflow = document.body.style.overflow
      document.body.style.overflow = 'hidden'
      resetView()
      mediaError.value = false
      frameKey.value += 1
      markdownMode.value = 'rendered'
      void loadText()
      void nextTick(() => showRoot.value?.focus())
    } else {
      restoreOverflow()
    }
  },
)

watch(
  () => item.value?.id,
  () => {
    resetView()
    mediaError.value = false
    frameKey.value += 1
    markdownMode.value = 'rendered'
    void loadText()
  },
)

onMounted(() => window.addEventListener('keydown', onKeydown))
onBeforeUnmount(() => {
  window.removeEventListener('keydown', onKeydown)
  if (viewer.open) restoreOverflow()
})
</script>

<template>
  <Teleport to="body">
    <Transition name="show-fade">
      <div
        v-if="viewer.open && item"
        ref="showRoot"
        class="show-root"
        :class="{ 'show-root--film': count > 1 }"
        role="dialog"
        aria-modal="true"
        :aria-label="item.title || t('show.title')"
        tabindex="-1"
      >
        <!-- Top chrome: source, title/caption, gallery position and actions. -->
        <header class="show-top">
          <div class="show-ident">
            <span class="show-kind" :title="item.kind">
              <SofiaIcon :name="kindIcon(item.kind)" :size="'0.9rem'" />
            </span>
            <div class="show-titles">
              <div class="show-title sofia-truncate">{{ item.title }}</div>
              <div v-if="item.caption" class="show-caption sofia-truncate">{{ item.caption }}</div>
            </div>
          </div>

          <div class="show-position" v-if="count > 1">{{ viewer.index + 1 }} / {{ count }}</div>

          <div class="show-actions">
            <template v-if="isImage">
              <button class="show-btn show-btn--text" type="button" :title="t('show.zoomOut')" :aria-label="t('show.zoomOut')" @click="zoomBy(1 / 1.25)">−</button>
              <button class="show-btn show-btn--zoom" type="button" :title="t('show.zoomReset')" :aria-label="t('show.zoomReset')" @click="resetView">{{ zoomPercent }}%</button>
              <button class="show-btn show-btn--text" type="button" :title="t('show.zoomIn')" :aria-label="t('show.zoomIn')" @click="zoomBy(1.25)">+</button>
            </template>
            <div
              v-if="isMarkdown && !textLoading && !textError"
              class="show-toggle"
              role="group"
              :aria-label="t('show.viewMode')"
            >
              <button
                class="show-toggle-btn"
                :class="{ 'show-toggle-btn--active': markdownMode === 'rendered' }"
                type="button"
                :aria-pressed="markdownMode === 'rendered'"
                @click="markdownMode = 'rendered'"
              >{{ t('show.rendered') }}</button>
              <button
                class="show-toggle-btn"
                :class="{ 'show-toggle-btn--active': markdownMode === 'source' }"
                type="button"
                :aria-pressed="markdownMode === 'source'"
                @click="markdownMode = 'source'"
              >{{ t('show.source') }}</button>
            </div>
            <button
              v-if="isFrame || isDocument"
              class="show-btn"
              type="button"
              :title="t('show.reload')"
              :aria-label="t('show.reload')"
              @click="reloadCurrent"
            >
              <SofiaIcon name="refresh" :size="'0.95rem'" />
            </button>
            <a
              class="show-btn"
              :href="openHref"
              target="_blank"
              rel="noopener noreferrer"
              :title="t('show.openTab')"
              :aria-label="t('show.openTab')"
            >
              <SofiaIcon name="link" :size="'0.95rem'" />
            </a>
            <a
              v-if="!isExternal"
              class="show-btn"
              :href="downloadHref"
              :download="item.name || undefined"
              :title="t('show.download')"
              :aria-label="t('show.download')"
            >
              <SofiaIcon name="upload" :size="'0.95rem'" />
            </a>
            <button class="show-btn show-btn--close" type="button" :title="t('show.close')" :aria-label="t('show.close')" @click="closeShow">
              <SofiaIcon name="x" :size="'1.05rem'" />
            </button>
          </div>
        </header>

        <!-- Stage: one item at a time, centred; dark surround stays clickable. -->
        <main class="show-stage" :class="{ 'show-stage--filmstrip': count > 1 }">
          <button
            v-if="count > 1"
            class="show-nav show-nav--prev"
            type="button"
            :title="t('show.prev')"
            :aria-label="t('show.prev')"
            @click="stepShow(-1)"
          >
            <SofiaIcon name="chevronLeft" :size="'1.3rem'" />
          </button>

          <div v-if="isImage" class="show-media show-media--image" @wheel="onWheel" @dblclick="toggleZoom">
            <img
              v-if="!mediaError"
              :key="`${item.id}-${retryKey}`"
              class="show-image"
              :class="{ 'show-image--dragging': dragging }"
              :src="mediaSrc"
              :alt="item.title"
              :style="imageStyle"
              draggable="false"
              @error="mediaError = true"
              @pointerdown="onPointerDown"
              @pointermove="onPointerMove"
              @pointerup="onPointerUp"
              @pointercancel="onPointerUp"
            />
            <div v-else class="show-error" role="alert">
              <SofiaIcon name="alert" :size="'1.3rem'" />
              <p>{{ t('show.imageError') }}</p>
              <div class="show-error-actions">
                <button class="show-pill" type="button" @click="retryMedia">{{ t('show.retry') }}</button>
                <a class="show-pill" :href="openHref" target="_blank" rel="noopener noreferrer">{{ t('show.openTab') }}</a>
              </div>
            </div>
          </div>

          <video
            v-else-if="isVideo"
            :key="item.id"
            class="show-video"
            :src="mediaSrc"
            controls
            playsinline
            preload="metadata"
            @error="mediaError = true"
          />

          <div v-else-if="isAudio" class="show-audio">
            <div class="show-audio-art" aria-hidden="true">
              <SofiaIcon name="music" :size="'2rem'" />
            </div>
            <div class="show-audio-title">{{ item.title }}</div>
            <div v-if="item.caption" class="show-audio-caption">{{ item.caption }}</div>
            <audio :src="mediaSrc" controls preload="metadata" @error="mediaError = true" />
          </div>

          <div v-else-if="isDocument" class="show-document">
            <div v-if="textLoading" class="show-loading" role="status">
              <SofiaIcon name="loader" :size="'1.5rem'" />
              <span>{{ t('show.loading') }}</span>
            </div>
            <div v-else-if="textError" class="show-error" role="alert">
              <SofiaIcon name="alert" :size="'1.3rem'" />
              <p>{{ t('show.textError') }}</p>
              <div class="show-error-actions">
                <button class="show-pill" type="button" @click="reloadDocument">{{ t('show.retry') }}</button>
                <a class="show-pill" :href="openHref" target="_blank" rel="noopener noreferrer">{{ t('show.openTab') }}</a>
              </div>
            </div>
            <article v-else-if="isMarkdown && markdownMode === 'rendered'" class="show-doc show-doc--rendered">
              <MarkdownText class="show-markdown" :source="textContent" />
            </article>
            <pre v-else class="show-doc show-doc--source sofia-mono">{{ textContent }}</pre>
          </div>

          <iframe
            v-else-if="isFrame"
            :key="`${item.id}-${frameKey}`"
            class="show-frame"
            :src="frameSrc"
            :title="item.title"
            :sandbox="FRAME_SANDBOX"
            referrerpolicy="no-referrer"
            allow="fullscreen"
          />

          <div v-if="mediaError && !isImage" class="show-error show-error--overlay" role="alert">
            <SofiaIcon name="alert" :size="'1.3rem'" />
            <p>{{ t('show.mediaError') }}</p>
            <div class="show-error-actions">
              <button class="show-pill" type="button" @click="retryMedia">{{ t('show.retry') }}</button>
              <a class="show-pill" :href="openHref" target="_blank" rel="noopener noreferrer">{{ t('show.openTab') }}</a>
            </div>
          </div>

          <button
            v-if="count > 1"
            class="show-nav show-nav--next"
            type="button"
            :title="t('show.next')"
            :aria-label="t('show.next')"
            @click="stepShow(1)"
          >
            <SofiaIcon name="chevronRight" :size="'1.3rem'" />
          </button>
        </main>

        <!-- Filmstrip: one thumbnail per item when a call presented a gallery. -->
        <footer v-if="count > 1" class="show-film">
          <button
            v-for="(entry, index) in viewer.items"
            :key="entry.id"
            class="show-thumb"
            :class="{ 'show-thumb--active': index === viewer.index }"
            type="button"
            :title="entry.title"
            :aria-label="entry.title"
            :aria-current="index === viewer.index ? 'true' : undefined"
            @click="selectShow(index)"
          >
            <img
              v-if="entry.kind === 'image'"
              class="show-thumb-img"
              :src="serverUrl(entry.url)"
              alt=""
              loading="lazy"
              draggable="false"
            />
            <SofiaIcon v-else :name="kindIcon(entry.kind)" :size="'1.25rem'" />
            <span class="show-thumb-index">{{ index + 1 }}</span>
          </button>
        </footer>

        <div class="show-hints" aria-hidden="true">
          <span v-if="count > 1">← → {{ t('show.hintNavigate') }}</span>
          <span v-if="isImage">+ − 0 {{ t('show.hintZoom') }}</span>
          <span>Esc {{ t('show.hintClose') }}</span>
        </div>
      </div>
    </Transition>
  </Teleport>
</template>

<style scoped>
.show-root {
  position: fixed;
  inset: 0;
  z-index: 2500;
  display: flex;
  flex-direction: column;
  background:
    radial-gradient(circle at 50% 35%, rgba(60, 60, 60, 0.32), transparent 60%),
    #080808;
  color: #f2f0ed;
  outline: none;
  /* Scoped light-on-dark tokens for MarkdownText inside the rendered document pane. */
  --sofia-accent: #d8a97f;
  --sofia-border: rgba(255, 255, 255, 0.16);
  --sofia-border-strong: rgba(255, 255, 255, 0.28);
  --sofia-surface-2: rgba(255, 255, 255, 0.08);
  --sofia-bg: rgba(0, 0, 0, 0.35);
  --sofia-text-muted: rgba(255, 255, 255, 0.68);
}

.show-top {
  position: relative;
  z-index: 3;
  display: flex;
  align-items: center;
  gap: 1rem;
  padding: 0.7rem 1rem;
  background: linear-gradient(to bottom, rgba(0, 0, 0, 0.82), rgba(0, 0, 0, 0.28) 70%, transparent);
}

.show-ident {
  display: flex;
  align-items: center;
  gap: 0.65rem;
  min-width: 0;
  flex: 1;
}

.show-kind {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 2rem;
  height: 2rem;
  flex-shrink: 0;
  border-radius: 999px;
  border: 1px solid rgba(255, 255, 255, 0.16);
  background: rgba(255, 255, 255, 0.08);
  color: #d8c0a8;
}

.show-titles {
  min-width: 0;
}

.show-title {
  font-size: 0.9rem;
  font-weight: 650;
  letter-spacing: 0.01em;
}

.show-caption {
  margin-top: 0.1rem;
  font-size: 0.75rem;
  color: rgba(255, 255, 255, 0.58);
}

.show-position {
  flex-shrink: 0;
  font-size: 0.78rem;
  font-variant-numeric: tabular-nums;
  color: rgba(255, 255, 255, 0.62);
}

.show-actions {
  display: flex;
  align-items: center;
  gap: 0.35rem;
  flex-shrink: 0;
}

.show-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 2.2rem;
  height: 2.2rem;
  padding: 0 0.55rem;
  border-radius: 999px;
  border: 1px solid rgba(255, 255, 255, 0.18);
  background: rgba(255, 255, 255, 0.08);
  color: #f2f0ed;
  font-size: 0.8rem;
  font-weight: 650;
  text-decoration: none;
  cursor: pointer;
  transition: background 0.15s ease, border-color 0.15s ease;
}

.show-btn:hover {
  background: rgba(255, 255, 255, 0.18);
  border-color: rgba(255, 255, 255, 0.32);
}

.show-btn--text {
  padding: 0;
  font-size: 1.05rem;
  font-weight: 500;
}

.show-btn--zoom {
  min-width: 3.4rem;
  font-variant-numeric: tabular-nums;
}

.show-btn--close {
  margin-left: 0.25rem;
  background: rgba(255, 255, 255, 0.14);
}

.show-toggle {
  display: inline-flex;
  align-items: center;
  padding: 0.15rem;
  border-radius: 999px;
  border: 1px solid rgba(255, 255, 255, 0.18);
  background: rgba(255, 255, 255, 0.07);
}

.show-toggle-btn {
  padding: 0.3rem 0.65rem;
  border: 0;
  border-radius: 999px;
  background: transparent;
  color: rgba(255, 255, 255, 0.62);
  font-size: 0.72rem;
  font-weight: 650;
  cursor: pointer;
  transition: background 0.15s ease, color 0.15s ease;
}

.show-toggle-btn:hover {
  color: #fff;
}

.show-toggle-btn--active {
  background: rgba(216, 169, 127, 0.92);
  color: #1a120b;
}

.show-stage {
  position: relative;
  flex: 1;
  min-height: 0;
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 0.5rem 3.75rem 3rem;
}

.show-stage--filmstrip {
  padding-bottom: 6.5rem;
}

.show-media {
  position: relative;
  display: flex;
  align-items: center;
  justify-content: center;
  width: 100%;
  height: 100%;
  min-height: 0;
}

.show-media--image {
  overflow: hidden;
  touch-action: none;
}

.show-image {
  max-width: 100%;
  max-height: 100%;
  object-fit: contain;
  border-radius: 6px;
  box-shadow: 0 24px 80px rgba(0, 0, 0, 0.65);
  user-select: none;
  transition: transform 0.12s ease;
  will-change: transform;
}

.show-image--dragging {
  transition: none;
}

.show-video {
  max-width: 100%;
  max-height: 100%;
  border-radius: 8px;
  background: #000;
  box-shadow: 0 24px 80px rgba(0, 0, 0, 0.65);
}

.show-audio {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 0.75rem;
  padding: 2rem 2.25rem;
  border-radius: 16px;
  border: 1px solid rgba(255, 255, 255, 0.12);
  background: rgba(255, 255, 255, 0.06);
  box-shadow: 0 24px 80px rgba(0, 0, 0, 0.55);
}

.show-audio-art {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 5rem;
  height: 5rem;
  border-radius: 50%;
  background: radial-gradient(circle at 35% 30%, #d8b18f, #7b5237 70%);
  color: rgba(20, 12, 6, 0.72);
}

.show-audio-title {
  font-size: 0.95rem;
  font-weight: 650;
}

.show-audio-caption {
  font-size: 0.78rem;
  color: rgba(255, 255, 255, 0.6);
}

.show-audio audio {
  width: min(28rem, 70vw);
}

.show-document {
  display: flex;
  align-items: stretch;
  justify-content: center;
  width: 100%;
  height: 100%;
  min-height: 0;
}

.show-loading {
  display: flex;
  align-items: center;
  gap: 0.65rem;
  margin: auto;
  color: rgba(255, 255, 255, 0.72);
  font-size: 0.85rem;
}

.show-doc {
  box-sizing: border-box;
  width: min(64rem, 100%);
  height: 100%;
  min-height: 0;
  margin: 0;
  overflow: auto;
  border: 1px solid rgba(255, 255, 255, 0.13);
  border-radius: 12px;
  background: rgba(24, 24, 27, 0.78);
  box-shadow: 0 24px 90px rgba(0, 0, 0, 0.55);
  color: #f0ede8;
  overscroll-behavior: contain;
}

.show-doc--source {
  padding: 1.35rem clamp(1rem, 3vw, 2rem);
  font-size: 0.82rem;
  line-height: 1.65;
  white-space: pre-wrap;
  overflow-wrap: anywhere;
  tab-size: 2;
}

.show-doc--rendered {
  padding: clamp(1.25rem, 3.5vw, 2.75rem) clamp(1.25rem, 4vw, 3.25rem);
  font-size: 0.95rem;
  line-height: 1.7;
}

.show-markdown {
  color: inherit;
}

.show-markdown :deep(a) {
  color: #e0b185;
}

.show-markdown :deep(h1),
.show-markdown :deep(h2),
.show-markdown :deep(h3),
.show-markdown :deep(h4),
.show-markdown :deep(h5),
.show-markdown :deep(h6) {
  color: #fff7ee;
}

.show-markdown :deep(code) {
  color: #f5e6d6;
}

.show-frame {
  width: 100%;
  height: 100%;
  border: 0;
  border-radius: 10px;
  background: #fff;
  box-shadow: 0 24px 90px rgba(0, 0, 0, 0.7);
}

.show-nav {
  position: absolute;
  top: 50%;
  z-index: 2;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 2.8rem;
  height: 2.8rem;
  transform: translateY(-50%);
  border-radius: 999px;
  border: 1px solid rgba(255, 255, 255, 0.18);
  background: rgba(20, 20, 20, 0.55);
  color: #fff;
  cursor: pointer;
  backdrop-filter: blur(4px);
  transition: background 0.15s ease;
}

.show-nav:hover {
  background: rgba(255, 255, 255, 0.2);
}

.show-nav--prev {
  left: 0.75rem;
}

.show-nav--next {
  right: 0.75rem;
}

.show-film {
  position: absolute;
  left: 0;
  right: 0;
  bottom: 0;
  z-index: 3;
  display: flex;
  align-items: center;
  justify-content: center;
  gap: 0.5rem;
  padding: 1.5rem 1rem 1rem;
  overflow-x: auto;
  background: linear-gradient(to top, rgba(0, 0, 0, 0.86), rgba(0, 0, 0, 0.35) 72%, transparent);
}

.show-thumb {
  position: relative;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  flex-shrink: 0;
  width: 5.5rem;
  height: 3.75rem;
  padding: 0;
  overflow: hidden;
  border-radius: 7px;
  border: 2px solid transparent;
  background: rgba(255, 255, 255, 0.08);
  color: rgba(255, 255, 255, 0.8);
  cursor: pointer;
  opacity: 0.62;
  transition: opacity 0.15s ease, border-color 0.15s ease, transform 0.15s ease;
}

.show-thumb:hover {
  opacity: 0.95;
}

.show-thumb--active {
  border-color: #c18a5f;
  opacity: 1;
  transform: translateY(-2px);
}

.show-thumb-img {
  width: 100%;
  height: 100%;
  object-fit: cover;
}

.show-thumb-index {
  position: absolute;
  right: 0.25rem;
  bottom: 0.15rem;
  padding: 0 0.25rem;
  border-radius: 4px;
  background: rgba(0, 0, 0, 0.62);
  font-size: 0.62rem;
  font-variant-numeric: tabular-nums;
}

.show-error {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 0.6rem;
  max-width: 28rem;
  padding: 1.5rem 1.75rem;
  border-radius: 14px;
  border: 1px solid rgba(255, 255, 255, 0.14);
  background: rgba(255, 255, 255, 0.06);
  color: rgba(255, 255, 255, 0.82);
  text-align: center;
}

.show-error p {
  margin: 0;
  font-size: 0.85rem;
  line-height: 1.45;
}

.show-error--overlay {
  position: absolute;
  z-index: 4;
}

.show-error-actions {
  display: flex;
  gap: 0.45rem;
}

.show-pill {
  padding: 0.4rem 0.8rem;
  border-radius: 999px;
  border: 1px solid rgba(255, 255, 255, 0.22);
  background: rgba(255, 255, 255, 0.1);
  color: #fff;
  font-size: 0.76rem;
  font-weight: 650;
  text-decoration: none;
  cursor: pointer;
}

.show-pill:hover {
  background: rgba(255, 255, 255, 0.2);
}

.show-hints {
  position: absolute;
  left: 1rem;
  bottom: 0.7rem;
  z-index: 2;
  display: flex;
  gap: 0.8rem;
  font-size: 0.68rem;
  color: rgba(255, 255, 255, 0.34);
  pointer-events: none;
}

/* With a filmstrip the hints would sit under it. */
.show-root--film .show-hints {
  display: none;
}

.show-fade-enter-active,
.show-fade-leave-active {
  transition: opacity 0.16s ease;
}

.show-fade-enter-from,
.show-fade-leave-to {
  opacity: 0;
}

@media (max-width: 640px) {
  .show-top {
    gap: 0.5rem;
    padding: 0.55rem 0.6rem;
  }

  .show-stage {
    padding-left: 0.6rem;
    padding-right: 0.6rem;
  }

  .show-nav {
    width: 2.3rem;
    height: 2.3rem;
  }

  .show-nav--prev {
    left: 0.25rem;
  }

  .show-nav--next {
    right: 0.25rem;
  }

  .show-hints {
    display: none;
  }

  .show-position,
  .show-btn--text,
  .show-btn--zoom {
    display: none;
  }

  .show-toggle-btn {
    padding: 0.28rem 0.5rem;
    font-size: 0.68rem;
  }
}
</style>
