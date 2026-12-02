import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createHub } from '@/shared/realtime/hub'
import { keys } from '@/shared/query/keys'
import { fakeHubConnection, testQueryClient } from './helpers'

/** A stand-in for @microsoft/signalr's HubConnection: just the surface createHub uses. */
function fakeConnection() {
  const closeHandlers: Array<(e?: Error) => void> = []
  const c = {
    state: 'Disconnected' as string,
    start: vi.fn(async () => { c.state = 'Connected' }),
    stop: vi.fn(async () => { c.state = 'Disconnected' }),
    invoke: vi.fn(async () => {}),
    on: vi.fn(),
    onreconnected: vi.fn(),
    onclose: (h: (e?: Error) => void) => { closeHandlers.push(h) },
    /** Simulates automatic reconnect giving up. */
    drop() { c.state = 'Disconnected'; closeHandlers.forEach((h) => h(new Error('gone'))) },
  }
  return c
}

describe('chat hub connection', () => {
  beforeEach(() => vi.useFakeTimers())
  afterEach(() => vi.useRealTimers())

  it('restarts_after_automatic_reconnect_gives_up', async () => {
    const connection = fakeConnection()
    const onReconnected = vi.fn()
    const hub = createHub({}, onReconnected, { build: () => connection as never })
    await hub.join('t1')
    expect(connection.start).toHaveBeenCalledTimes(1)

    connection.drop()
    connection.start.mockRejectedValueOnce(new Error('still offline')) // first retry fails
    await vi.advanceTimersByTimeAsync(30_000)

    expect(connection.start.mock.calls.length).toBeGreaterThanOrEqual(3)
    expect(connection.state).toBe('Connected')
    expect(onReconnected).toHaveBeenCalledTimes(1) // so the open thread is re-joined and reloaded
  })

  it('stop_does_not_trigger_a_restart', async () => {
    const connection = fakeConnection()
    const hub = createHub({}, vi.fn(), { build: () => connection as never })
    await hub.join('t1')
    await hub.stop()
    connection.drop()
    await vi.advanceTimersByTimeAsync(60_000)
    expect(connection.start).toHaveBeenCalledTimes(1)
  })
})

describe('hub events and cached server answers', () => {
  const answer = { active: [], takenBack: [] }

  it('a_rule_taken_back_makes_the_owners_list_stale_and_nothing_else', () => {
    const queryClient = testQueryClient()
    queryClient.setQueryData(keys.standingApprovals.mine(), answer)
    queryClient.setQueryData(keys.standingApprovals.all(), [])
    const connection = fakeHubConnection()
    createHub({}, vi.fn(), { build: () => connection as never, queryClient })

    connection.push('standingApprovalTakenBack', { ruleId: 'r1' })

    expect(queryClient.getQueryState(keys.standingApprovals.mine())?.isInvalidated).toBe(true)
    expect(queryClient.getQueryState(keys.standingApprovals.all())?.isInvalidated).toBe(false)
  })

  it('an_automatic_reconnect_makes_every_answer_stale_and_still_tells_the_caller', () => {
    const queryClient = testQueryClient()
    queryClient.setQueryData(keys.standingApprovals.mine(), answer)
    queryClient.setQueryData(keys.standingApprovals.all(), [])
    const connection = fakeHubConnection()
    const onReconnected = vi.fn()
    createHub({}, onReconnected, { build: () => connection as never, queryClient })

    connection.reconnect()

    expect(queryClient.getQueryState(keys.standingApprovals.mine())?.isInvalidated).toBe(true)
    expect(queryClient.getQueryState(keys.standingApprovals.all())?.isInvalidated).toBe(true)
    expect(onReconnected).toHaveBeenCalledTimes(1)
  })

  it('a_restart_after_automatic_reconnect_gave_up_makes_every_answer_stale_too', async () => {
    vi.useFakeTimers()
    try {
      const queryClient = testQueryClient()
      queryClient.setQueryData(keys.standingApprovals.mine(), answer)
      const connection = fakeHubConnection()
      createHub({}, vi.fn(), { build: () => connection as never, queryClient })

      connection.drop()
      await vi.advanceTimersByTimeAsync(2_000)

      expect(connection.start).toHaveBeenCalled()
      expect(queryClient.getQueryState(keys.standingApprovals.mine())?.isInvalidated).toBe(true)
    } finally {
      vi.useRealTimers()
    }
  })

  it('a_hub_without_a_query_client_still_works', async () => {
    const connection = fakeHubConnection()
    const onReconnected = vi.fn()
    createHub({}, onReconnected, { build: () => connection as never })

    connection.push('standingApprovalTakenBack', { ruleId: 'r1' })
    connection.reconnect()

    expect(onReconnected).toHaveBeenCalledTimes(1)
  })

  it('start_opens_the_connection_without_joining_a_thread', async () => {
    const connection = fakeHubConnection()
    const hub = createHub({}, vi.fn(), { build: () => connection as never })

    await hub.start()

    expect(connection.start).toHaveBeenCalledTimes(1)
    expect(connection.invoke).not.toHaveBeenCalled()
    await hub.join('t1') // a thread joined later reuses the open connection
    expect(connection.start).toHaveBeenCalledTimes(1)
    expect(connection.invoke).toHaveBeenCalledWith('JoinThread', 't1')
  })

  it('a_start_that_fails_is_retried_rather_than_thrown', async () => {
    vi.useFakeTimers()
    try {
      const connection = fakeHubConnection()
      connection.start.mockRejectedValueOnce(new Error('offline'))
      const hub = createHub({}, vi.fn(), { build: () => connection as never })

      await expect(hub.start()).resolves.toBeUndefined()
      await vi.advanceTimersByTimeAsync(2_000)

      expect(connection.start).toHaveBeenCalledTimes(2)
      expect(connection.state).toBe('Connected')
    } finally {
      vi.useRealTimers()
    }
  })

  it('reports_visibility_changes_over_the_hub_connection', async () => {
    const connection = fakeHubConnection()
    const hub = createHub({}, vi.fn(), { build: () => connection as never })
    await hub.start()

    let state: DocumentVisibilityState = 'hidden'
    const descriptor = Object.getOwnPropertyDescriptor(document, 'visibilityState')
    Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => state })
    try {
      document.dispatchEvent(new Event('visibilitychange'))
      expect(connection.invoke).toHaveBeenCalledWith('SetVisibility', false)

      state = 'visible'
      document.dispatchEvent(new Event('visibilitychange'))
      expect(connection.invoke).toHaveBeenCalledWith('SetVisibility', true)
    } finally {
      await hub.stop()
      if (descriptor) Object.defineProperty(document, 'visibilityState', descriptor)
      else Reflect.deleteProperty(document, 'visibilityState')
    }
  })
})
