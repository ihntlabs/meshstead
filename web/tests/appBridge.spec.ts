import { mount } from '@vue/test-utils'
import { defineComponent, shallowRef } from 'vue'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { useAppBridge } from '@/features/apps/composables/useAppBridge'
import {
  buildAppSrcdoc,
  buildHostVarsCss,
  MESHSTEAD_APP_CHANNEL,
  MESHSTEAD_APP_CSP,
  safeJsonForScript,
} from '@/features/apps/lib/appSdkShim'
import {
  APP_BUILDER_SCOPE_HINT,
  APP_STARTER_TEMPLATES,
  buildAppBuilderPrompt,
  buildAppEditPrompt,
} from '@/features/apps/lib/builderPrompt'
import { flush, stubApi } from './helpers'

function makeFakeWindow() {
  return {
    postMessage: vi.fn(),
  } as unknown as Window & { postMessage: ReturnType<typeof vi.fn> }
}

describe('appSdkShim & builderPrompt', () => {
  it('prepends offline CSP meta tag at char 0 even with leading doctype or pre-head script', () => {
    const html = '<!DOCTYPE html><script>fetch("https://evil.example")</script><html><body>Hi</body></html>'
    const srcdoc = buildAppSrcdoc(html, {
      appId: 'app-1',
      theme: 'light',
      styleVars: { '--color-background-primary': '#fdfdfa' },
      user: { personId: 'p1', displayName: 'Alice', role: 'Member' },
      initialState: { count: 3 },
    })

    expect(srcdoc.startsWith('<!doctype html><meta http-equiv="Content-Security-Policy" content="')).toBe(true)
    expect(srcdoc).toContain(`content="${MESHSTEAD_APP_CSP.replaceAll("'", "'")}"`)
    expect(srcdoc).toContain("connect-src 'none'")
    expect(srcdoc).toContain("default-src 'none'")
    expect(srcdoc).toContain("script-src 'unsafe-inline'")
    expect(srcdoc).toContain("style-src 'unsafe-inline'")
    expect(srcdoc).toContain('img-src data: blob:')
    expect(srcdoc).toContain('font-src data:')
    expect(srcdoc).toContain("form-action 'none'")
    expect(srcdoc).toContain("object-src 'none'")
    expect(srcdoc).toContain('--color-background-primary:#fdfdfa')
    expect(srcdoc).toContain('window.meshstead=Object.freeze(')
  })

  it('escapes script breakout sequences in safeJsonForScript', () => {
    const escaped = safeJsonForScript({ name: '</script><script>alert(1)</script>&' })
    expect(escaped).not.toContain('</script>')
    expect(escaped).toContain('\\u003c/script\\u003e')
    expect(escaped).toContain('\\u0026')
  })

  it('filters invalid CSS variable names and values in buildHostVarsCss', () => {
    const css = buildHostVarsCss(
      {
        '--color-background-primary': '#fff',
        'bad-name': '#000',
        '--color-text-primary': 'red;}body{display:none',
      },
      'dark',
    )
    expect(css).toContain('color-scheme:dark')
    expect(css).toContain('--color-background-primary:#fff')
    expect(css).not.toContain('bad-name')
    expect(css).not.toContain('display:none')
  })

  it('includes 5 realistic starters, scope hint, limits, and anti-CRM guard in builder prompt', () => {
    expect(APP_STARTER_TEMPLATES).toHaveLength(5)
    expect(APP_STARTER_TEMPLATES.map((t) => t.label)).toEqual([
      'Garden Tracker',
      'Household Budget',
      'Weekly Meal Planner',
      'Homelab Status',
      'Reading & Habit Log',
    ])
    expect(APP_BUILDER_SCOPE_HINT).toContain('focused trackers, planners, calculators, and status dashboards')
    expect(APP_BUILDER_SCOPE_HINT).toContain('no external backend or CDN calls')

    const prompt = buildAppBuilderPrompt({
      idea: 'Track backyard tomato yields',
      scopeKind: 'Group',
      groupNames: ['Household'],
    })

    expect(prompt).toContain('Track backyard tomato yields')
    expect(prompt).toContain('Group (Household)')
    expect(prompt).toContain('<= 2 MiB')
    expect(prompt).toContain("connect-src 'none'")
    expect(prompt).toContain('window.meshstead.storage')
    expect(prompt).toContain('200 keys x 64 KiB')
    expect(prompt).toContain('not CRMs, ERPs')
    expect(prompt).toContain('tool_search("app")')
    expect(prompt).toContain('app_publish')

    const editPrompt = buildAppEditPrompt({ id: 'a1', name: 'Garden Tracker', slug: 'garden-tracker', currentVersion: 2 })
    expect(editPrompt).toContain('Garden Tracker')
    expect(editPrompt).toContain('not CRMs, ERPs')
    expect(editPrompt).toContain('tool_search("app")')
  })
})

describe('useAppBridge', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  function mountBridge(onOpenChat = vi.fn(), onStateMutated = vi.fn()) {
    const iframeWin = makeFakeWindow()
    const otherWin = makeFakeWindow()
    const iframeEl = shallowRef<HTMLIFrameElement | null>({ contentWindow: iframeWin } as unknown as HTMLIFrameElement)
    let api!: ReturnType<typeof useAppBridge>

    const wrapper = mount(
      defineComponent({
        setup() {
          api = useAppBridge({
            iframeRef: iframeEl,
            appId: () => 'app-1',
            onOpenChat,
            onStateMutated,
          })
          return () => null
        },
      }),
    )

    function dispatchFrom(source: Window, data: unknown) {
      const event = new MessageEvent('message', { data })
      Object.defineProperty(event, 'source', { value: source })
      window.dispatchEvent(event)
    }

    return { wrapper, api, iframeWin, otherWin, onOpenChat, onStateMutated, dispatchFrom }
  }

  it('ignores messages from windows other than the mounted iframe', async () => {
    const { fetchMock } = stubApi({
      'GET /api/apps/app-1/state': { status: 200, body: { entries: { k: 'v' } } },
    })
    const { wrapper, iframeWin, otherWin, dispatchFrom } = mountBridge()

    dispatchFrom(otherWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'spoof-1',
      action: 'storage.get',
      payload: { key: 'k' },
    })
    await flush()

    expect(fetchMock).not.toHaveBeenCalled()
    expect(iframeWin.postMessage).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('handles storage.list, storage.set, storage.get, and storage.delete round-trips', async () => {
    const { fetchMock } = stubApi({
      'GET /api/apps/app-1/state': { status: 200, body: { entries: { theme: 'garden' } } },
      'PUT /api/apps/app-1/state/beds': { status: 200 },
      'DELETE /api/apps/app-1/state/theme': { status: 204 },
    })
    const { wrapper, iframeWin, onStateMutated, dispatchFrom } = mountBridge()

    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'r1',
      action: 'storage.list',
      payload: {},
    })
    await flush()
    expect(iframeWin.postMessage).toHaveBeenLastCalledWith(
      { channel: MESHSTEAD_APP_CHANNEL, type: 'response', id: 'r1', ok: true, result: { theme: 'garden' } },
      '*',
    )

    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'r2',
      action: 'storage.set',
      payload: { key: 'beds', value: [{ name: 'North' }] },
    })
    await flush()
    expect(fetchMock).toHaveBeenCalledWith(
      '/api/apps/app-1/state/beds',
      expect.objectContaining({ method: 'PUT', body: JSON.stringify({ value: [{ name: 'North' }] }) }),
    )
    expect(onStateMutated).toHaveBeenCalledWith({ theme: 'garden', beds: [{ name: 'North' }] })

    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'r3',
      action: 'storage.get',
      payload: { key: 'beds' },
    })
    await flush()
    expect(iframeWin.postMessage).toHaveBeenLastCalledWith(
      { channel: MESHSTEAD_APP_CHANNEL, type: 'response', id: 'r3', ok: true, result: [{ name: 'North' }] },
      '*',
    )

    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'r4',
      action: 'storage.delete',
      payload: { key: 'theme' },
    })
    await flush()
    expect(fetchMock).toHaveBeenCalledWith('/api/apps/app-1/state/theme', expect.objectContaining({ method: 'DELETE' }))
    expect(iframeWin.postMessage).toHaveBeenLastCalledWith(
      { channel: MESHSTEAD_APP_CHANNEL, type: 'response', id: 'r4', ok: true, result: null },
      '*',
    )

    wrapper.unmount()
  })

  it('rejects invalid keys and oversized values without calling fetch', async () => {
    const { fetchMock } = stubApi({})
    const { wrapper, iframeWin, dispatchFrom } = mountBridge()

    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'bad-key',
      action: 'storage.set',
      payload: { key: '../secret', value: 'x' },
    })
    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'too-big',
      action: 'storage.set',
      payload: { key: 'big', value: 'a'.repeat(70_000) },
    })
    await flush()

    expect(fetchMock).not.toHaveBeenCalled()
    expect(iframeWin.postMessage).toHaveBeenCalledWith(
      { channel: MESHSTEAD_APP_CHANNEL, type: 'response', id: 'bad-key', ok: false, error: 'Invalid storage key.' },
      '*',
    )
    expect(iframeWin.postMessage).toHaveBeenCalledWith(
      expect.objectContaining({ id: 'too-big', ok: false }),
      '*',
    )

    wrapper.unmount()
  })

  it('forwards openChat notifications and broadcasts theme changes', async () => {
    const onOpenChat = vi.fn()
    const { wrapper, api, iframeWin, dispatchFrom } = mountBridge(onOpenChat)

    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'notify',
      action: 'openChat',
      payload: { prompt: 'Add a harvest summary chart' },
    })
    expect(onOpenChat).toHaveBeenCalledWith('Add a harvest summary chart')

    document.documentElement.dataset.colorMode = 'dark'
    api.pushTheme()
    expect(iframeWin.postMessage).toHaveBeenLastCalledWith(
      expect.objectContaining({ channel: MESHSTEAD_APP_CHANNEL, type: 'theme-change', theme: 'dark' }),
      '*',
    )
    delete document.documentElement.dataset.colorMode
    wrapper.unmount()
  })
})
