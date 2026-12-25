import { computed, type MaybeRefOrGetter, toValue } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import type { PageTab } from '@/shared/ui/PageTabs.vue'

/** Keeps an active tab id in sync with `?tab=` while falling back to the first visible tab for non-matching or admin-only queries. */
export function useQueryTab(tabs: MaybeRefOrGetter<PageTab[]>, aliases?: Record<string, string>) {
  const route = useRoute()
  const router = useRouter()

  return computed({
    get() {
      const available = toValue(tabs)
      const q = typeof route.query.tab === 'string' ? route.query.tab : ''
      if (q && available.some((t) => t.id === q)) return q
      const aliased = q ? aliases?.[q] : undefined
      if (aliased && available.some((t) => t.id === aliased)) return aliased
      return available[0]?.id ?? ''
    },
    set(id: string) {
      const available = toValue(tabs)
      if (!available.some((t) => t.id === id)) return
      const nextQuery = { ...route.query }
      if (id === available[0]?.id) delete nextQuery.tab
      else nextQuery.tab = id
      void router.replace({ query: nextQuery })
    },
  })
}
