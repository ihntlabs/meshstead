<script setup lang="ts">
import { useQuery } from '@tanstack/vue-query'
import { computed } from 'vue'
import { listAgents } from '@/features/admin/api'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { listRemembered } from '../api'

/**
 * What was remembered in this chat, one muted line each, oldest first: what the server lets the signed-in person read (in a private
 * chat, only its person). A chat they can no longer read (404) reads as nothing.
 */
const props = defineProps<{ threadId: string }>()

const remembered = useQuery({
  queryKey: computed(() => keys.memories.remembered(props.threadId)),
  queryFn: async () => {
    try {
      return await listRemembered(props.threadId)
    } catch (e) {
      if (e instanceof ApiError && e.status === 404) return []
      throw e
    }
  },
})
const agents = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const agentName = (id: string) => agents.data.value?.find((a) => a.id === id)?.displayName ?? id
</script>

<template>
  <section v-if="remembered.data.value?.length" aria-label="Remembered" class="mt-4 flex flex-col gap-1 text-sm text-muted-foreground">
    <p v-for="item in remembered.data.value" :key="`${item.kind}:${item.id}`" data-remembered class="flex flex-wrap items-center gap-x-2">
      <span class="break-words">{{ agentName(item.agent) }} remembered: {{ item.text }}</span>
    </p>
  </section>
</template>
