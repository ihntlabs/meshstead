import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createHub } from '@/shared/realtime/hub'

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
