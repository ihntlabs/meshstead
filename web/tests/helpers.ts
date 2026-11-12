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
