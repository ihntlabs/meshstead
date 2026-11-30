<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed } from 'vue'
import { listAgents } from '@/features/admin/api'
import { setMemoryBasic } from '@/features/settings/memoriesApi'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { listRemembered, type RememberedItem } from '../api'

/**
 * What was remembered in this chat, one muted line each, oldest first: what the server lets the signed-in person read (in a private
 * chat, only its person). Its person alone is offered the flip between shared in their rooms and private. A chat they can no
 * longer read (404) reads as nothing.
 */
const props = defineProps<{ threadId: string }>()
const queryClient = useQueryClient()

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

const mark = useMutation({
  mutationFn: (item: RememberedItem) => setMemoryBasic(item.id, !item.basic),
  // Settings' list and these lines both show the flag.
  onSuccess: () => queryClient.invalidateQueries({ queryKey: keys.memories.root() }),
})
</script>

<template>
  <section v-if="remembered.data.value?.length" aria-label="Remembered" class="mt-4 flex flex-col gap-1 text-sm text-muted-foreground">
    <p v-for="item in remembered.data.value" :key="`${item.kind}:${item.id}`" data-remembered class="flex flex-wrap items-center gap-x-2">
      <span class="break-words">{{ agentName(item.agent) }} remembered: {{ item.text }}{{ item.basic === null ? '' : item.basic ? ' (shared in your rooms)' : ' (private)' }}</span>
      <button
        v-if="item.canMark"
        type="button"
        class="min-h-9 underline hover:text-foreground disabled:opacity-50 pointer-coarse:min-h-11"
        :disabled="mark.isPending.value"
        @click="mark.mutate(item)"
      >{{ item.basic ? 'Keep private' : 'Share in my rooms' }}</button>
    </p>
  </section>
</template>
