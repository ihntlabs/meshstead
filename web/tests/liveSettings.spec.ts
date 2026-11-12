import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useSession } from '@/features/auth/store'
import ApprovalsPage from '@/features/settings/pages/ApprovalsPage.vue'
import { queryClient } from '@/shared/query/client'
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, type Route, stubApi } from './helpers'

// A real chat store and a real hub over a fake SignalR connection: only the socket is faked.
const connection = vi.hoisted(() => ({ current: null as ReturnType<typeof import('./helpers').fakeHubConnection> | null, built: 0 }))
vi.mock('@microsoft/signalr', async (original) => {
  const real = await original<typeof import('@microsoft/signalr')>()
  const { fakeHubConnection } = await import('./helpers')
  class FakeBuilder {
    withUrl() { return this }
    withAutomaticReconnect() { return this }
    configureLogging() { return this }
    build() { connection.built++; return (connection.current ??= fakeHubConnection()) as never }
  }
  return { ...real, HubConnectionBuilder: FakeBuilder }
})

const jeff = { personId: 'p1', displayName: 'Jeff', role: 'Admin' as const, circleName: 'Johnsons' }
const rule = { id: 'r1', tool: 'Send email', label: 'Send an email', where: 'Your own things', createdAt: '2026-11-01T00:00:00Z', revokedByName: null, revokedAt: null }

function mountSettings() {
  const routes: Record<string, Route> = {
    'GET /api/me/standing-approvals': { status: 200, body: { active: [rule], takenBack: [] } },
    'GET /api/rooms': { status: 200, body: [] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [] },
  }
  const stub = stubApi(routes)
  const pinia = createPinia()
  setActivePinia(pinia)
  return { routes, ...stub, pinia }
}

async function settle() {
  for (let i = 0; i < 4; i++) await flush()
}

describe('a settings page opened directly (no thread opened) is live', () => {
  beforeEach(() => {
    connection.current = null
    connection.built = 0
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
    queryClient.clear()
  })

  it('a_rule_taken_back_while_the_page_is_open_disappears_without_a_thread_ever_being_opened', async () => {
    const { routes, calls, pinia } = mountSettings()
    useSession().me = jeff
    const wrapper = mount(ApprovalsPage, { global: { plugins: [pinia, queryPlugin(queryClient)] }, attachTo: document.body })
    await settle()
    expect(wrapper.findAll('[data-rule]')).toHaveLength(1)
    routes['GET /api/me/standing-approvals'] = { status: 200, body: { active: [], takenBack: [{ ...rule, revokedByName: 'Admin', revokedAt: '2026-11-05T00:00:00Z' }] } }

    expect(connection.current?.start).toHaveBeenCalled() // connected for being signed in, not for a thread
    connection.current!.push('standingApprovalTakenBack', { ruleId: 'r1' })
    await settle()

    expect(wrapper.findAll('[data-rule]')).toHaveLength(0)
    expect(calls.filter((c) => c === 'GET /api/me/standing-approvals')).toHaveLength(2)
    expect(connection.current!.invoke).not.toHaveBeenCalled() // no thread was joined
  })

  it('a_reconnect_refetches_what_the_open_page_shows', async () => {
    const { routes, calls, pinia } = mountSettings()
    useSession().me = jeff
    const wrapper = mount(ApprovalsPage, { global: { plugins: [pinia, queryPlugin(queryClient)] }, attachTo: document.body })
    await settle()
    routes['GET /api/me/standing-approvals'] = { status: 200, body: { active: [], takenBack: [] } }

    connection.current!.reconnect()
    await settle()

    expect(wrapper.findAll('[data-rule]')).toHaveLength(0)
    expect(calls.filter((c) => c === 'GET /api/me/standing-approvals')).toHaveLength(2)
  })

  it('signed_out_there_is_no_connection', async () => {
    const { pinia } = mountSettings()
    mount(ApprovalsPage, { global: { plugins: [pinia, queryPlugin(queryClient)] }, attachTo: document.body })
    await settle()

    expect(connection.built).toBe(0)
    expect(queryClient.getQueryState(keys.standingApprovals.mine())).toBeDefined() // the page still loads its list
  })
})
