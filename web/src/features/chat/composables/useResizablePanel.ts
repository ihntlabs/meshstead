import { tryOnScopeDispose, useEventListener, useLocalStorage, useWindowSize } from '@vueuse/core'
import { computed, ref, type Ref } from 'vue'

export interface UseResizablePanelOptions {
  storageKey: string
  minWidth: number
  defaultWidth: number
  maxRatio: number
  keyboardStep?: number
  panelRef: Readonly<Ref<HTMLElement | null>>
}

export function useResizablePanel(options: UseResizablePanelOptions) {
  const {
    storageKey,
    minWidth,
    defaultWidth,
    maxRatio,
    keyboardStep = 32,
    panelRef,
  } = options

  const { width: viewportWidth } = useWindowSize({ initialWidth: 1280 })

  const persistedWidth = useLocalStorage<number | null>(storageKey, null, {
    serializer: {
      read: (raw) => {
        const parsed = Number(raw)
        return Number.isFinite(parsed) && parsed >= minWidth ? parsed : null
      },
      write: (val) => (val === null ? '' : String(val)),
    },
  })

  const liveWidth = ref<number | null>(persistedWidth.value)
  const dragging = ref(false)
  let dragStartX = 0
  let dragStartWidth = defaultWidth

  const maxWidth = computed(() => Math.max(minWidth, Math.floor(viewportWidth.value * maxRatio)))
  const clampWidth = (w: number) => Math.min(maxWidth.value, Math.max(minWidth, Math.round(w)))
  const clampedWidth = computed(() => (liveWidth.value === null ? null : clampWidth(liveWidth.value)))

  function currentWidth(): number {
    if (clampedWidth.value !== null) return clampedWidth.value
    const measured = panelRef.value?.getBoundingClientRect().width ?? 0
    return measured > 0 ? clampWidth(measured) : clampWidth(defaultWidth)
  }

  function onResizeStart(e: PointerEvent) {
    if (e.button !== 0 && e.pointerType === 'mouse') return
    e.preventDefault()
    ;(e.currentTarget as HTMLElement | null)?.setPointerCapture?.(e.pointerId)
    dragStartX = e.clientX
    dragStartWidth = currentWidth()
    dragging.value = true
    document.body.classList.add('select-none')
  }

  function onResizeMove(e: PointerEvent) {
    if (!dragging.value) return
    liveWidth.value = clampWidth(dragStartWidth + (dragStartX - e.clientX))
  }

  function onResizeEnd() {
    if (!dragging.value) return
    dragging.value = false
    document.body.classList.remove('select-none')
    if (clampedWidth.value !== null) persistedWidth.value = clampedWidth.value
  }

  function resetWidth() {
    liveWidth.value = null
    persistedWidth.value = null
  }

  function onResizeKeydown(e: KeyboardEvent) {
    if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return
    e.preventDefault()
    const delta = e.key === 'ArrowLeft' ? keyboardStep : -keyboardStep
    const next = clampWidth(currentWidth() + delta)
    liveWidth.value = next
    persistedWidth.value = next
  }

  useEventListener(window, 'pointermove', onResizeMove)
  useEventListener(window, 'pointerup', onResizeEnd)
  useEventListener(window, 'pointercancel', onResizeEnd)

  tryOnScopeDispose(() => {
    document.body.classList.remove('select-none')
  })

  return {
    minWidth,
    defaultWidth,
    maxWidth,
    clampedWidth,
    dragging,
    onResizeStart,
    onResizeMove,
    onResizeEnd,
    onResizeKeydown,
    resetWidth,
  }
}
