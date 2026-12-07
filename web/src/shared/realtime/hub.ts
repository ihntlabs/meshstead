import { HubConnectionBuilder, HubConnectionState, LogLevel, type HubConnection } from '@microsoft/signalr'
import type { QueryClient } from '@tanstack/vue-query'
import { notifyIfAppUpdated } from '@/shared/lib/appVersionCheck'
import { hubInvalidations } from '@/shared/query/hubInvalidation'

export type HubHandlers = Record<string, (payload: never) => void>

type Options = {
  url?: string
  /** For tests: supply the connection instead of building a real one. */
  build?: () => HubConnection
  /**
   * The query client whose cached answers the hub's events make stale (see `hubInvalidation.ts` for which events do what).
   * After any reconnect every cached answer is made stale. Without it the hub only calls the handlers it was given.
   */
  queryClient?: QueryClient
}

/** After automatic reconnect gives up (a sleeping phone, a server restart), keep trying at this pace. */
const RESTART_DELAYS_MS = [2_000, 5_000, 10_000, 30_000]

/**
 * The chat hub connection. SignalR's automatic reconnect covers short blips; when it gives up we keep
 * restarting, and also try again as soon as the page becomes visible. After any reconnect or restart
 * the caller re-joins what it had open (the server forgets group membership when a connection drops).
 */
export function createHub(handlers: HubHandlers, onReconnected: () => void, options: Options = {}) {
  const connection: HubConnection =
    options.build?.() ??
    new HubConnectionBuilder()
      .withUrl(options.url ?? '/hubs/chat')
      .withAutomaticReconnect([0, 1000, 3000, 5000, 10000, 15000, 30000])
      .configureLogging(LogLevel.Warning)
      .build()

  for (const [event, handler] of Object.entries(handlers)) connection.on(event, handler as (p: unknown) => void)

  const invalidations = options.queryClient ? hubInvalidations(options.queryClient) : null
  for (const event of invalidations?.events ?? []) connection.on(event, () => invalidations!.onEvent(event))
  // Whichever way the connection came back, the caller re-joins what it had open and cached answers are refetched.
  const syncVisibility = (onlyWhenHidden = false) => {
    if (typeof document === 'undefined' || connection.state !== HubConnectionState.Connected) return
    const visible = document.visibilityState === 'visible'
    if (onlyWhenHidden && visible) return
    void Promise.resolve(connection.invoke('SetVisibility', visible)).catch(() => {})
  }

  const reconnected = () => {
    invalidations?.onReconnected()
    syncVisibility(true)
    onReconnected()
    void notifyIfAppUpdated()
  }
  connection.onreconnected(reconnected)

  let stopped = false
  let starting: Promise<void> | null = null
  let restartTimer: ReturnType<typeof setTimeout> | null = null

  async function ensureStarted() {
    if (connection.state === HubConnectionState.Connected) return
    starting ??= connection.start().finally(() => (starting = null))
    await starting
    syncVisibility(true)
  }

  function scheduleRestart(attempt = 0) {
    if (stopped || restartTimer) return
    const delay = RESTART_DELAYS_MS[Math.min(attempt, RESTART_DELAYS_MS.length - 1)]
    restartTimer = setTimeout(async () => {
      restartTimer = null
      if (stopped || connection.state !== HubConnectionState.Disconnected) return
      try {
        await ensureStarted()
        reconnected()
      } catch {
        scheduleRestart(attempt + 1)
      }
    }, delay)
  }

  connection.onclose(() => scheduleRestart())

  const onVisibilityChange = () => {
    if (stopped) return
    if (document.visibilityState === 'visible' && connection.state === HubConnectionState.Disconnected) {
      if (restartTimer) clearTimeout(restartTimer)
      restartTimer = null
      scheduleRestart()
    }
    syncVisibility(false)
  }
  if (typeof document !== 'undefined') document.addEventListener('visibilitychange', onVisibilityChange)

  return {
    /**
     * Opens the connection without joining a thread, so events meant for the person (not for a thread) arrive on any
     * page. A start that fails is retried at the restart pace instead of being thrown.
     */
    async start() {
      try {
        await ensureStarted()
      } catch {
        scheduleRestart()
      }
    },
    async join(threadId: string) {
      await ensureStarted()
      await connection.invoke('JoinThread', threadId)
    },
    async leave(threadId: string) {
      if (connection.state === HubConnectionState.Connected) await connection.invoke('LeaveThread', threadId)
    },
    async stop() {
      stopped = true
      if (restartTimer) clearTimeout(restartTimer)
      if (typeof document !== 'undefined') document.removeEventListener('visibilitychange', onVisibilityChange)
      await connection.stop()
    },
  }
}
