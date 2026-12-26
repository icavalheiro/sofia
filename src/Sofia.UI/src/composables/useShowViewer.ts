import { reactive } from 'vue'

import type { ShowItem } from '@/types'

export interface ShowViewerState
{
  open: boolean
  items: ShowItem[]
  index: number
}

// Module-level singleton, like the other composables: any component can open the
// popup and App.vue renders the single ShowViewer instance.
const viewer = reactive<ShowViewerState>({
  open: false,
  items: [],
  index: 0,
})

function clamp ( index: number ): number
{
  if ( viewer.items.length === 0 ) return 0
  return Math.max( 0, Math.min( viewer.items.length - 1, index ) )
}

export function openShow ( items: ShowItem[], index = 0 ): void
{
  if ( !items.length ) return
  viewer.items = [ ...items ]
  viewer.index = clamp( index )
  viewer.open = true
}

export function closeShow (): void
{
  viewer.open = false
}

export function selectShow ( index: number ): void
{
  viewer.index = clamp( index )
}

export function stepShow ( delta: number ): void
{
  const count = viewer.items.length
  if ( count < 2 ) return
  viewer.index = ( ( viewer.index + delta ) % count + count ) % count
}

export function useShowViewer ()
{
  return { viewer, openShow, closeShow, selectShow, stepShow }
}
