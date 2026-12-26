<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { MantineProvider } from '@mantine-vue/core'

import AppSidebar from '@/components/AppSidebar.vue'
import BackendGate from '@/components/BackendGate.vue'
import ChatComposer from '@/components/ChatComposer.vue'
import ChatHeader from '@/components/ChatHeader.vue'
import ChatMessages from '@/components/ChatMessages.vue'
import RightPanel from '@/components/RightPanel.vue'
import ShowViewer from '@/components/ShowViewer.vue'
import SofiaIcon from '@/components/SofiaIcon.vue'
import TaskListPanel from '@/components/TaskListPanel.vue'
import { useAppearance } from '@/composables/useAppearance'
import { useHarness } from '@/composables/useHarness'
import { useSettings } from '@/composables/useSettings'
import { useShortcut, useShortcutListener } from '@/composables/useShortcuts'
import { startSessionStatusWatcher } from '@/composables/useSessionStatus'
import { useBackend } from '@/services/sofia'
import { setLocale, useI18n } from '@/i18n'
import { sofiaTheme } from '@/styles/theme'

// Apply accent / font-size / compact-sidebar settings to the document.
useAppearance()

// Keep the UI language in sync with the persisted selection.
const { settings } = useSettings()
watch(() => settings.language, (code) => setLocale(code), { immediate: true })

// Backend gate: the shell renders only once Sofia.Server answers.
const { state: backend } = useBackend()

// Once the backend is ready, load the workspace tree and the model catalog.
const { refreshLiveSessions, refreshModels } = useHarness()
watch(
  () => backend.phase,
  (phase) => {
    if (phase !== 'ready') return
    void refreshModels().then(() => refreshLiveSessions())
    // Live badge watcher (session status snapshot + events).
    startSessionStatusWatcher()
  },
  { immediate: true },
)

const PANEL_OPEN_KEY = 'sofia.rightPanel.openBySession'

function readBoolMap ( key: string, id: string | undefined ): boolean
{
  if ( !id ) return false
  try
  {
    const raw = localStorage.getItem( key )
    const map = raw ? ( JSON.parse( raw ) as Record<string, boolean> ) : {}
    return !!map[ id ]
  } catch { return false }
}
function writeBoolMap ( key: string, id: string | undefined, value: boolean ): void
{
  if ( !id ) return
  try
  {
    const raw = localStorage.getItem( key )
    const map = raw ? ( JSON.parse( raw ) as Record<string, boolean> ) : {}
    map[ id ] = value
    localStorage.setItem( key, JSON.stringify( map ) )
  } catch { /* ignore */ }
}

const showRightPanel = ref(false)

const { activeConversation, addFiles } = useHarness()
const { t } = useI18n()

// Open/closed state for the side panels is per conversation.
watch( () => activeConversation.value?.id, ( id ) =>
{
  showRightPanel.value = readBoolMap( PANEL_OPEN_KEY, id )
}, { immediate: true } )
watch( showRightPanel, ( open ) => writeBoolMap( PANEL_OPEN_KEY, activeConversation.value?.id, open ) )

const TASKS_OPEN_KEY = 'sofia.tasks.openBySession'
function readTaskOpen ( id: string | undefined ): boolean
{
  if ( !id ) return false
  try
  {
    const raw = localStorage.getItem( TASKS_OPEN_KEY )
    const map = raw ? ( JSON.parse( raw ) as Record<string, boolean> ) : {}
    return !!map[ id ]
  } catch
  {
    return false
  }
}
function writeTaskOpen ( id: string | undefined, open: boolean ): void
{
  if ( !id ) return
  try
  {
    const raw = localStorage.getItem( TASKS_OPEN_KEY )
    const map = raw ? ( JSON.parse( raw ) as Record<string, boolean> ) : {}
    map[ id ] = open
    localStorage.setItem( TASKS_OPEN_KEY, JSON.stringify( map ) )
  } catch
  {
    /* ignore */
  }
}

const showTasks = ref(false)

// Open/closed state is per conversation; position stays shared.
watch( () => activeConversation.value?.id, ( id ) =>
{
  showTasks.value = readTaskOpen( id )
}, { immediate: true } )
watch( showTasks, ( open ) => writeTaskOpen( activeConversation.value?.id, open ) )

// Global keyboard shortcuts (rebindable in Settings → Shortcuts).
useShortcutListener()
useShortcut('panel.toggle', () => {
  showRightPanel.value = !showRightPanel.value
})

// --- file drop zone over the chat column -------------------------------------------
// Files dropped anywhere on the chat attach to the composer strip, the same way the
// paperclip picker does. Only drags carrying OS files count, so the sidebar's row
// reordering (text/plain) and text selections never light the overlay up.
const dropDepth = ref( 0 )

function isFileDrag ( event: DragEvent ): boolean
{
  return !!event.dataTransfer && Array.from( event.dataTransfer.types ).includes( 'Files' )
}

function onChatDragEnter ( event: DragEvent ): void
{
  if ( !isFileDrag( event ) ) return
  event.preventDefault()
  dropDepth.value += 1
}

function onChatDragOver ( event: DragEvent ): void
{
  if ( !isFileDrag( event ) ) return
  event.preventDefault()
  if ( event.dataTransfer ) event.dataTransfer.dropEffect = 'copy'
}

function onChatDragLeave ( event: DragEvent ): void
{
  if ( !isFileDrag( event ) ) return
  // Child elements fire their own leave/enter pairs; the depth keeps the overlay steady.
  dropDepth.value = Math.max( 0, dropDepth.value - 1 )
}

function onChatDrop ( event: DragEvent ): void
{
  if ( !isFileDrag( event ) ) return
  event.preventDefault()
  dropDepth.value = 0
  const files = Array.from( event.dataTransfer?.files ?? [] )
  if ( files.length ) addFiles( files )
}

/** A file dropped outside the chat column must not make the browser open it. */
function blockStrayFileDrop ( event: DragEvent ): void
{
  // A drop the chat column already accepted arrives here with its default prevented.
  if ( !isFileDrag( event ) || event.defaultPrevented ) return
  event.preventDefault()
  // Nothing outside the chat accepts the files: show the "not allowed" cursor instead.
  if ( event.type === 'dragover' && event.dataTransfer ) event.dataTransfer.dropEffect = 'none'
}
onMounted( () => {
  window.addEventListener( 'dragover', blockStrayFileDrop )
  window.addEventListener( 'drop', blockStrayFileDrop )
} )
onBeforeUnmount( () => {
  window.removeEventListener( 'dragover', blockStrayFileDrop )
  window.removeEventListener( 'drop', blockStrayFileDrop )
} )
</script>

<template>
  <MantineProvider :theme="sofiaTheme" force-color-scheme="dark">
    <BackendGate v-if="backend.phase !== 'ready'" />
    <div v-else class="app">
      <AppSidebar />
      <main
        class="main"
        @dragenter="onChatDragEnter"
        @dragover="onChatDragOver"
        @dragleave="onChatDragLeave"
        @drop="onChatDrop"
      >
        <ChatHeader
          :panel-open="showRightPanel"
          :tasks-open="showTasks"
          @toggle-panel="showRightPanel = !showRightPanel"
          @toggle-tasks="showTasks = !showTasks"
        />
        <ChatMessages />
        <ChatComposer />
        <TaskListPanel :open="showTasks" @close="showTasks = false" @open="showTasks = true" />
        <div v-if="dropDepth > 0" class="drop-overlay" aria-hidden="true">
          <div class="drop-hint">
            <SofiaIcon name="paperclip" :size="'1rem'" />
            <span>{{ t('composer.dropFiles') }}</span>
          </div>
        </div>
      </main>
      <RightPanel :open="showRightPanel" @close="showRightPanel = false" />
      <ShowViewer />
    </div>
  </MantineProvider>
</template>

<style scoped>
.app {
  display: flex;
  height: 100vh;
  overflow: hidden;
}

.main {
  position: relative;
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  overflow: hidden;
}

/* Shown while a file drag hovers the chat column (drop target in App.vue). */
.drop-overlay {
  position: absolute;
  inset: 0;
  z-index: 30;
  display: flex;
  align-items: center;
  justify-content: center;
  pointer-events: none;
  background: color-mix(in srgb, var(--sofia-bg) 70%, transparent);
  backdrop-filter: blur(2px);
  -webkit-backdrop-filter: blur(2px);
}

.drop-hint {
  display: flex;
  align-items: center;
  gap: 0.5rem;
  padding: 0.7rem 1.1rem;
  color: var(--sofia-text);
  font-size: 0.95rem;
  font-weight: 500;
  background: var(--sofia-surface-2);
  border: 1.5px dashed var(--sofia-primary);
  border-radius: 14px;
  box-shadow: 0 8px 28px rgba(0, 0, 0, 0.35);
}

.drop-hint :deep(svg) {
  color: var(--sofia-primary-strong);
}
</style>
