<script setup lang="ts">
import { useQuery } from '@tanstack/vue-query'
import { computed } from 'vue'
import { ApiError } from '@/shared/api/client'
import { shortWhen } from '@/shared/lib/time'
import { keys } from '@/shared/query/keys'
import { listRoomNotices } from '../api'
import { noticeText } from '../lib/roomNotices'

/**
 * What happened to a room, as plain lines (never a message, never an avatar): `latest` is the newest one, which closes the
 * open conversation; `all` is the whole list, under "Activity" in the room menu. A room the person is not in has none to read
 * (the server says 404), which reads as nothing rather than as a failure.
 */
const props = defineProps<{ roomId: string; mode: 'latest' | 'all' }>()

const query = useQuery({
  queryKey: computed(() => keys.lifecycle.notices(props.roomId)),
  queryFn: async () => {
    try {
      return await listRoomNotices(props.roomId)
    } catch (e) {
      if (e instanceof ApiError && e.status === 404) return []
      throw e
    }
  },
})
/** Newest first, as the server sends them, keeping only the kinds the design words. */
const lines = computed(() =>
  (Array.isArray(query.data.value) ? query.data.value : []).flatMap((n) => {
    const text = noticeText(n)
    return text ? [{ at: n.at, text }] : []
  }),
)
const shown = computed(() => (props.mode === 'latest' ? lines.value.slice(0, 1) : lines.value))
</script>

<template>
  <section v-if="shown.length" :aria-label="mode === 'all' ? 'Activity' : undefined" :class="mode === 'all' ? 'flex flex-col gap-1 px-1.5 py-1' : 'mt-6 text-center text-sm text-muted-foreground'">
    <h3 v-if="mode === 'all'" class="text-xs font-medium text-muted-foreground">Activity</h3>
    <p v-for="line in shown" :key="line.at + line.text" data-notice :class="mode === 'all' ? 'text-sm' : ''">
      <span class="break-words">{{ line.text }}</span>
      <time v-if="mode === 'all'" class="ml-1.5 text-xs text-muted-foreground tabular-nums" :datetime="line.at">{{ shortWhen(line.at) }}</time>
    </p>
  </section>
</template>
