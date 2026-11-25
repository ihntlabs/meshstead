<script setup lang="ts">
import { Brain } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { listAgents } from '@/features/admin/api'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import { editMemory, forgetMemory, listMemories, type Memory } from '../memoriesApi'

const queryClient = useQueryClient()
const memories = useQuery({ queryKey: keys.memories.mine(), queryFn: listMemories })
const agents = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const agentName = (id: string) => agents.data.value?.find((a) => a.id === id)?.displayName ?? id

const editing = ref<{ id: string; text: string } | null>(null)
const forgetting = ref<Memory | null>(null)
const refresh = () => queryClient.invalidateQueries({ queryKey: keys.memories.root() })

const save = useMutation({
  mutationFn: ({ id, text }: { id: string; text: string }) => editMemory(id, text),
  onSuccess: () => {
    editing.value = null
    return refresh()
  },
})
const forget = useMutation({
  mutationFn: (id: string) => forgetMemory(id),
  onSuccess: refresh,
  onSettled: () => {
    forgetting.value = null
  },
})

const error = computed(() => {
  const e = save.error.value ?? forget.error.value ?? memories.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Something went wrong. Try again.'
})
const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')
</script>

<template>
  <AdminPage
    title="Memory"
    description="What your agents remember about you from your private chats. Every agent you talk with can use it, and nobody else's chats can. Forgetting one removes the note, not messages that already mention it."
  >
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>

    <div v-if="memories.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading your memories">
      <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>

    <Empty v-else-if="memories.data.value && !memories.data.value.length" data-empty>
      <EmptyHeader>
        <EmptyMedia variant="icon"><Brain /></EmptyMedia>
        <EmptyTitle>Nothing yet</EmptyTitle>
        <EmptyDescription>Ask an agent to remember something, and it will be here.</EmptyDescription>
      </EmptyHeader>
    </Empty>

    <ul v-else-if="memories.data.value" class="flex flex-col gap-3">
      <li v-for="memory in memories.data.value" :key="memory.id" data-memory class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft sm:flex-row sm:items-center sm:justify-between">
        <form v-if="editing?.id === memory.id" class="flex min-w-0 flex-1 gap-2" @submit.prevent="save.mutate(editing)">
          <Input v-model="editing.text" class="min-w-0 flex-1" maxlength="500" aria-label="Memory" />
          <Button type="submit" size="sm" class="min-h-9 pointer-coarse:min-h-11" :disabled="save.isPending.value || !editing.text.trim()">Save</Button>
          <Button type="button" variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" @click="editing = null">Cancel</Button>
        </form>
        <template v-else>
          <div class="min-w-0">
            <p class="text-[0.9375rem] break-words text-foreground">{{ memory.text }}</p>
            <p class="text-sm text-muted-foreground">{{ agentName(memory.agent) }} · {{ date(memory.at) }}</p>
          </div>
          <div class="flex shrink-0 gap-2">
            <Button variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" data-edit @click="editing = { id: memory.id, text: memory.text }">Edit</Button>
            <Button variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" data-forget @click="forgetting = memory">Forget</Button>
          </div>
        </template>
      </li>
    </ul>

    <Dialog :open="forgetting !== null" @update:open="(open) => { if (!open) forgetting = null }">
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Forget this?</DialogTitle>
          <DialogDescription>{{ forgetting?.text }}</DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button variant="outline" @click="forgetting = null">Keep it</Button>
          <Button variant="destructive" data-confirm :disabled="forget.isPending.value" @click="forgetting && forget.mutate(forgetting.id)">Forget</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </AdminPage>
</template>
