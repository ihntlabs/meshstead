import { ref } from 'vue'

const open = ref(false)

export function useQuickJump() {
  return {
    open,
    openQuickJump: () => {
      open.value = true
    },
    toggleQuickJump: () => {
      open.value = !open.value
    },
  }
}
