import { ref } from 'vue'

const open = ref(false)
const scopedRoomId = ref<string | null>(null)

export function useQuickJump() {
  return {
    open,
    scopedRoomId,
    openQuickJump: (opts?: { roomId?: string | null } | Event) => {
      scopedRoomId.value = opts && 'roomId' in opts ? (opts.roomId ?? null) : null
      open.value = true
    },
    toggleQuickJump: () => {
      if (!open.value) scopedRoomId.value = null
      open.value = !open.value
    },
  }
}
