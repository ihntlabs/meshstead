import { HubConnectionBuilder, HubConnectionState, LogLevel, type HubConnection } from '@microsoft/signalr'

export type HubHandlers = Record<string, (payload: never) => void>

/**
 * The chat hub connection: automatic reconnect, and on reconnect the caller re-joins whatever it
 * had open (the server forgets group membership when a connection drops).
 */
export function createHub(handlers: HubHandlers, onReconnected: () => void, url = '/hubs/chat') {
  const connection: HubConnection = new HubConnectionBuilder()
    .withUrl(url)
    .withAutomaticReconnect([0, 1000, 3000, 5000, 10000, 15000, 30000])
    .configureLogging(LogLevel.Warning)
    .build()

  for (const [event, handler] of Object.entries(handlers)) connection.on(event, handler as (p: unknown) => void)
  connection.onreconnected(() => onReconnected())

  let starting: Promise<void> | null = null
  async function ensureStarted() {
    if (connection.state === HubConnectionState.Connected) return
    starting ??= connection.start().finally(() => (starting = null))
    await starting
  }

  return {
    async join(threadId: string) {
      await ensureStarted()
      await connection.invoke('JoinThread', threadId)
    },
    async leave(threadId: string) {
      if (connection.state === HubConnectionState.Connected) await connection.invoke('LeaveThread', threadId)
    },
    stop: () => connection.stop(),
  }
}
