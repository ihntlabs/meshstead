import { ref } from 'vue'

/**
 * Words another page wants typed into a room's composer when it opens: "Edit in chat" on the Jobs page sends someone to their
 * private chat with the start of a sentence already there. The draft belongs to one room and is handed over once.
 */
const pending = ref<{ roomId: string; text: string } | null>(null)

/** Leave `text` for the composer of `roomId` to pick up when that room opens. */
export function setPendingDraft(roomId: string, text: string) {
  pending.value = { roomId, text }
}

/** The draft waiting for `roomId`, which is then gone; null when there is none for that room. */
export function takePendingDraft(roomId: string | null): string | null {
  if (!roomId || pending.value?.roomId !== roomId) return null
  const { text } = pending.value
  pending.value = null
  return text
}

/** Drop any queued draft (e.g. on sign-out or person switch). */
export function clearPendingDraft() {
  pending.value = null
}
