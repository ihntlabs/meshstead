<script setup lang="ts">
import { ChevronRight } from '@lucide/vue'
import { useQuery } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import { listAgents } from '@/features/admin/api'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { listRemembered, type RememberedItem } from '../api'
import { useChat } from '../store'

/**
 * What was remembered in this chat, oldest first: what the server lets the signed-in person read (in a private
 * chat, only its person). A chat they can no longer read (404) reads as nothing. A single item renders inline as a
 * quiet line; two or more collapse into a single summary toggle so multi-agent rooms don't clutter the thread.
 */
const props = defineProps<{ threadId?: string; items?: RememberedItem[] }>()
const chat = useChat()

const remembered = useQuery({
  queryKey: computed(() => keys.memories.remembered(props.threadId ?? '')),
  queryFn: async () => {
    try {
      return await listRemembered(props.threadId!)
    } catch (e) {
      if (e instanceof ApiError && e.status === 404) return []
      throw e
    }
  },
  enabled: computed(() => !props.items && Boolean(props.threadId)),
})
const agents = useQuery({
  queryKey: keys.agents.all(),
  queryFn: listAgents,
  enabled: computed(() => !props.items),
})
const agentName = (id: string) =>
  agents.data.value?.find((a) => a.id === id)?.displayName
  ?? chat.agents.find((a) => a.id === id)?.displayName
  ?? id

const items = computed(() => props.items ?? remembered.data.value ?? [])
const expanded = ref(false)

const summary = computed(() => {
  const count = items.value.length
  const names = [...new Set(items.value.map((i) => agentName(i.agent)))]
  const who =
    names.length <= 1
      ? (names[0] ?? '')
      : names.length === 2
        ? `${names[0]} and ${names[1]}`
        : `${names[0]}, ${names[1]}, and ${names.length - 2} ${names.length - 2 === 1 ? 'other' : 'others'}`
  return `${who} remembered ${count} items`
})
</script>

<template>
  <section v-if="items.length === 1" aria-label="Remembered" :class="props.items ? 'my-1.5 flex flex-col gap-1 text-sm text-muted-foreground' : 'mt-4 flex flex-col gap-1 text-sm text-muted-foreground'">
    <p v-for="item in items" :key="`${item.kind}:${item.id}`" data-remembered class="flex flex-wrap items-center gap-x-2">
      <span class="break-words">{{ agentName(item.agent) }} remembered: {{ item.text }}</span>
    </p>
  </section>

  <section v-else-if="items.length > 1" aria-label="Remembered" :class="props.items ? 'my-1.5 flex flex-col gap-2 text-sm text-muted-foreground' : 'mt-4 flex flex-col gap-2 text-sm text-muted-foreground'">
    <button
      type="button"
      data-remembered-toggle
      :aria-expanded="expanded"
      class="flex w-fit items-center gap-1.5 rounded-lg py-0.5 text-left transition-colors hover:text-foreground focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
      @click="expanded = !expanded"
    >
      <ChevronRight :class="['size-3.5 shrink-0 transition-transform', expanded && 'rotate-90']" aria-hidden="true" />
      <span>{{ summary }}</span>
    </button>

    <div
      v-if="expanded"
      class="flex flex-col gap-1 rounded-xl border border-border/60 bg-muted/30 px-3 py-2"
    >
      <p v-for="item in items" :key="`${item.kind}:${item.id}`" data-remembered class="flex flex-wrap items-center gap-x-2">
        <span class="break-words">{{ agentName(item.agent) }} remembered: {{ item.text }}</span>
      </p>
    </div>
  </section>
</template>
