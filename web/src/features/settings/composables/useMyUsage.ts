import { useQuery } from '@tanstack/vue-query'
import { computed, shallowRef, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { getMyUsage } from '../usageApi'

export type UsageWindowDays = 7 | 30 | 90

export const USAGE_WINDOW_OPTIONS: readonly UsageWindowDays[] = [7, 30, 90]

function parseDays(raw: unknown): UsageWindowDays {
  const first = Array.isArray(raw) ? raw[0] : raw
  if (first === '7' || first === 7) return 7
  if (first === '90' || first === 90) return 90
  return 30
}

export function useMyUsage() {
  const route = useRoute()
  const router = useRouter()

  const days = shallowRef<UsageWindowDays>(parseDays(route.query.days))

  watch(
    () => route.query.days,
    (raw) => {
      const next = parseDays(raw)
      if (days.value !== next) days.value = next
    },
  )

  function setDays(next: UsageWindowDays) {
    days.value = next
    void router.replace({
      query: {
        ...route.query,
        days: next === 30 ? undefined : String(next),
      },
    })
  }

  const query = useQuery({
    queryKey: computed(() => keys.usage.mine(days.value)),
    queryFn: () => getMyUsage(days.value),
  })

  const summary = computed(() => query.data.value)

  const errorMessage = computed(() => {
    if (!query.error.value) return null
    return query.error.value instanceof ApiError
      ? query.error.value.message
      : 'Could not load your usage data.'
  })

  const cacheHitPct = (cached: number, input: number): string => {
    if (input <= 0) return '—'
    const pct = Math.min(100, Math.max(0, (cached / input) * 100))
    return `${pct.toFixed(0)}%`
  }

  const fmtInt = (n: number): string => n.toLocaleString('en-US')

  const fmtUsd = (n: number): string =>
    n > 0 && n < 0.01
      ? `$${n.toFixed(4)}`
      : n.toLocaleString('en-US', {
          style: 'currency',
          currency: 'USD',
          minimumFractionDigits: 2,
          maximumFractionDigits: 2,
        })

  const fmtResetDate = (iso: string): string => {
    const date = new Date(iso)
    if (Number.isNaN(date.getTime())) return iso
    return date.toLocaleDateString('en-US', {
      month: 'short',
      day: 'numeric',
      year: 'numeric',
      timeZone: 'UTC',
    }) + ' UTC'
  }

  return {
    days,
    setDays,
    query,
    summary,
    errorMessage,
    cacheHitPct,
    fmtInt,
    fmtUsd,
    fmtResetDate,
  }
}
