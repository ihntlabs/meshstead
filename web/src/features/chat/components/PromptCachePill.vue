<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { Flame } from '@lucide/vue'
import { useIntervalFn, useMediaQuery, useTimestamp } from '@vueuse/core'
import { Popover, PopoverContent, PopoverTrigger } from '@/shared/ui/popover'
import { Sheet, SheetContent, SheetDescription, SheetHeader, SheetTitle } from '@/shared/ui/sheet'
import type { PromptCacheEntry } from '../types'

const props = defineProps<{
  entries: PromptCacheEntry[]
  agentName?: (id: string) => string
}>()

const open = ref(false)
const isDesktop = useMediaQuery('(min-width: 640px)')

// Anchor each entry's deadline independently using clientDeadlineMs (or per-entry first-seen time)
// so pushing a new agent entry never resets existing agents' countdowns.
const fallbackDeadlines = new Map<string, number>()
function deadlineFor(entry: PromptCacheEntry): number {
  if (entry.clientDeadlineMs != null) return entry.clientDeadlineMs
  const key = `${entry.agent}\0${entry.warmUntil}\0${entry.expiresInSeconds}`
  let deadline = fallbackDeadlines.get(key)
  if (deadline === undefined) {
    deadline = Date.now() + Math.max(0, entry.expiresInSeconds) * 1000
    fallbackDeadlines.set(key, deadline)
  }
  return deadline
}

watch(
  () => props.entries,
  (entries) => {
    const activeKeys = new Set(entries.map((e) => `${e.agent}\0${e.warmUntil}\0${e.expiresInSeconds}`))
    for (const key of fallbackDeadlines.keys()) {
      if (!activeKeys.has(key)) fallbackDeadlines.delete(key)
    }
  },
  { immediate: true, deep: true },
)

const { timestamp, pause, resume } = useTimestamp({
  controls: true,
  scheduler: (cb) => useIntervalFn(cb, 1000),
})

const warmEntries = computed(() =>
  props.entries
    .map((entry) => {
      const deadlineMs = deadlineFor(entry)
      const remainingSeconds = Math.max(0, Math.ceil((deadlineMs - timestamp.value) / 1000))
      return { entry, remainingSeconds }
    })
    .filter((item) => item.remainingSeconds > 0)
    .sort((a, b) => b.remainingSeconds - a.remainingSeconds),
)

watch(
  () => warmEntries.value.length > 0,
  (hasWarm) => {
    if (hasWarm) resume()
    else pause()
  },
  { immediate: true },
)

const primary = computed(() => warmEntries.value[0] ?? null)

function formatCountdown(seconds: number): string {
  const mins = Math.floor(seconds / 60)
  const secs = seconds % 60
  return `${String(mins).padStart(2, '0')}:${String(secs).padStart(2, '0')}`
}

function formatTtl(ttlSeconds: number): string {
  return ttlSeconds >= 3600 ? '1h' : `${Math.round(ttlSeconds / 60)}m`
}

function labelForAgent(id: string): string {
  return props.agentName ? props.agentName(id) : id
}
</script>

<template>
  <template v-if="primary">
    <Popover v-if="isDesktop" v-model:open="open">
      <PopoverTrigger as-child>
        <button
          type="button"
          data-prompt-cache-pill
          class="inline-flex shrink-0 items-center gap-1.5 rounded-full border border-border/70 bg-muted/60 px-2.5 py-0.5 text-xs font-medium text-foreground transition-colors hover:bg-muted focus-visible:outline-2 focus-visible:outline-ring"
          :aria-label="`Prompt cache warm, ${formatCountdown(primary.remainingSeconds)} remaining`"
        >
          <span class="size-1.5 rounded-full bg-status-success" aria-hidden="true" />
          <Flame class="size-3.5 text-status-success" aria-hidden="true" />
          <span class="hidden sm:inline text-muted-foreground">Cache</span>
          <span class="tabular-nums">{{ formatCountdown(primary.remainingSeconds) }}</span>
        </button>
      </PopoverTrigger>
      <PopoverContent align="end" class="w-80 max-w-[calc(100vw-2rem)] p-3">
        <div class="space-y-2.5">
          <div class="flex items-center justify-between gap-2">
            <h3 class="text-xs font-semibold uppercase tracking-wide text-muted-foreground">
              Prompt Cache
            </h3>
            <span class="text-xs text-muted-foreground">
              {{ warmEntries.length }} warm
            </span>
          </div>
          <ul class="space-y-2">
            <li
              v-for="{ entry, remainingSeconds } in warmEntries"
              :key="entry.agent"
              class="rounded-md border border-border/60 bg-muted/30 p-2 text-xs"
            >
              <div class="flex items-center justify-between gap-2">
                <span class="truncate font-medium text-foreground">{{ labelForAgent(entry.agent) }}</span>
                <span class="shrink-0 font-mono tabular-nums text-status-success">
                  {{ formatCountdown(remainingSeconds) }}
                </span>
              </div>
              <div class="mt-1 flex flex-wrap items-center gap-x-2 gap-y-0.5 text-[0.7rem] text-muted-foreground">
                <span>{{ entry.tier }} · {{ formatTtl(entry.ttlSeconds) }}</span>
                <span class="truncate">{{ entry.model || entry.provider }}</span>
              </div>
              <div
                v-if="entry.lastCacheReadTokens != null || entry.lastCacheCreationTokens != null"
                class="mt-1 flex flex-wrap gap-x-3 text-[0.7rem] tabular-nums text-muted-foreground"
              >
                <span v-if="entry.lastCacheReadTokens != null">
                  Read: {{ entry.lastCacheReadTokens.toLocaleString() }}
                </span>
                <span v-if="entry.lastCacheCreationTokens != null">
                  Write: {{ entry.lastCacheCreationTokens.toLocaleString() }}
                </span>
              </div>
            </li>
          </ul>
        </div>
      </PopoverContent>
    </Popover>

    <template v-else>
      <button
        type="button"
        data-prompt-cache-pill
        class="inline-flex shrink-0 items-center gap-1 rounded-full border border-border/70 bg-muted/60 px-2 py-0.5 pointer-coarse:min-h-8 pointer-coarse:py-1.5 text-xs font-medium text-foreground transition-colors hover:bg-muted focus-visible:outline-2 focus-visible:outline-ring"
        :aria-label="`Prompt cache warm, ${formatCountdown(primary.remainingSeconds)} remaining`"
        @click="open = true"
      >
        <Flame class="size-3.5 text-status-success" aria-hidden="true" />
        <span class="tabular-nums">{{ formatCountdown(primary.remainingSeconds) }}</span>
      </button>

      <Sheet v-model:open="open">
        <SheetContent side="bottom" class="max-h-[80vh] rounded-t-xl px-4 pb-6">
          <SheetHeader class="pb-2 text-left">
            <SheetTitle>Prompt Cache</SheetTitle>
            <SheetDescription>{{ warmEntries.length }} warm prefix{{ warmEntries.length === 1 ? '' : 'es' }}</SheetDescription>
          </SheetHeader>
          <ul class="space-y-2">
            <li
              v-for="{ entry, remainingSeconds } in warmEntries"
              :key="entry.agent"
              class="rounded-md border border-border/60 bg-muted/30 p-3 text-xs"
            >
              <div class="flex items-center justify-between gap-2">
                <span class="truncate font-medium text-foreground">{{ labelForAgent(entry.agent) }}</span>
                <span class="shrink-0 font-mono tabular-nums text-status-success">
                  {{ formatCountdown(remainingSeconds) }}
                </span>
              </div>
              <div class="mt-1 flex flex-wrap items-center gap-x-2 gap-y-0.5 text-[0.75rem] text-muted-foreground">
                <span>{{ entry.tier }} · {{ formatTtl(entry.ttlSeconds) }}</span>
                <span class="truncate">{{ entry.model || entry.provider }}</span>
              </div>
              <div
                v-if="entry.lastCacheReadTokens != null || entry.lastCacheCreationTokens != null"
                class="mt-1 flex flex-wrap gap-x-3 text-[0.75rem] tabular-nums text-muted-foreground"
              >
                <span v-if="entry.lastCacheReadTokens != null">
                  Read: {{ entry.lastCacheReadTokens.toLocaleString() }}
                </span>
                <span v-if="entry.lastCacheCreationTokens != null">
                  Write: {{ entry.lastCacheCreationTokens.toLocaleString() }}
                </span>
              </div>
            </li>
          </ul>
        </SheetContent>
      </Sheet>
    </template>
  </template>
</template>
