import { vi } from 'vitest'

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
