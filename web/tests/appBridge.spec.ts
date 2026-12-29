import { mount } from '@vue/test-utils'
import { defineComponent, shallowRef } from 'vue'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import { useAppBridge } from '@/features/apps/composables/useAppBridge'
import { createAppBridgeHandlers, createBoundedDataUrlCache } from '@/features/apps/lib/appBridgeHandlers'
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
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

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
      canWriteData: false,
      canManage: false,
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
    expect(srcdoc).toContain('canWriteData:cfg.canWriteData!==false')
    expect(srcdoc).toContain('canManage:!!cfg.canManage')
    expect(srcdoc).toContain('"canWriteData":false')
    expect(srcdoc).toContain('"canManage":false')
    expect(srcdoc).toContain('db:Object.freeze(')
    expect(srcdoc).toContain('files:Object.freeze(')
    expect(srcdoc).toContain('lists:Object.freeze(')
    expect(srcdoc).toContain('storage:Object.freeze(')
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

  it('includes 5 realistic starters, scope hint, and concise human drafts without boilerplate walls', () => {
    expect(APP_STARTER_TEMPLATES).toHaveLength(5)
    expect(APP_STARTER_TEMPLATES.map((t) => t.label)).toEqual([
      'Garden Tracker',
      'Household Budget',
      'Weekly Meal Planner',
      'Homelab Status',
      'Reading & Habit Log',
    ])
    expect(APP_BUILDER_SCOPE_HINT).toContain('SQLite (256 MiB)')
    expect(APP_BUILDER_SCOPE_HINT).toContain('photos and files (500 MiB)')
    expect(APP_BUILDER_SCOPE_HINT).toContain('Shared Lists')
    expect(APP_BUILDER_SCOPE_HINT).toContain('no custom backend server process')
    expect(APP_BUILDER_SCOPE_HINT).not.toContain('—')

    const customSrcdoc = buildAppSrcdoc('<h1>Hi</h1>', {
      appId: 'a1',
      theme: 'light',
      styleVars: {},
      user: { personId: 'p1', displayName: 'Alice', role: 'Member' },
      initialState: {},
      maxFileBytes: 20 * 1024 * 1024,
    })
    expect(customSrcdoc).toContain('"maxFileBytes":20971520')

    const prompt = buildAppBuilderPrompt({
      idea: 'Track backyard tomato yields',
      scopeKind: 'Group',
      groupIds: ['group-home'],
      groupNames: ['Household'],
    })

    expect(prompt.split('\n')).toHaveLength(2)
    expect(prompt).toBe(
      'Build a Meshstead App for me (share with: Group (Household (groupId: group-home))): Track backyard tomato yields\n'
      + 'Use tool_search("app") to load the Meshstead App tools and check the runtime limits before starting.',
    )
    expect(prompt).not.toContain('connect-src')
    expect(prompt).not.toContain('—')

    const editBlank = buildAppEditPrompt({
      id: 'a1',
      name: 'Garden Tracker',
      slug: 'garden-tracker',
      currentVersion: 2,
      sourceWorkspacePath: 'apps/garden-tracker/index.html',
    })
    expect(editBlank).toBe(
      'I want to update my Meshstead App "Garden Tracker" (slug: garden-tracker). Use tool_search("app") to inspect it first.',
    )

    const editWithNote = buildAppEditPrompt(
      {
        id: 'a1',
        name: 'Garden Tracker',
        slug: 'garden-tracker',
        currentVersion: 2,
        sourceWorkspacePath: 'apps/garden-tracker/index.html',
      },
      'Move saved data to SQLite',
    )
    expect(editWithNote).toBe(
      'Update my Meshstead App "Garden Tracker" (slug: garden-tracker): Move saved data to SQLite. Use tool_search("app") to inspect and republish it.',
    )
  })

  it('evicts oldest entries and enforces byte caps in createBoundedDataUrlCache', () => {
    const cache = createBoundedDataUrlCache(2, 20)
    cache.set('a', '12345678')
    cache.set('b', 'abcdefgh')
    expect(cache.stats().entries).toBe(2)
    // Touch 'a' so 'b' becomes LRU
    expect(cache.get('a')).toBe('12345678')
    cache.set('c', 'xxxxxxxx')
    expect(cache.get('b')).toBeUndefined()
    expect(cache.get('a')).toBe('12345678')
    expect(cache.get('c')).toBe('xxxxxxxx')

    // Entry exceeding maxBytes is not cached
    cache.set('huge', 'x'.repeat(30))
    expect(cache.get('huge')).toBeUndefined()

    cache.delete('a')
    expect(cache.stats().entries).toBe(1)
    cache.clear()
    expect(cache.stats()).toEqual({ entries: 0, bytes: 0 })
  })

  it('enforces custom getMaxFileBytes in createAppBridgeHandlers', async () => {
    const handlers = createAppBridgeHandlers({
      queryClient: null,
      getMaxFileBytes: () => 4,
    })
    const tooBig = await handlers.handle('app-1', 'files.upload', {
      fileName: 'big.txt',
      dataBase64: btoa('hello'),
    })
    expect(tooBig).toEqual({ ok: false, error: 'File exceeds 4 bytes.' })
  })
})

describe('useAppBridge', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  function mountBridge(
    onOpenChat = vi.fn(),
    onStateMutated = vi.fn(),
    withQueryClient = false,
    requestListsConsent?: (req: { appId: string; action: 'lists.list' | 'lists.addItem' | 'lists.addItems' }) => Promise<boolean>,
  ) {
    const iframeWin = makeFakeWindow()
    const otherWin = makeFakeWindow()
    const iframeEl = shallowRef<HTMLIFrameElement | null>({ contentWindow: iframeWin } as unknown as HTMLIFrameElement)
    let api!: ReturnType<typeof useAppBridge>
    const qc = withQueryClient ? testQueryClient() : null

    const wrapper = mount(
      defineComponent({
        setup() {
          api = useAppBridge({
            iframeRef: iframeEl,
            appId: () => 'app-1',
            onOpenChat,
            onStateMutated,
            requestListsConsent,
          })
          return () => null
        },
      }),
      qc ? { global: { plugins: [queryPlugin(qc)] } } : undefined,
    )

    function dispatchFrom(source: Window, data: unknown) {
      const event = new MessageEvent('message', { data })
      Object.defineProperty(event, 'source', { value: source })
      window.dispatchEvent(event)
    }

    return { wrapper, api, qc, iframeWin, otherWin, onOpenChat, onStateMutated, dispatchFrom }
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

  it('handles db.query and db.exec round-trips and validates SQL input', async () => {
    const { fetchMock } = stubApi({
      'POST /api/apps/app-1/db/exec': { status: 200, body: { rowsAffected: 1, lastInsertRowId: 7 } },
      'POST /api/apps/app-1/db/query': {
        status: 200,
        body: { columns: ['id', 'name'], rows: [{ id: 7, name: 'Roma' }], rowCount: 1, truncated: false },
      },
    })
    const { wrapper, iframeWin, dispatchFrom } = mountBridge()

    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'q-empty',
      action: 'db.query',
      payload: { sql: '   ' },
    })
    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'e1',
      action: 'db.exec',
      payload: { sql: 'INSERT INTO crops (name) VALUES (?)', params: ['Roma'] },
    })
    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'q1',
      action: 'db.query',
      payload: { sql: 'SELECT id, name FROM crops WHERE id = ?', params: [7] },
    })
    await flush()

    expect(fetchMock).toHaveBeenCalledWith(
      '/api/apps/app-1/db/exec',
      expect.objectContaining({
        method: 'POST',
        body: JSON.stringify({ sql: 'INSERT INTO crops (name) VALUES (?)', params: ['Roma'] }),
      }),
    )
    expect(iframeWin.postMessage).toHaveBeenCalledWith(
      { channel: MESHSTEAD_APP_CHANNEL, type: 'response', id: 'q-empty', ok: false, error: 'SQL statement is required.' },
      '*',
    )
    expect(iframeWin.postMessage).toHaveBeenCalledWith(
      { channel: MESHSTEAD_APP_CHANNEL, type: 'response', id: 'e1', ok: true, result: { rowsAffected: 1, lastInsertRowId: 7 } },
      '*',
    )
    expect(iframeWin.postMessage).toHaveBeenCalledWith(
      {
        channel: MESHSTEAD_APP_CHANNEL,
        type: 'response',
        id: 'q1',
        ok: true,
        result: { columns: ['id', 'name'], rows: [{ id: 7, name: 'Roma' }], rowCount: 1, truncated: false },
      },
      '*',
    )

    wrapper.unmount()
  })

  it('handles files.list, files.upload, cached files.getDataUrl, and files.delete', async () => {
    const sampleFile = {
      id: 'file-1',
      fileName: 'tomato.png',
      contentType: 'image/png',
      sizeBytes: 3,
      sha256: 'abc',
      uploadedBy: 'p1',
      createdAt: '2030-01-01T00:00:00Z',
    }
    const { fetchMock } = stubApi({
      'GET /api/apps/app-1/files': { status: 200, body: [sampleFile] },
      'POST /api/apps/app-1/files': { status: 201, body: sampleFile },
      'DELETE /api/apps/app-1/files/file-1': { status: 204 },
    })
    const baseFetch = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input) === '/api/apps/app-1/files/file-1' && (!init?.method || init.method === 'GET')) {
        return new Response(new Blob(['img'], { type: 'image/png' }), {
          status: 200,
          headers: { 'Content-Type': 'image/png' },
        })
      }
      return baseFetch(input, init)
    })

    const { wrapper, api, iframeWin, dispatchFrom } = mountBridge()

    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'f-list',
      action: 'files.list',
      payload: {},
    })
    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'f-up',
      action: 'files.upload',
      payload: { fileName: 'tomato.png', contentType: 'image/png', dataBase64: 'aW1n' },
    })
    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'f-url-1',
      action: 'files.getDataUrl',
      payload: { fileId: 'file-1' },
    })
    await flush()
    await vi.waitFor(() => {
      expect(iframeWin.postMessage).toHaveBeenCalledWith(
        expect.objectContaining({ id: 'f-url-1', ok: true, result: expect.stringMatching(/^data:image\/png;base64,/) }),
        '*',
      )
    })

    const blobGetsBefore = fetchMock.mock.calls.filter(
      ([url, init]) => String(url) === '/api/apps/app-1/files/file-1' && (!init?.method || init.method === 'GET'),
    ).length
    expect(blobGetsBefore).toBe(1)

    // Second call hits the bounded session cache.
    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'f-url-2',
      action: 'files.getDataUrl',
      payload: { fileId: 'file-1' },
    })
    await flush()
    const blobGetsAfter = fetchMock.mock.calls.filter(
      ([url, init]) => String(url) === '/api/apps/app-1/files/file-1' && (!init?.method || init.method === 'GET'),
    ).length
    expect(blobGetsAfter).toBe(1)

    // Delete evicts cache entry so subsequent getDataUrl refetches.
    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'f-del',
      action: 'files.delete',
      payload: { fileId: 'file-1' },
    })
    await flush()
    expect(fetchMock).toHaveBeenCalledWith('/api/apps/app-1/files/file-1', expect.objectContaining({ method: 'DELETE' }))

    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'f-url-3',
      action: 'files.getDataUrl',
      payload: { fileId: 'file-1' },
    })
    await flush()
    await vi.waitFor(() => {
      const count = fetchMock.mock.calls.filter(
        ([url, init]) => String(url) === '/api/apps/app-1/files/file-1' && (!init?.method || init.method === 'GET'),
      ).length
      expect(count).toBe(2)
    })

    // reset() clears cache too.
    api.reset()
    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'f-url-4',
      action: 'files.getDataUrl',
      payload: { fileId: 'file-1' },
    })
    await flush()
    await vi.waitFor(() => {
      const count = fetchMock.mock.calls.filter(
        ([url, init]) => String(url) === '/api/apps/app-1/files/file-1' && (!init?.method || init.method === 'GET'),
      ).length
      expect(count).toBe(3)
    })

    wrapper.unmount()
  })

  it('filters archived rooms in lists.list, invalidates queries and toasts on addItem/addItems, and caps writes', async () => {
    const toastSpy = vi.spyOn(toast, 'success').mockImplementation(() => '1')
    stubApi({
      'GET /api/lists': {
        status: 200,
        body: [
          {
            id: 'list-1',
            name: 'Groceries',
            scopeKind: 'room',
            roomId: 'r1',
            roomName: 'Kitchen',
            roomArchived: false,
            totalCount: 2,
            doneCount: 1,
            updatedAt: '2030-01-01T00:00:00Z',
          },
          {
            id: 'list-old',
            name: 'Archived List',
            scopeKind: 'room',
            roomId: 'r2',
            roomName: 'Old Room',
            roomArchived: true,
            totalCount: 5,
            doneCount: 0,
            updatedAt: '2030-01-01T00:00:00Z',
          },
        ],
      },
      'POST /api/lists/list-1/items': {
        status: 200,
        body: {
          id: 'list-1',
          name: 'Groceries',
          scopeKind: 'room',
          roomId: 'r1',
          roomName: 'Kitchen',
          roomArchived: false,
          updatedAt: '2030-01-01T00:00:00Z',
          items: [{ id: 'i1', text: 'Milk', done: false, addedAt: '2030-01-01T00:00:00Z', addedBy: 'p1', addedByName: 'Alice' }],
        },
      },
    })

    const consentSpy = vi.fn(async () => true)
    const { wrapper, qc, iframeWin, dispatchFrom } = mountBridge(vi.fn(), vi.fn(), true, consentSpy)
    const invalidateSpy = vi.spyOn(qc!, 'invalidateQueries')

    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'l-list',
      action: 'lists.list',
      payload: {},
    })
    await flush()
    expect(iframeWin.postMessage).toHaveBeenLastCalledWith(
      {
        channel: MESHSTEAD_APP_CHANNEL,
        type: 'response',
        id: 'l-list',
        ok: true,
        result: [{ id: 'list-1', name: 'Groceries', scopeKind: 'room', roomName: 'Kitchen', totalCount: 2, doneCount: 1 }],
      },
      '*',
    )

    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'l-add-1',
      action: 'lists.addItem',
      payload: { listId: 'list-1', text: 'Milk' },
    })
    await flush()
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.lists.all() })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.lists.detail('list-1') })
    expect(toastSpy).toHaveBeenCalledWith('Added "Milk" to Groceries.')

    // Batch > 25 is rejected.
    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'l-too-many',
      action: 'lists.addItems',
      payload: { listId: 'list-1', texts: Array.from({ length: 26 }, (_, i) => `Item ${i}`) },
    })
    await flush()
    expect(iframeWin.postMessage).toHaveBeenLastCalledWith(
      { channel: MESHSTEAD_APP_CHANNEL, type: 'response', id: 'l-too-many', ok: false, error: 'Provide 1 to 25 list items.' },
      '*',
    )

    // 25 valid items succeed (total 26 writes in this minute).
    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'l-batch-ok',
      action: 'lists.addItems',
      payload: { listId: 'list-1', texts: Array.from({ length: 25 }, (_, i) => `Item ${i}`) },
    })
    await vi.waitFor(() => {
      expect(iframeWin.postMessage).toHaveBeenCalledWith(
        expect.objectContaining({ id: 'l-batch-ok', ok: true }),
        '*',
      )
    })

    // 5 more items would hit 31 > 30/min cap.
    dispatchFrom(iframeWin, {
      channel: MESHSTEAD_APP_CHANNEL,
      type: 'request',
      id: 'l-rate-cap',
      action: 'lists.addItems',
      payload: { listId: 'list-1', texts: ['a', 'b', 'c', 'd', 'e'] },
    })
    await flush()
    expect(iframeWin.postMessage).toHaveBeenLastCalledWith(
      {
        channel: MESHSTEAD_APP_CHANNEL,
        type: 'response',
        id: 'l-rate-cap',
        ok: false,
        error: 'List write limit reached (30 items per minute).',
      },
      '*',
    )

    toastSpy.mockRestore()
    expect(consentSpy).toHaveBeenCalledTimes(1)
    wrapper.unmount()
  })

  it('fails closed when lists consent handler is omitted, deduplicates concurrent prompts, caches session deny, and re-prompts after revoke', async () => {
    const { fetchMock } = stubApi({
      'GET /api/lists': {
        status: 200,
        body: [
          {
            id: 'list-1',
            name: 'Groceries',
            scopeKind: 'room',
            roomId: 'r1',
            roomName: 'Kitchen',
            roomArchived: false,
            totalCount: 1,
            doneCount: 0,
            updatedAt: '2030-01-01T00:00:00Z',
          },
        ],
      },
    })

    // 1. Missing requestListsConsent fails closed without hitting /api/lists
    const noConsentHandlers = createAppBridgeHandlers({ queryClient: null })
    const blocked = await noConsentHandlers.handle('app-1', 'lists.list', {})
    expect(blocked).toEqual({ ok: false, error: 'Shared Lists access requires viewer consent.' })
    expect(fetchMock).not.toHaveBeenCalled()

    // 2. Concurrent lists.* calls deduplicate into a single consent prompt and cache session grant
    let resolvePrompt!: (allowed: boolean) => void
    const consentPrompt = vi.fn(
      () =>
        new Promise<boolean>((resolve) => {
          resolvePrompt = resolve
        }),
    )
    const handlers = createAppBridgeHandlers({
      queryClient: null,
      requestListsConsent: consentPrompt,
    })

    const p1 = handlers.handle('app-1', 'lists.list', {})
    const p2 = handlers.handle('app-1', 'lists.list', {})
    expect(consentPrompt).toHaveBeenCalledTimes(1)

    resolvePrompt(true)
    const [r1, r2] = await Promise.all([p1, p2])
    expect(r1.ok).toBe(true)
    expect(r2.ok).toBe(true)

    // Subsequent call reuses in-session grant without prompting again
    const r3 = await handlers.handle('app-1', 'lists.list', {})
    expect(r3.ok).toBe(true)
    expect(consentPrompt).toHaveBeenCalledTimes(1)

    // 3. Revoking session consent causes the next call to prompt again; denying stops further prompts
    handlers.revokeListsConsentSession()
    consentPrompt.mockResolvedValueOnce(false)
    const denied1 = await handlers.handle('app-1', 'lists.list', {})
    expect(denied1).toEqual({ ok: false, error: 'Shared Lists access was denied by the viewer.' })
    expect(consentPrompt).toHaveBeenCalledTimes(2)

    const denied2 = await handlers.handle('app-1', 'lists.list', {})
    expect(denied2).toEqual({ ok: false, error: 'Shared Lists access was denied for this app session.' })
    expect(consentPrompt).toHaveBeenCalledTimes(2)

    // Revoking clears session denial too so a subsequent call re-prompts
    handlers.revokeListsConsentSession()
    consentPrompt.mockResolvedValueOnce(true)
    const regranted = await handlers.handle('app-1', 'lists.list', {})
    expect(regranted.ok).toBe(true)
    expect(consentPrompt).toHaveBeenCalledTimes(3)
  })

  it('ignores stale in-flight consent resolution after reset/revoke and stops mid-batch lists.addItems on revoke', async () => {
    let resolveStale!: (allowed: boolean) => void
    const consentPrompt = vi.fn(
      () =>
        new Promise<boolean>((resolve) => {
          resolveStale = resolve
        }),
    )
    const handlers = createAppBridgeHandlers({
      queryClient: null,
      requestListsConsent: consentPrompt,
    })

    // Start consent prompt, then reset/revoke before it settles
    const staleCall = handlers.handle('app-1', 'lists.list', {})
    handlers.reset()
    resolveStale(true)
    const staleRes = await staleCall
    expect(staleRes).toEqual({ ok: false, error: 'Shared Lists access was reset.' })

    // Next session must NOT inherit the stale grant; it must prompt fresh
    consentPrompt.mockResolvedValueOnce(false)
    const freshAfterReset = await handlers.handle('app-1', 'lists.list', {})
    expect(freshAfterReset).toEqual({ ok: false, error: 'Shared Lists access was denied by the viewer.' })
    expect(consentPrompt).toHaveBeenCalledTimes(2)

    // Mid-batch revocation stops remaining lists.addItems writes
    handlers.revokeListsConsentSession()
    consentPrompt.mockResolvedValueOnce(true)
    const toastSpy = vi.spyOn(toast, 'success').mockImplementation(() => '1')
    let postCount = 0
    const { fetchMock } = stubApi({})
    fetchMock.mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input) === '/api/lists/list-1/items' && init?.method === 'POST') {
        postCount += 1
        if (postCount === 1) {
          handlers.revokeListsConsentSession()
        }
        return new Response(
          JSON.stringify({
            id: 'list-1',
            name: 'Groceries',
            scopeKind: 'room',
            roomId: 'r1',
            roomName: 'Kitchen',
            roomArchived: false,
            updatedAt: '2030-01-01T00:00:00Z',
            items: [{ id: `i${postCount}`, text: 'Item', done: false, addedAt: '2030-01-01T00:00:00Z', addedBy: 'p1', addedByName: 'Alice' }],
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        )
      }
      return new Response('{}', { status: 404 })
    })

    const batchRes = await handlers.handle('app-1', 'lists.addItems', {
      listId: 'list-1',
      texts: ['Milk', 'Bread', 'Eggs'],
    })
    expect(batchRes).toEqual({ ok: false, error: 'Shared Lists access was revoked.' })
    expect(postCount).toBe(1)
    expect(toastSpy).toHaveBeenCalledWith('Added 1 item to Groceries.')
    toastSpy.mockRestore()
  })
})
