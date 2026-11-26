<script setup lang="ts">
import { Brain } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import { RouterLink } from 'vue-router'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { listAgents } from '@/features/admin/api'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import { editMemory, forgetLearned, forgetMemory, listLearned, listMemories, type LearnedMemory, type Memory, shareMemory } from '../memoriesApi'

const queryClient = useQueryClient()
const memories = useQuery({ queryKey: keys.memories.mine(), queryFn: listMemories })
const learned = useQuery({ queryKey: keys.memories.learned(), queryFn: listLearned })
const agents = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const agentName = (id: string) => agents.data.value?.find((a) => a.id === id)?.displayName ?? id
const who = (m: Memory) => (m.allAgents ? 'All my agents' : m.agent ? `Only ${agentName(m.agent)}` : 'No agent')
const fromText = (m: LearnedMemory) =>
  m.from.kind === 'private' ? 'From your private chat' : m.from.kind === 'deleted' ? 'From a deleted chat' : `From ${m.from.roomName}`

const editing = ref<{ id: string; text: string } | null>(null)
const forgetting = ref<{ kind: 'note' | 'learned'; id: string; text: string } | null>(null)
const refresh = () => queryClient.invalidateQueries({ queryKey: keys.memories.root() })

const save = useMutation({
  mutationFn: ({ id, text }: { id: string; text: string }) => editMemory(id, text),
  onSuccess: () => {
    editing.value = null
    return refresh()
  },
})
const share = useMutation({
  mutationFn: ({ id, allAgents }: { id: string; allAgents: boolean }) => shareMemory(id, allAgents),
  onSuccess: refresh,
})
const forget = useMutation({
  mutationFn: ({ kind, id }: { kind: 'note' | 'learned'; id: string }) => (kind === 'learned' ? forgetLearned(id) : forgetMemory(id)),
  onSuccess: refresh,
  onSettled: () => {
    forgetting.value = null
  },
})

const error = computed(() => {
  const e = save.error.value ?? share.error.value ?? forget.error.value ?? memories.error.value ?? learned.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Something went wrong. Try again.'
})
const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')
</script>

<template>
  <AdminPage
    title="Memory"
    description="What your agents learned from your chats, and the notes they were asked to keep. Something learned in a room is used only where everyone listening can read that room; something you said in private stays in your private chats. Off the record, in a chat's menu, stops anything being learned from it. Forgetting stops new use; replies already given keep what they said."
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
            <p data-who class="text-sm text-muted-foreground">{{ who(memory) }} · {{ date(memory.at) }}</p>
            <label data-all-agents class="mt-2 flex min-h-9 cursor-pointer items-center gap-2 text-sm pointer-coarse:min-h-11">
              <Checkbox :model-value="memory.allAgents" :disabled="share.isPending.value" @update:model-value="(v) => share.mutate({ id: memory.id, allAgents: v === true })" />
              Share with all my agents
            </label>
          </div>
          <div class="flex shrink-0 gap-2">
            <Button variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" data-edit @click="editing = { id: memory.id, text: memory.text }">Edit</Button>
            <Button variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" data-forget @click="forgetting = { kind: 'note', id: memory.id, text: memory.text }">Forget</Button>
          </div>
        </template>
      </li>
    </ul>

    <section aria-labelledby="learned-heading" class="mt-6 flex flex-col gap-3">
      <h2 id="learned-heading" class="text-base font-semibold text-foreground">Learned from your chats</h2>

      <div v-if="learned.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading learned memories">
        <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${90 - n * 12}%` }" />
      </div>

      <p v-else-if="learned.data.value && !learned.data.value.length" data-learned-empty class="rounded-2xl border bg-card px-4 py-3 text-sm text-muted-foreground">
        Nothing learned from chats yet.
      </p>

      <ul v-else-if="learned.data.value" class="flex flex-col gap-3">
        <li v-for="item in learned.data.value" :key="item.id" data-learned class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft sm:flex-row sm:items-center sm:justify-between">
          <div class="min-w-0">
            <p class="text-[0.9375rem] break-words text-foreground">{{ item.text }}</p>
            <p data-learned-meta class="text-sm text-muted-foreground">
              {{ agentName(item.agent) }} · {{ date(item.at) }} ·
              <span v-if="item.from.kind === 'deleted'">{{ fromText(item) }}</span>
              <RouterLink v-else :to="`/rooms/${item.from.roomId}/threads/${item.from.threadId}`" class="underline hover:text-foreground">
                {{ fromText(item) }}
              </RouterLink>
            </p>
          </div>
          <div class="flex shrink-0 gap-2">
            <Button variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" data-forget-learned @click="forgetting = { kind: 'learned', id: item.id, text: item.text }">Forget</Button>
          </div>
        </li>
      </ul>
    </section>

    <Dialog :open="forgetting !== null" @update:open="(open) => { if (!open) forgetting = null }">
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Forget this?</DialogTitle>
          <DialogDescription>{{ forgetting?.text }}</DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button variant="outline" @click="forgetting = null">Keep it</Button>
          <Button variant="destructive" data-confirm :disabled="forget.isPending.value" @click="forgetting && forget.mutate({ kind: forgetting.kind, id: forgetting.id })">Forget</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </AdminPage>
</template>
