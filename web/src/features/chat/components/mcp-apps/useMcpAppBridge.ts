import { useEventListener, useMutationObserver } from '@vueuse/core'
import { type MaybeRefOrGetter, onBeforeUnmount, type Ref, ref, toValue } from 'vue'
import { ApiError } from '@/shared/api/client'
import { callMcpAppTool } from '../../uiPartsApi'
import { isSafeCardUrl } from '../cards/parseUiCard'
import { readHostStyleVariables, readHostTheme } from './hostStyles'
import type { JsonRpcId, JsonRpcRequest, McpAppConfirmRequest, McpAppPartData } from './types'

const DEFAULT_PROTOCOL_VERSION = '2026-01-26'
const MIN_IFRAME_HEIGHT = 64
const MAX_IFRAME_HEIGHT = 720
const DEFAULT_IFRAME_HEIGHT = 180
const MAX_IN_FLIGHT_TOOL_CALLS = 8
const MAX_MESSAGE_LENGTH = 2000

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function isRpcId(value: unknown): value is JsonRpcId {
  return typeof value === 'string' || (typeof value === 'number' && Number.isFinite(value))
}

function isJsonRpcRequest(value: unknown): value is JsonRpcRequest {
  if (!isRecord(value)) return false
  if (value.jsonrpc !== '2.0' || typeof value.method !== 'string') return false
  if (value.id !== undefined && !isRpcId(value.id)) return false
  return true
}

function parseJsonObject(raw: string | null | undefined): Record<string, unknown> {
  if (!raw) return {}
  try {
    const parsed: unknown = JSON.parse(raw)
    return isRecord(parsed) ? parsed : {}
  } catch {
    return {}
  }
}

function parseOptionalJsonObject(raw: string | null | undefined): Record<string, unknown> | undefined {
  if (!raw) return undefined
  try {
    const parsed: unknown = JSON.parse(raw)
    return isRecord(parsed) ? parsed : undefined
  } catch {
    return undefined
  }
}

function negotiateProtocolVersion(requested: unknown): string {
  if (typeof requested === 'string' && (requested.startsWith('2025-') || requested.startsWith('2026-'))) {
    return requested
  }
  return DEFAULT_PROTOCOL_VERSION
}

function resolveTimeZone(): string {
  try {
    return Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC'
  } catch {
    return 'UTC'
  }
}

export interface UseMcpAppBridgeOptions {
  iframeRef: Readonly<Ref<HTMLIFrameElement | null>>
  threadId: MaybeRefOrGetter<string>
  partId: MaybeRefOrGetter<string>
  data: MaybeRefOrGetter<McpAppPartData>
  onConfirmToolCall: (request: McpAppConfirmRequest) => Promise<boolean>
  onActionPrompt: (text: string, autoSend: boolean) => void
}

/**
 * Implements the SEP-1865 JSON-RPC 2.0 `postMessage` bridge between the Meshstead host
 * and a sandboxed `srcdoc` MCP App iframe.
 */
export function useMcpAppBridge(options: UseMcpAppBridgeOptions) {
  const height = ref(DEFAULT_IFRAME_HEIGHT)
  const initialized = ref(false)

  let inFlightCalls = 0
  let disposed = false
  const controllers = new Set<AbortController>()

  function postToGuest(payload: unknown) {
    if (disposed) return
    const win = options.iframeRef.value?.contentWindow
    if (!win) return
    win.postMessage(payload, '*')
  }

  function sendResult(id: JsonRpcId, result: unknown) {
    postToGuest({ jsonrpc: '2.0', id, result })
  }

  function sendError(id: JsonRpcId, code: number, message: string) {
    postToGuest({ jsonrpc: '2.0', id, error: { code, message } })
  }

  function sendNotification(method: string, params: unknown) {
    postToGuest({ jsonrpc: '2.0', method, params })
  }

  function buildHostContext() {
    const d = toValue(options.data)
    return {
      theme: readHostTheme(),
      platform: 'web',
      displayMode: 'inline',
      availableDisplayModes: ['inline'],
      locale: typeof navigator !== 'undefined' && navigator.language ? navigator.language : 'en-US',
      timeZone: resolveTimeZone(),
      containerDimensions: { maxHeight: 680 },
      styles: { variables: readHostStyleVariables() },
      toolInfo: { tool: { name: d.remoteToolName } },
    }
  }

  function handleInitialized() {
    const d = toValue(options.data)
    initialized.value = true
    sendNotification('ui/notifications/tool-input', {
      arguments: parseJsonObject(d.toolInputJson),
    })

    const structuredContent = parseOptionalJsonObject(d.structuredContentJson)
    sendNotification('ui/notifications/tool-result', {
      content: d.toolResultText != null ? [{ type: 'text', text: d.toolResultText }] : [],
      ...(structuredContent !== undefined ? { structuredContent } : {}),
      isError: d.isError,
    })
  }

  function handleSizeChanged(params: unknown) {
    if (!isRecord(params) || typeof params.height !== 'number' || !Number.isFinite(params.height)) return
    height.value = Math.min(MAX_IFRAME_HEIGHT, Math.max(MIN_IFRAME_HEIGHT, Math.round(params.height)))
  }

  async function handleToolCall(id: JsonRpcId, params: unknown) {
    if (!isRecord(params) || typeof params.name !== 'string' || !params.name.trim()) {
      sendError(id, -32602, 'Invalid params: tool name is required')
      return
    }
    const toolName = params.name.trim()
    const args = isRecord(params.arguments) ? params.arguments : {}

    if (inFlightCalls >= MAX_IN_FLIGHT_TOOL_CALLS) {
      sendError(id, -32002, 'Too many concurrent tool calls')
      return
    }

    const controller = new AbortController()
    controllers.add(controller)
    inFlightCalls++

    try {
      const threadId = toValue(options.threadId)
      const partId = toValue(options.partId)
      const d = toValue(options.data)

      let response = await callMcpAppTool(
        threadId,
        partId,
        { toolName, arguments: args, confirmed: false },
        controller.signal,
      )
      if (disposed || controller.signal.aborted) return

      if (response.status === 'confirmation_required' || response.requiresConfirmation) {
        const confirmed = await options.onConfirmToolCall({
          serverName: d.serverName,
          toolName,
          arguments: args,
          toolEffect: response.toolEffect,
          reason: response.confirmationReason,
          untrusted: d.untrusted,
        })
        if (disposed || controller.signal.aborted) return
        if (!confirmed) {
          sendError(id, -32001, 'User declined tool call')
          return
        }

        response = await callMcpAppTool(
          threadId,
          partId,
          { toolName, arguments: args, confirmed: true },
          controller.signal,
        )
        if (disposed || controller.signal.aborted) return
      }

      sendResult(id, {
        content: response.content,
        ...(response.structuredContent != null ? { structuredContent: response.structuredContent } : {}),
        isError: response.isError,
      })
    } catch (err) {
      if (disposed || controller.signal.aborted) return
      const message = err instanceof ApiError ? err.message : 'Tool call failed'
      sendError(id, -32000, message)
    } finally {
      inFlightCalls = Math.max(0, inFlightCalls - 1)
      controllers.delete(controller)
    }
  }

  function handleOpenLink(id: JsonRpcId, params: unknown) {
    if (!isRecord(params) || typeof params.url !== 'string' || !isSafeCardUrl(params.url)) {
      sendResult(id, { isError: true })
      return
    }
    window.open(params.url, '_blank', 'noopener,noreferrer')
    sendResult(id, {})
  }

  function handleUiMessage(id: JsonRpcId, params: unknown) {
    if (!isRecord(params) || params.role !== 'user' || !Array.isArray(params.content)) {
      sendResult(id, { isError: true })
      return
    }
    const textParts: string[] = []
    for (const block of params.content) {
      if (isRecord(block) && block.type === 'text' && typeof block.text === 'string') {
        textParts.push(block.text)
      }
    }
    const text = textParts.join('\n').trim()
    if (!text || text.length > MAX_MESSAGE_LENGTH) {
      sendResult(id, { isError: true })
      return
    }

    const d = toValue(options.data)
    options.onActionPrompt(text, !d.untrusted)
    sendResult(id, {})
  }

  function onMessage(event: MessageEvent) {
    const win = options.iframeRef.value?.contentWindow
    if (!win || event.source !== win) return
    if (!isJsonRpcRequest(event.data)) return

    const { id, method, params } = event.data

    if (method === 'ui/notifications/initialized') {
      handleInitialized()
      return
    }
    if (method === 'ui/notifications/size-changed') {
      handleSizeChanged(params)
      return
    }
    if (method === 'notifications/message' || method === 'logging/message') {
      return
    }

    if (id === undefined) return

    switch (method) {
      case 'ui/initialize': {
        const requestedVersion = isRecord(params) ? params.protocolVersion : undefined
        sendResult(id, {
          protocolVersion: negotiateProtocolVersion(requestedVersion),
          hostInfo: { name: 'Meshstead', version: '1.0.0' },
          hostCapabilities: {
            openLinks: {},
            serverTools: {},
            message: { text: {} },
            logging: {},
          },
          hostContext: buildHostContext(),
        })
        return
      }
      case 'ping': {
        sendResult(id, {})
        return
      }
      case 'tools/call': {
        void handleToolCall(id, params)
        return
      }
      case 'ui/open-link': {
        handleOpenLink(id, params)
        return
      }
      case 'ui/message': {
        handleUiMessage(id, params)
        return
      }
      default: {
        sendError(id, -32601, `Method not found: ${method}`)
      }
    }
  }

  useEventListener(window, 'message', onMessage)

  if (typeof document !== 'undefined') {
    useMutationObserver(
      document.documentElement,
      () => {
        if (!initialized.value || disposed) return
        sendNotification('ui/notifications/host-context-changed', {
          theme: readHostTheme(),
          styles: { variables: readHostStyleVariables() },
        })
      },
      { attributes: true, attributeFilter: ['data-color-mode', 'data-theme', 'class'] },
    )
  }

  function reset() {
    for (const controller of controllers) controller.abort()
    controllers.clear()
    inFlightCalls = 0
    initialized.value = false
    height.value = DEFAULT_IFRAME_HEIGHT
  }

  onBeforeUnmount(() => {
    disposed = true
    for (const controller of controllers) controller.abort()
    controllers.clear()
  })

  return {
    height,
    initialized,
    reset,
  }
}
