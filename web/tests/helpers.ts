import { type QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { vi } from 'vitest'
import { createQueryClient } from '@/shared/query/client'

export type Route = { status: number; body?: unknown }

/** Stubs fetch with a table of "METHOD /path" → response. Unlisted calls fail loudly. */
export function stubApi(routes: Record<string, Route>) {
  const calls: string[] = []
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
    const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}`
    calls.push(key)
    const route = routes[key]
    if (!route) throw new Error(`unexpected fetch: ${key}`)
    return new Response(route.body === undefined ? null : JSON.stringify(route.body), {
      status: route.status,
      headers: { 'Content-Type': 'application/json' },
    })
  })
  vi.stubGlobal('fetch', fetchMock)
  return { calls, fetchMock }
}

/** Like stubApi, but the one deferred route does not resolve until `release` is called with its response. */
export function stubApiDeferred(routes: Record<string, Route>, deferredKey: string) {
  let release!: (route: Route) => void
  const deferred = new Promise<Response>((r) => {
    release = (route) =>
      r(new Response(route.body === undefined ? null : JSON.stringify(route.body), {
        status: route.status,
        headers: { 'Content-Type': 'application/json' },
      }))
  })
  const stub = stubApi(routes)
  stub.fetchMock.mockImplementation(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(typeof input === 'string' ? input : input.toString(), 'http://localhost')
    const key = `${(init?.method ?? 'GET').toUpperCase()} ${url.pathname}`
    stub.calls.push(key)
    if (key === deferredKey) return deferred
    const route = routes[key]
    if (!route) throw new Error(`unexpected fetch: ${key}`)
    return new Response(route.body === undefined ? null : JSON.stringify(route.body), {
      status: route.status,
      headers: { 'Content-Type': 'application/json' },
    })
  })
  return { calls: stub.calls, fetchMock: stub.fetchMock, release }
}

export const flush = () => new Promise((r) => setTimeout(r, 0))

/**
 * A fresh query client with the app's defaults except that a failed query is not retried, so a test that makes a request
 * fail sees the failure at once instead of after a delay.
 */
export function testQueryClient(): QueryClient {
  const client = createQueryClient()
  client.setDefaultOptions({ queries: { ...client.getDefaultOptions().queries, retry: false } })
  return client
}

/** The plugin entry for `mount(..., { global: { plugins: [pinia, queryPlugin(client)] } })`. */
export const queryPlugin = (client: QueryClient): [typeof VueQueryPlugin, { queryClient: QueryClient }] => [VueQueryPlugin, { queryClient: client }]

/**
 * Just the part of a SignalR connection that `createHub` uses, with a way to deliver a server event, so a test can say
 * "the server pushed this" without a socket.
 */
export function fakeHubConnection() {
  const handlers = new Map<string, Array<(payload: unknown) => void>>()
  const reconnected: Array<() => void> = []
  const closed: Array<(e?: Error) => void> = []
  const c = {
    state: 'Disconnected' as string,
    start: vi.fn(async () => { c.state = 'Connected' }),
    stop: vi.fn(async () => { c.state = 'Disconnected' }),
    invoke: vi.fn(async () => {}),
    on: vi.fn((event: string, handler: (payload: unknown) => void) => { handlers.set(event, [...(handlers.get(event) ?? []), handler]) }),
    onreconnected: vi.fn((h: () => void) => { reconnected.push(h) }),
    onclose: vi.fn((h: (e?: Error) => void) => { closed.push(h) }),
    /** Delivers a server event to every handler registered for it. */
    push(event: string, payload: unknown = {}) { for (const h of handlers.get(event) ?? []) h(payload) },
    /** Simulates SignalR's automatic reconnect succeeding. */
    reconnect() { for (const h of reconnected) h() },
    /** Simulates automatic reconnect giving up. */
    drop() { c.state = 'Disconnected'; for (const h of closed) h(new Error('gone')) },
  }
  return c
}

/**
 * Runs `open` (which clicks a menu's trigger and lets it settle) and returns the one menu it added to the document. Specs look their menu
 * items up inside this, never document-wide, so a menu left mounted by another test cannot answer for the one just opened. (Reka's ids
 * restart at 0 in every mounted app, so an id or aria-controls cannot tell two menus apart; and aria-controls is empty under jsdom.)
 */
export async function openedMenu(open: () => Promise<unknown>): Promise<HTMLElement> {
  const before = new Set(document.querySelectorAll('[role="menu"]'))
  await open()
  const added = [...document.querySelectorAll<HTMLElement>('[role="menu"]')].filter((m) => !before.has(m))
  if (added.length !== 1) throw new Error(`expected the click to open one menu, but ${added.length} appeared`)
  return added[0]
}

/** jsdom has no PointerEvent in every version; a mouse event with the pointer's type is what reka's select reads. */
function selectPointer(type: string, at = 0): Event {
  // jsdom has no pointer capture or scrolling into view, which the select's open menu calls.
  Element.prototype.hasPointerCapture ??= () => false
  Element.prototype.releasePointerCapture ??= () => {}
  Element.prototype.scrollIntoView ??= () => {}
  const e = new MouseEvent(type, { bubbles: true, cancelable: true, button: 0, clientX: at, clientY: at })
  Object.defineProperty(e, 'pointerType', { value: 'mouse' })
  return e
}

/**
 * Opens the select whose trigger is `trigger` and picks the option labelled `label`, the way a person does. Options are looked up only in
 * the listbox this opened (the menu is in a portal, and another select's may still be mounted). Throws on a disabled option.
 */
export async function chooseOption(trigger: Element, label: string) {
  const before = new Set(document.querySelectorAll('[role="listbox"]'))
  trigger.dispatchEvent(selectPointer('pointerdown'))
  for (let i = 0; i < 4; i++) await flush()
  const box = [...document.querySelectorAll<HTMLElement>('[role="listbox"]')].find((b) => !before.has(b))
  if (!box) throw new Error('the select did not open')
  const option = [...box.querySelectorAll<HTMLElement>('[role="option"]')].find((o) => o.textContent?.trim() === label)
  if (!option) throw new Error(`no option "${label}"`)
  if (option.hasAttribute('data-disabled')) throw new Error(`option "${label}" is disabled`)
  // The open menu ignores a pointerup within 10px of the press that opened it, so the pointer moves away first.
  document.dispatchEvent(selectPointer('pointermove', 50))
  option.dispatchEvent(selectPointer('pointerdown', 50))
  option.dispatchEvent(selectPointer('pointerup', 50))
  for (let i = 0; i < 4; i++) await flush()
}

/** The options of the select whose trigger is `trigger`, opened and closed again: label and whether each is disabled. */
export async function optionsOf(trigger: Element): Promise<{ label: string; disabled: boolean }[]> {
  const before = new Set(document.querySelectorAll('[role="listbox"]'))
  trigger.dispatchEvent(selectPointer('pointerdown'))
  for (let i = 0; i < 4; i++) await flush()
  const box = [...document.querySelectorAll<HTMLElement>('[role="listbox"]')].find((b) => !before.has(b))
  if (!box) throw new Error('the select did not open')
  const found = [...box.querySelectorAll<HTMLElement>('[role="option"]')].map((o) => ({ label: o.textContent?.trim() ?? '', disabled: o.hasAttribute('data-disabled') }))
  document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
  for (let i = 0; i < 4; i++) await flush()
  return found
}
