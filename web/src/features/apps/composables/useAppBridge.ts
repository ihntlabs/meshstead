import { useEventListener, useMutationObserver } from '@vueuse/core'
import { type MaybeRefOrGetter, onBeforeUnmount, type Ref, toValue } from 'vue'
import { toast } from 'vue-sonner'
import { readHostStyleVariables, readHostTheme } from '@/features/chat/components/mcp-apps/hostStyles'
import { ApiError } from '@/shared/api/client'
import { deleteAppStateEntry, getAppState, putAppStateEntry } from '../api'
import {
  APP_STATE_KEY_RE,
  MAX_APP_STATE_VALUE_BYTES,
  MESHSTEAD_APP_CHANNEL,
} from '../lib/appSdkShim'

const MAX_IN_FLIGHT_REQUESTS = 16
const MAX_TOAST_LENGTH = 240
const MAX_PROMPT_LENGTH = 2000

const textEncoder = new TextEncoder()

interface BridgeRequestMessage {
  channel: string
  type: 'request'
  id: string
  action: string
  payload?: unknown
}

interface BridgeNotifyMessage {
  channel: string
  type: 'notify'
  action: string
  payload?: unknown
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function isBridgeMessage(value: unknown): value is BridgeRequestMessage | BridgeNotifyMessage {
  if (!isRecord(value)) return false
  if (value.channel !== MESHSTEAD_APP_CHANNEL) return false
  if (typeof value.action !== 'string') return false
  if (value.type === 'request') return typeof value.id === 'string' && value.id.length > 0 && value.id.length <= 64
  if (value.type === 'notify') return true
  return false
}

function validateStorageKey(raw: unknown): string | null {
  if (typeof raw !== 'string') return null
  return APP_STATE_KEY_RE.test(raw) ? raw : null
}

function validateJsonValue(value: unknown): { ok: true; value: unknown } | { ok: false; error: string } {
  if (value === undefined) {
    return { ok: false, error: 'Value cannot be undefined.' }
  }
  let serialized: string
  try {
    serialized = JSON.stringify(value)
  } catch {
    return { ok: false, error: 'Value must be JSON-serializable.' }
  }
  if (serialized === undefined) {
    return { ok: false, error: 'Value must be JSON-serializable.' }
  }
  const bytes = textEncoder.encode(serialized).byteLength
  if (bytes > MAX_APP_STATE_VALUE_BYTES) {
    return { ok: false, error: `Value exceeds ${MAX_APP_STATE_VALUE_BYTES} bytes.` }
  }
  return { ok: true, value: JSON.parse(serialized) }
}

function errorMessageOf(err: unknown): string {
  if (err instanceof ApiError) return err.message
  if (err instanceof Error && err.message) return err.message
  return 'Storage request failed.'
}

export interface UseAppBridgeOptions {
  iframeRef: Readonly<Ref<HTMLIFrameElement | null>>
  appId: MaybeRefOrGetter<string>
  onOpenChat: (prompt: string) => void
  onStateMutated?: (entries: Record<string, unknown>) => void
}

/**
 * Handles sandboxed `window.meshstead` postMessage traffic for a running Meshstead App.
 * Strictly checks `event.source === iframeRef.value?.contentWindow` before acting on any message.
 */
export function useAppBridge(options: UseAppBridgeOptions) {
  let disposed = false
  let inFlight = 0
  let cacheLoaded = false
  let stateCache: Record<string, unknown> = {}

  function postToGuest(message: Record<string, unknown>) {
    if (disposed) return
    const win = options.iframeRef.value?.contentWindow
    if (!win) return
    win.postMessage({ channel: MESHSTEAD_APP_CHANNEL, ...message }, '*')
  }

  function sendResponse(id: string, ok: true, result: unknown): void
  function sendResponse(id: string, ok: false, error: string): void
  function sendResponse(id: string, ok: boolean, value: unknown) {
    if (ok) {
      postToGuest({ type: 'response', id, ok: true, result: value })
    } else {
      postToGuest({ type: 'response', id, ok: false, error: value })
    }
  }

  function hydrateState(entries: Record<string, unknown>) {
    stateCache = { ...entries }
    cacheLoaded = true
  }

  async function ensureState(appId: string): Promise<Record<string, unknown>> {
    if (!cacheLoaded) {
      const res = await getAppState(appId)
      stateCache = { ...(res.entries ?? {}) }
      cacheLoaded = true
    }
    return stateCache
  }

  async function handleRequest(msg: BridgeRequestMessage) {
    const appId = toValue(options.appId)
    if (!appId) {
      sendResponse(msg.id, false, 'No active app.')
      return
    }
    if (inFlight >= MAX_IN_FLIGHT_REQUESTS) {
      sendResponse(msg.id, false, 'Too many concurrent storage requests.')
      return
    }

    const payload = isRecord(msg.payload) ? msg.payload : {}
    inFlight += 1
    try {
      switch (msg.action) {
        case 'storage.get': {
          const key = validateStorageKey(payload.key)
          if (!key) {
            sendResponse(msg.id, false, 'Invalid storage key.')
            return
          }
          const entries = await ensureState(appId)
          sendResponse(msg.id, true, Object.prototype.hasOwnProperty.call(entries, key) ? entries[key] : null)
          return
        }
        case 'storage.list': {
          const res = await getAppState(appId)
          hydrateState(res.entries ?? {})
          sendResponse(msg.id, true, { ...stateCache })
          return
        }
        case 'storage.set': {
          const key = validateStorageKey(payload.key)
          if (!key) {
            sendResponse(msg.id, false, 'Invalid storage key.')
            return
          }
          const validated = validateJsonValue(payload.value)
          if (!validated.ok) {
            sendResponse(msg.id, false, validated.error)
            return
          }
          await putAppStateEntry(appId, key, validated.value)
          stateCache = { ...stateCache, [key]: validated.value }
          cacheLoaded = true
          options.onStateMutated?.({ ...stateCache })
          sendResponse(msg.id, true, null)
          return
        }
        case 'storage.delete': {
          const key = validateStorageKey(payload.key)
          if (!key) {
            sendResponse(msg.id, false, 'Invalid storage key.')
            return
          }
          await deleteAppStateEntry(appId, key)
          const next = { ...stateCache }
          delete next[key]
          stateCache = next
          cacheLoaded = true
          options.onStateMutated?.({ ...stateCache })
          sendResponse(msg.id, true, null)
          return
        }
        default: {
          sendResponse(msg.id, false, `Unsupported action: ${msg.action}`)
        }
      }
    } catch (err) {
      sendResponse(msg.id, false, errorMessageOf(err))
    } finally {
      inFlight -= 1
    }
  }

  function handleNotify(msg: BridgeNotifyMessage) {
    const payload = isRecord(msg.payload) ? msg.payload : {}
    if (msg.action === 'toast') {
      const message = typeof payload.message === 'string' ? payload.message.trim().slice(0, MAX_TOAST_LENGTH) : ''
      if (!message) return
      const kind = typeof payload.kind === 'string' ? payload.kind : 'info'
      if (kind === 'success') toast.success(message)
      else if (kind === 'error') toast.error(message)
      else if (kind === 'warning') toast.warning(message)
      else toast.info(message)
      return
    }
    if (msg.action === 'openChat') {
      const prompt = typeof payload.prompt === 'string' ? payload.prompt.trim().slice(0, MAX_PROMPT_LENGTH) : ''
      if (!prompt) return
      options.onOpenChat(prompt)
    }
  }

  function onMessage(event: MessageEvent) {
    const win = options.iframeRef.value?.contentWindow
    if (!win || event.source !== win) return
    if (!isBridgeMessage(event.data)) return

    if (event.data.type === 'request') {
      void handleRequest(event.data)
    } else {
      handleNotify(event.data)
    }
  }

  function pushTheme() {
    postToGuest({
      type: 'theme-change',
      theme: readHostTheme(),
      styleVars: readHostStyleVariables(),
    })
  }

  useEventListener(window, 'message', onMessage)

  if (typeof document !== 'undefined') {
    useMutationObserver(
      document.documentElement,
      () => {
        if (disposed) return
        pushTheme()
      },
      { attributes: true, attributeFilter: ['data-color-mode', 'data-theme', 'class'] },
    )
  }

  function reset(entries?: Record<string, unknown>) {
    inFlight = 0
    if (entries) {
      hydrateState(entries)
    } else {
      stateCache = {}
      cacheLoaded = false
    }
  }

  onBeforeUnmount(() => {
    disposed = true
  })

  return {
    hydrateState,
    pushTheme,
    reset,
  }
}
