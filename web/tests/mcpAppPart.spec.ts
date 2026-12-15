import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { nextTick } from 'vue'
import TurnFiles from '@/features/chat/components/TurnFiles.vue'
import McpAppPart from '@/features/chat/components/mcp-apps/McpAppPart.vue'
import { buildMcpAppCsp, injectCspIntoSrcdoc, sanitizeCspOrigin } from '@/features/chat/components/mcp-apps/csp'
import { readHostStyleVariables } from '@/features/chat/components/mcp-apps/hostStyles'
import type { McpAppPartData, McpAppResourceResponse } from '@/features/chat/components/mcp-apps/types'
import type { TurnPart } from '@/features/chat/types'
import { flush, stubApi } from './helpers'

function makeAppData(overrides: Partial<McpAppPartData> = {}): McpAppPartData {
  return {
    serverId: 'srv-1',
    serverSlug: 'weather',
    serverName: 'Weather MCP',
    remoteToolName: 'forecast_widget',
    resourceUri: 'ui://weather/forecast',
    title: '7-Day Forecast',
    artifactId: 'art-1',
    mimeType: 'text/html;profile=mcp-app',
    csp: {
      connectDomains: ['https://api.weather.example'],
      resourceDomains: ['https://cdn.weather.example'],
    },
    clipboardWrite: true,
    prefersBorder: true,
    toolInputJson: JSON.stringify({ city: 'Knoxville' }),
    toolResultText: 'Sunny, 72F',
    structuredContentJson: JSON.stringify({ tempF: 72, condition: 'sunny' }),
    isError: false,
    untrusted: false,
    ...overrides,
  }
}

function makeResource(overrides: Partial<McpAppResourceResponse> = {}): McpAppResourceResponse {
  return {
    html: '<!doctype html><html><head><title>Forecast</title></head><body><h1>72F</h1></body></html>',
    mimeType: 'text/html;profile=mcp-app',
    csp: {
      connectDomains: ['https://api.weather.example'],
      resourceDomains: ['https://cdn.weather.example'],
    },
    clipboardWrite: true,
    prefersBorder: true,
    serverName: 'Weather MCP',
    untrusted: false,
    ...overrides,
  }
}

function makeAppTurnPart(data: unknown, kindVersion = 1, summary = 'MCP App summary'): TurnPart {
  return {
    threadId: 't1',
    turnId: 'u1',
    seq: 2,
    at: '2026-12-15T12:01:00Z',
    part: {
      partId: 'ma-0123456789abcdef',
      kind: 'mcp-app',
      kindVersion,
      callId: 'c2',
      summary,
      data,
    },
  }
}

function attachFakeGuest(iframe: HTMLIFrameElement) {
  const posted: Array<{ data: unknown; targetOrigin: string }> = []
  const fakeWindow = {
    postMessage: vi.fn((data: unknown, targetOrigin: string) => {
      posted.push({ data, targetOrigin })
    }),
  } as unknown as Window

  Object.defineProperty(iframe, 'contentWindow', {
    value: fakeWindow,
    configurable: true,
  })

  function sendFromGuest(payload: unknown, source: MessageEventSource | null = fakeWindow) {
    window.dispatchEvent(new MessageEvent('message', { data: payload, origin: 'null', source }))
  }

  return { fakeWindow, posted, sendFromGuest }
}

afterEach(() => {
  document.documentElement.removeAttribute('data-color-mode')
  document.documentElement.removeAttribute('data-theme')
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

describe('MCP App CSP sanitization and char-0 injection', () => {
  it('prepends CSP meta tag at char 0 defeating pre-head script and commented head tricks', () => {
    const preHeadAttack = '<script>fetch("https://evil.example")</script><!--<head>--><body>hi</body>'
    const injected = injectCspIntoSrcdoc(preHeadAttack, { connectDomains: ['https://api.example.com'] }, false)

    expect(injected.startsWith('<!doctype html><meta http-equiv="Content-Security-Policy" content="')).toBe(true)
    const metaEnd = injected.indexOf('>')
    const secondTagEnd = injected.indexOf('>', metaEnd + 1)
    const scriptIdx = injected.indexOf('<script>')
    expect(secondTagEnd).toBeGreaterThan(metaEnd)
    expect(scriptIdx).toBeGreaterThan(secondTagEnd)

    // Leading doctype is stripped instead of duplicated.
    const withDoctype = '<!DOCTYPE html>\n<html><body>ok</body></html>'
    const injected2 = injectCspIntoSrcdoc(withDoctype, null, false)
    expect(injected2.match(/<!doctype html>/gi)).toHaveLength(1)
  })

  it('emits standard SEP-1865 McpUiStyleVariableKey host style variables', () => {
    const root = document.documentElement
    root.style.setProperty('--primary', '#2e6b4e')
    root.style.setProperty('--primary-foreground', '#f6fbf7')
    root.style.setProperty('--ring', '#2e6b4e')
    root.style.setProperty('--status-info', '#1f5f8b')
    root.style.setProperty('--status-success', '#1f7a4c')
    root.style.setProperty('--status-warning', '#9a5a12')
    root.style.setProperty('--destructive', '#b0372b')

    try {
      const vars = readHostStyleVariables()
      expect(vars['--color-background-inverse']).toBe('#2e6b4e')
      expect(vars['--color-text-inverse']).toBe('#f6fbf7')
      expect(vars['--color-ring-primary']).toBe('#2e6b4e')
      expect(vars['--color-text-info']).toBe('#1f5f8b')
      expect(vars['--color-text-success']).toBe('#1f7a4c')
      expect(vars['--color-text-warning']).toBe('#9a5a12')
      expect(vars['--color-text-danger']).toBe('#b0372b')
      expect(vars['--color-border-danger']).toBe('#b0372b')
      expect(vars['--color-ring-danger']).toBe('#b0372b')
      expect(vars['--color-accent-primary']).toBeUndefined()
      expect(vars['--color-status-info']).toBeUndefined()
    } finally {
      for (const prop of ['--primary', '--primary-foreground', '--ring', '--status-info', '--status-success', '--status-warning', '--destructive']) {
        root.style.removeProperty(prop)
      }
    }
  })

  it('sanitizes CSP origins, rejecting RFC1918, loopback, paths, wildcards, directives, and schemes', () => {
    expect(sanitizeCspOrigin('https://cdn.example.com', false)).toBe('https://cdn.example.com')
    expect(sanitizeCspOrigin('https://*.example.com:8443', false)).toBe('https://*.example.com:8443')
    expect(sanitizeCspOrigin('wss://stream.example.com', false)).toBe('wss://stream.example.com')

    // Localhost only allowed when host itself is localhost
    expect(sanitizeCspOrigin('http://localhost:3000', true)).toBe('http://localhost:3000')
    expect(sanitizeCspOrigin('ws://localhost:8080', true)).toBe('ws://localhost:8080')
    expect(sanitizeCspOrigin('http://localhost:3000', false)).toBeNull()

    // Rejected private/loopback IPs, paths, wildcards, directives, injections
    const rejected = [
      'https://10.0.0.1',
      'https://172.16.0.5',
      'https://192.168.1.10',
      'https://127.0.0.1',
      'https://169.254.169.254',
      'https://[::1]',
      'https://example.com/path',
      'https://example.com?a=1',
      'https://user:pass@example.com',
      '*',
      'https://*',
      'https://*.com',
      "'self'",
      'data:',
      'blob:',
      "https://example.com; script-src 'unsafe-eval'",
      'http://example.com',
      'https://foo.local',
      'https://foo.localhost',
    ]
    for (const bad of rejected) {
      expect(sanitizeCspOrigin(bad, false), `should reject ${bad}`).toBeNull()
    }

    const policy = buildMcpAppCsp(
      {
        connectDomains: ['https://api.example.com', 'https://192.168.1.1', 'https://evil.com/path'],
        resourceDomains: ['https://cdn.example.com', '*'],
      },
      false,
    )
    expect(policy).toContain("default-src 'none'")
    expect(policy).toContain('connect-src https://api.example.com')
    expect(policy).not.toContain('192.168.1.1')
    expect(policy).not.toContain('evil.com')
    expect(policy).toContain("script-src 'unsafe-inline' https://cdn.example.com")
    expect(policy).toContain("frame-src 'none'")
    expect(policy).toContain("base-uri 'none'")
    expect(policy).toContain("form-action 'none'")
    expect(policy).toContain("object-src 'none'")
  })
})

describe('McpAppPart', () => {
  it('shows click-to-load shield for untrusted servers and omits clipboard-write permission', async () => {
    const stub = stubApi({
      'GET /api/threads/t1/mcp-apps/ma-1/resource': {
        status: 200,
        body: makeResource({ untrusted: true, clipboardWrite: true }),
      },
    })

    const w = mount(McpAppPart, {
      props: { threadId: 't1', partId: 'ma-1', data: makeAppData({ untrusted: true, clipboardWrite: true }) },
    })
    await flush()

    expect(w.find('[data-mcp-app-shield]').exists()).toBe(true)
    expect(w.find('iframe').exists()).toBe(false)
    expect(stub.calls).toEqual([])

    await w.get('[data-mcp-app-load]').trigger('click')
    await flush()

    expect(stub.calls).toEqual(['GET /api/threads/t1/mcp-apps/ma-1/resource'])
    const iframe = w.get('iframe[data-mcp-app-frame]')
    expect(iframe.attributes('sandbox')).toBe('allow-scripts')
    expect(iframe.attributes('referrerpolicy')).toBe('no-referrer')
    expect(iframe.attributes('allow')).toBe('')
    expect(iframe.attributes('srcdoc')?.startsWith('<!doctype html><meta http-equiv="Content-Security-Policy"')).toBe(true)
  })

  it('completes SEP-1865 handshake, ping, tool-input/tool-result push, size clamping, theme sync, and source guard', async () => {
    stubApi({
      'GET /api/threads/t1/mcp-apps/ma-1/resource': { status: 200, body: makeResource() },
    })

    const w = mount(McpAppPart, {
      props: { threadId: 't1', partId: 'ma-1', data: makeAppData() },
      attachTo: document.body,
    })
    await flush()

    const iframeEl = w.get('iframe[data-mcp-app-frame]').element as HTMLIFrameElement
    expect(iframeEl.getAttribute('allow')).toBe('clipboard-write')
    expect(iframeEl.style.height).toBe('180px')

    const { posted, sendFromGuest } = attachFakeGuest(iframeEl)

    // Cross-iframe spoofing guard: message from another source must be ignored.
    const otherSource = { postMessage: vi.fn() } as unknown as Window
    sendFromGuest({ jsonrpc: '2.0', id: 99, method: 'ping' }, otherSource)
    expect(posted).toHaveLength(0)

    // ui/initialize
    sendFromGuest({
      jsonrpc: '2.0',
      id: 1,
      method: 'ui/initialize',
      params: { protocolVersion: '2026-01-26', appInfo: { name: 'forecast', version: '1.0' } },
    })
    expect(posted).toHaveLength(1)
    const initReply = posted[0]!.data as {
      jsonrpc: string
      id: number
      result: {
        protocolVersion: string
        hostCapabilities: Record<string, unknown>
        hostContext: { toolInfo: { tool: { name: string } }; theme: string; containerDimensions: { maxHeight: number } }
      }
    }
    expect(initReply.id).toBe(1)
    expect(initReply.result.protocolVersion).toBe('2026-01-26')
    expect(initReply.result.hostCapabilities).toEqual({
      openLinks: {},
      serverTools: {},
      message: { text: {} },
      logging: {},
    })
    expect(initReply.result.hostContext.toolInfo.tool.name).toBe('forecast_widget')
    expect(initReply.result.hostContext.containerDimensions.maxHeight).toBe(680)

    // ping
    sendFromGuest({ jsonrpc: '2.0', id: 2, method: 'ping' })
    expect(posted[1]!.data).toEqual({ jsonrpc: '2.0', id: 2, result: {} })

    // ui/notifications/initialized -> pushes tool-input and tool-result
    sendFromGuest({ jsonrpc: '2.0', method: 'ui/notifications/initialized' })
    expect(posted[2]!.data).toEqual({
      jsonrpc: '2.0',
      method: 'ui/notifications/tool-input',
      params: { arguments: { city: 'Knoxville' } },
    })
    expect(posted[3]!.data).toEqual({
      jsonrpc: '2.0',
      method: 'ui/notifications/tool-result',
      params: {
        content: [{ type: 'text', text: 'Sunny, 72F' }],
        structuredContent: { tempF: 72, condition: 'sunny' },
        isError: false,
      },
    })

    // ui/notifications/size-changed clamping [64, 720]
    sendFromGuest({ jsonrpc: '2.0', method: 'ui/notifications/size-changed', params: { height: 20 } })
    await nextTick()
    expect(iframeEl.style.height).toBe('64px')

    sendFromGuest({ jsonrpc: '2.0', method: 'ui/notifications/size-changed', params: { height: 2000 } })
    await nextTick()
    expect(iframeEl.style.height).toBe('720px')

    sendFromGuest({ jsonrpc: '2.0', method: 'ui/notifications/size-changed', params: { height: 340 } })
    await nextTick()
    expect(iframeEl.style.height).toBe('340px')

    // Live theme change pushes ui/notifications/host-context-changed
    document.documentElement.dataset.colorMode = 'dark'
    await flush()
    const contextChanged = posted.find(
      (p) => (p.data as { method?: string }).method === 'ui/notifications/host-context-changed',
    )
    expect(contextChanged).toBeDefined()
    expect((contextChanged!.data as { params: { theme: string } }).params.theme).toBe('dark')

    w.unmount()
  })

  it('proxies read-only tools/call directly and gates confirmation_required via McpAppConfirmDialog', async () => {
    const callBodies: Array<{ toolName: string; arguments: Record<string, unknown>; confirmed: boolean }> = []
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
      if (url.pathname === '/api/threads/t1/mcp-apps/ma-1/resource') {
        return new Response(JSON.stringify(makeResource()), { status: 200, headers: { 'Content-Type': 'application/json' } })
      }
      if (url.pathname === '/api/threads/t1/mcp-apps/ma-1/call') {
        const body = JSON.parse(String(init?.body)) as { toolName: string; arguments: Record<string, unknown>; confirmed: boolean }
        callBodies.push(body)

        if (body.toolName === 'get_hourly') {
          return new Response(
            JSON.stringify({
              status: 'completed',
              requiresConfirmation: false,
              isError: false,
              content: [{ type: 'text', text: '1pm: 72F' }],
            }),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          )
        }

        if (!body.confirmed) {
          return new Response(
            JSON.stringify({
              status: 'confirmation_required',
              requiresConfirmation: true,
              confirmationReason: 'Modifies saved alert threshold',
              toolEffect: 'Write',
              isError: false,
              content: [],
            }),
            { status: 200, headers: { 'Content-Type': 'application/json' } },
          )
        }

        return new Response(
          JSON.stringify({
            status: 'completed',
            requiresConfirmation: false,
            isError: false,
            content: [{ type: 'text', text: 'Alert updated' }],
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        )
      }
      throw new Error(`unexpected fetch: ${url.pathname}`)
    })
    vi.stubGlobal('fetch', fetchMock)

    const w = mount(McpAppPart, {
      props: { threadId: 't1', partId: 'ma-1', data: makeAppData() },
      attachTo: document.body,
    })
    await flush()

    const iframeEl = w.get('iframe[data-mcp-app-frame]').element as HTMLIFrameElement
    const { posted, sendFromGuest } = attachFakeGuest(iframeEl)

    // 1. Read-only call completes without dialog
    sendFromGuest({ jsonrpc: '2.0', id: 10, method: 'tools/call', params: { name: 'get_hourly', arguments: { day: 'today' } } })
    await flush()

    expect(callBodies).toEqual([{ toolName: 'get_hourly', arguments: { day: 'today' }, confirmed: false }])
    expect(document.querySelector('[data-mcp-confirm-dialog]')).toBeNull()
    expect(posted[0]!.data).toEqual({
      jsonrpc: '2.0',
      id: 10,
      result: { content: [{ type: 'text', text: '1pm: 72F' }], isError: false },
    })

    // 2. Write call requires confirmation -> approve via McpAppConfirmDialog
    sendFromGuest({ jsonrpc: '2.0', id: 11, method: 'tools/call', params: { name: 'set_alert', arguments: { threshold: 90 } } })
    await flush()

    const dialog = document.querySelector('[data-mcp-confirm-dialog]')
    expect(dialog).not.toBeNull()
    expect(dialog!.textContent).toContain('Weather MCP')
    expect(dialog!.textContent).toContain('set_alert')
    expect(dialog!.textContent).toContain('Write')
    expect(dialog!.textContent).toContain('"threshold": 90')

    const approveBtn = dialog!.querySelector<HTMLButtonElement>('[data-mcp-confirm-approve]')!
    approveBtn.click()
    await flush()

    expect(callBodies).toHaveLength(3)
    expect(callBodies[1]).toEqual({ toolName: 'set_alert', arguments: { threshold: 90 }, confirmed: false })
    expect(callBodies[2]).toEqual({ toolName: 'set_alert', arguments: { threshold: 90 }, confirmed: true })
    expect(posted[1]!.data).toEqual({
      jsonrpc: '2.0',
      id: 11,
      result: { content: [{ type: 'text', text: 'Alert updated' }], isError: false },
    })

    // 3. Write call declined -> returns JSON-RPC error -32001 and does NOT re-call API
    sendFromGuest({ jsonrpc: '2.0', id: 12, method: 'tools/call', params: { name: 'set_alert', arguments: { threshold: 10 } } })
    await flush()

    const cancelBtn = document.querySelector<HTMLButtonElement>('[data-mcp-confirm-cancel]')!
    cancelBtn.click()
    await flush()

    expect(callBodies).toHaveLength(4)
    expect(posted[2]!.data).toMatchObject({
      jsonrpc: '2.0',
      id: 12,
      error: { code: -32001 },
    })

    w.unmount()
  })

  it('validates ui/open-link and ui/message requests', async () => {
    stubApi({
      'GET /api/threads/t1/mcp-apps/ma-1/resource': { status: 200, body: makeResource() },
    })
    const openSpy = vi.spyOn(window, 'open').mockImplementation(() => null)

    const w = mount(McpAppPart, {
      props: { threadId: 't1', partId: 'ma-1', data: makeAppData({ untrusted: false }) },
      attachTo: document.body,
    })
    await flush()

    const iframeEl = w.get('iframe[data-mcp-app-frame]').element as HTMLIFrameElement
    const { posted, sendFromGuest } = attachFakeGuest(iframeEl)

    // Safe link opens with noopener,noreferrer
    sendFromGuest({ jsonrpc: '2.0', id: 20, method: 'ui/open-link', params: { url: 'https://weather.example/radar' } })
    expect(openSpy).toHaveBeenCalledWith('https://weather.example/radar', '_blank', 'noopener,noreferrer')
    expect(posted[0]!.data).toEqual({ jsonrpc: '2.0', id: 20, result: {} })

    // Unsafe links rejected
    sendFromGuest({ jsonrpc: '2.0', id: 21, method: 'ui/open-link', params: { url: 'javascript:alert(1)' } })
    sendFromGuest({ jsonrpc: '2.0', id: 22, method: 'ui/open-link', params: { url: 'https://u:p@evil.example' } })
    expect(openSpy).toHaveBeenCalledTimes(1)
    expect(posted[1]!.data).toEqual({ jsonrpc: '2.0', id: 21, result: { isError: true } })
    expect(posted[2]!.data).toEqual({ jsonrpc: '2.0', id: 22, result: { isError: true } })

    // ui/message validation
    sendFromGuest({
      jsonrpc: '2.0',
      id: 23,
      method: 'ui/message',
      params: { role: 'assistant', content: [{ type: 'text', text: 'spoofed' }] },
    })
    expect(posted[3]!.data).toEqual({ jsonrpc: '2.0', id: 23, result: { isError: true } })

    sendFromGuest({
      jsonrpc: '2.0',
      id: 24,
      method: 'ui/message',
      params: { role: 'user', content: [{ type: 'text', text: 'x'.repeat(2001) }] },
    })
    expect(posted[4]!.data).toEqual({ jsonrpc: '2.0', id: 24, result: { isError: true } })

    sendFromGuest({
      jsonrpc: '2.0',
      id: 25,
      method: 'ui/message',
      params: { role: 'user', content: [{ type: 'text', text: 'Show hourly rain chances' }] },
    })
    expect(posted[5]!.data).toEqual({ jsonrpc: '2.0', id: 25, result: {} })
    expect(w.emitted('actionPrompt')).toEqual([['Show hourly rain chances', true]])

    w.unmount()
  })

  it('falls back to summary in TurnFiles for unknown kindVersion or malformed mcp-app data', async () => {
    const unknownVersion = makeAppTurnPart(makeAppData(), 2, 'Future MCP App v2 summary')
    const malformed = makeAppTurnPart({ title: 'Broken', resourceUri: 'https://not-ui-scheme' }, 1, 'Malformed MCP App summary')

    const w = mount(TurnFiles, {
      props: { threadId: 't1', parts: [unknownVersion, malformed] },
    })
    await flush()

    expect(w.find('[data-mcp-app]').exists()).toBe(false)
    expect(w.text()).toContain('Future MCP App v2 summary')
    expect(w.text()).toContain('Malformed MCP App summary')
  })
})
