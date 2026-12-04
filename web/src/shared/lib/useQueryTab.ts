import { computed, type ComputedRef, unref } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import type { PageTab } from '@/shared/ui/PageTabs.vue'

/** Keeps an active tab id in sync with `?tab=` while falling back to the first visible tab for non-matching or admin-only queries. */
export function useQueryTab(tabs: ComputedRef<PageTab[]> | PageTab[]) {
  const route = useRoute()
  const router = useRouter()

  return computed({
    get() {
      const available = unref(tabs)
      const q = typeof route.query.tab === 'string' ? route.query.tab : ''
      if (q && available.some((t) => t.id === q)) return q
      return available[0]?.id ?? ''
    },
    set(id: string) {
      const available = unref(tabs)
      if (!available.some((t) => t.id === id)) return
      const nextQuery = { ...route.query }
      if (id === available[0]?.id) delete nextQuery.tab
      else nextQuery.tab = id
      void router.replace({ query: nextQuery })
    },
  })
}
