import { useEventListener, useResizeObserver } from '@vueuse/core'
import { nextTick, onBeforeUnmount, onMounted, ref, type Ref, watch } from 'vue'

const NEAR_BOTTOM_PX = 160
const JUMP_SETTLE_TIMEOUT_MS = 650

export interface UseConversationScrollOptions {
  scroller: Readonly<Ref<HTMLElement | null>>
  content: Readonly<Ref<HTMLElement | null>>
  threadId: () => string | null
  loadingThread: () => boolean
  loadingOlder: () => boolean
  hasPendingTarget: () => boolean
  contentSignals: () => readonly unknown[]
}

/**
 * Keeps a conversation scroller pinned to the very bottom on thread entry, thread load completion,
 * and post-load height growth (async notices, memories, images, fonts, or streaming replies), while
 * yielding immediately whenever the reader scrolls away.
 */
export function useConversationScroll(options: UseConversationScrollOptions) {
  const { scroller, content, threadId, loadingThread, loadingOlder, hasPendingTarget, contentSignals } = options

  const pinned = ref(true)
  const away = ref(false)
  let jumpingToBottom = false
  let lastScrollTop = 0
  let jumpTimer: ReturnType<typeof setTimeout> | null = null
  let rafId: number | null = null

  function nearBottom(): boolean {
    const el = scroller.value
    return !el || el.scrollHeight - el.scrollTop - el.clientHeight < NEAR_BOTTOM_PX
  }

  function cancelJump() {
    jumpingToBottom = false
    if (jumpTimer !== null) {
      clearTimeout(jumpTimer)
      jumpTimer = null
    }
  }

  function cancelRaf() {
    if (rafId !== null && typeof cancelAnimationFrame === 'function') {
      cancelAnimationFrame(rafId)
      rafId = null
    }
  }

  function snapToBottom(behavior: ScrollBehavior = 'auto') {
    const el = scroller.value
    if (!el) return
    if (typeof el.scrollTo === 'function') {
      el.scrollTo({ top: el.scrollHeight, behavior })
    } else {
      el.scrollTop = el.scrollHeight
    }
    lastScrollTop = el.scrollTop
    if (behavior === 'auto') {
      away.value = false
    }
  }

  function scheduleSettleSnap() {
    cancelRaf()
    if (typeof requestAnimationFrame !== 'function') return
    rafId = requestAnimationFrame(() => {
      rafId = null
      if (!pinned.value || hasPendingTarget() || loadingThread() || loadingOlder()) return
      const el = scroller.value
      if (el && el.scrollHeight - el.scrollTop - el.clientHeight > 1) {
        snapToBottom('auto')
      }
    })
  }

  function onScroll() {
    const el = scroller.value
    if (!el) return
    const currentTop = el.scrollTop
    const atBottom = nearBottom()

    if (jumpingToBottom) {
      if (currentTop < lastScrollTop - 2) {
        cancelJump()
        pinned.value = false
        away.value = !atBottom
      } else if (atBottom) {
        cancelJump()
        pinned.value = true
        away.value = false
      } else {
        away.value = false
      }
    } else {
      pinned.value = atBottom
      away.value = !atBottom
    }

    lastScrollTop = currentTop
  }

  function jumpToLatest() {
    const el = scroller.value
    if (!el) return
    pinned.value = true
    away.value = false
    jumpingToBottom = true
    lastScrollTop = el.scrollTop
    if (jumpTimer !== null) clearTimeout(jumpTimer)
    jumpTimer = setTimeout(() => {
      jumpTimer = null
      if (!jumpingToBottom) return
      const current = scroller.value
      const shouldTopOff = pinned.value && !hasPendingTarget() && !loadingThread() && !loadingOlder()
      cancelJump()
      if (shouldTopOff && current && current.scrollHeight - current.scrollTop - current.clientHeight > 1) {
        snapToBottom('auto')
      }
      away.value = !nearBottom()
    }, JUMP_SETTLE_TIMEOUT_MS)
    if (typeof el.scrollTo === 'function') {
      el.scrollTo({ top: el.scrollHeight, behavior: 'smooth' })
    } else {
      el.scrollTop = el.scrollHeight
    }
  }

  function unpin() {
    cancelJump()
    cancelRaf()
    pinned.value = false
  }

  useEventListener(scroller, 'wheel', (e: WheelEvent) => {
    if (jumpingToBottom && e.deltaY < 0) cancelJump()
  }, { passive: true })

  useEventListener(scroller, 'touchstart', () => {
    if (jumpingToBottom) cancelJump()
  }, { passive: true })

  useEventListener(scroller, 'scrollend', () => {
    if (!jumpingToBottom) return
    cancelJump()
    const el = scroller.value
    if (pinned.value && !hasPendingTarget() && !loadingThread() && !loadingOlder() && el && el.scrollHeight - el.scrollTop - el.clientHeight > 1) {
      snapToBottom('auto')
    }
    away.value = !nearBottom()
  })

  function handleResize() {
    if (!pinned.value || hasPendingTarget() || loadingThread() || loadingOlder()) {
      if (!jumpingToBottom) away.value = !nearBottom()
      return
    }
    const el = scroller.value
    if (el && el.scrollHeight - el.scrollTop - el.clientHeight > 1) {
      snapToBottom('auto')
    }
  }

  useResizeObserver(content, handleResize)
  useResizeObserver(scroller, handleResize)

  onMounted(() => {
    if (loadingThread() || hasPendingTarget() || !scroller.value) return
    pinned.value = true
    void nextTick(() => {
      if (!pinned.value || hasPendingTarget() || loadingThread()) return
      const el = scroller.value
      if (el && el.scrollHeight > el.clientHeight) {
        snapToBottom('auto')
      }
      scheduleSettleSnap()
    })
  })

  watch(
    [threadId, loadingThread, contentSignals],
    async ([nextThread, nextLoading], old) => {
      const threadChanged = old !== undefined && old[0] !== nextThread
      const loadingFinished = old !== undefined && old[1] === true && !nextLoading
      if (threadChanged) {
        cancelJump()
        pinned.value = true
      }
      if (nextLoading) return
      const instant = threadChanged || loadingFinished
      const follow = instant || pinned.value || nearBottom()
      await nextTick()
      if (loadingThread() || loadingOlder()) return
      if (follow && scroller.value && !hasPendingTarget()) {
        pinned.value = true
        snapToBottom('auto')
        if (instant) scheduleSettleSnap()
      } else if (!jumpingToBottom) {
        away.value = !nearBottom()
      }
    },
  )

  onBeforeUnmount(() => {
    cancelJump()
    cancelRaf()
  })

  return { away, nearBottom, onScroll, jumpToLatest, unpin }
}
