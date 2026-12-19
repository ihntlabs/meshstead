import type { QueryClient, QueryKey } from '@tanstack/vue-query'
import { keys } from './keys'

/**
 * Which cached answers a hub event makes stale. An event does not carry data: it says "this changed", the page that
 * shows it asks the server again, and the answer comes back through the same query as any other load. To make a new
 * event refresh a query, add one line here (the event name as the server sends it, and the key to invalidate).
 */
export const invalidatedBy: Record<string, () => readonly QueryKey[]> = {
  /** An admin took one of the signed-in person's standing rules back, so their settings page must show it gone. */
  standingApprovalTakenBack: () => [keys.standingApprovals.mine()],
  /** A Kanban board or card changed in the signed-in person's org. */
  boardChanged: () => [keys.boards.root()],
  /** A shared list changed in the signed-in person's org. */
  listChanged: () => [keys.lists.root()],
  /** One of the signed-in person's paired devices connected, disconnected, paused, resumed, renamed, or was revoked. */
  devicesChanged: () => [keys.devices.root(), keys.agents.root(), keys.rooms.root()],
}

/**
 * Connects the hub's events to the query client. `onEvent` is called with the name of each event the hub receives,
 * and `onReconnected` runs after the connection came back.
 */
export function hubInvalidations(client: QueryClient) {
  return {
    events: Object.keys(invalidatedBy),
    onEvent(event: string) {
      const queryKeys = invalidatedBy[event]?.()
      if (!queryKeys) return
      for (const queryKey of queryKeys) {
        void client.invalidateQueries({ queryKey })
      }
    },
    /** Anything that happened while the connection was down was missed, so every answer is treated as stale. */
    onReconnected() {
      void client.invalidateQueries()
    },
  }
}
