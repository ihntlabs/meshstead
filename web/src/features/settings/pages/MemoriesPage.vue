<script setup lang="ts">
import { Brain, ChevronDown, Download, Upload } from '@lucide/vue'
import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { refDebounced } from '@vueuse/core'
import { computed, ref } from 'vue'
import { RouterLink } from 'vue-router'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { listAgents } from '@/features/admin/api'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { DropdownMenu, DropdownMenuContent, DropdownMenuItem, DropdownMenuTrigger } from '@/shared/ui/dropdown-menu'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { editMemory, exportMemoriesUrl, forgetLearned, forgetMemory, type KnownItem, listKnown, shareMemory } from '../memoriesApi'
import MemoryImportDialog from '../components/MemoryImportDialog.vue'

const ALL = 'all'

const queryClient = useQueryClient()
const agents = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const agentName = (id: string) => agents.data.value?.find((a) => a.id === id)?.displayName ?? id

const search = ref('')
const searched = refDebounced(search, 300)
const agent = ref(ALL)
const from = ref(ALL)
const filter = computed(() => ({
  q: searched.value.trim() || undefined,
  agent: agent.value === ALL ? undefined : agent.value,
  from: from.value === ALL ? undefined : from.value,
}))

const known = useInfiniteQuery({
  queryKey: computed(() => keys.memories.known(filter.value)),
  queryFn: ({ pageParam }) => listKnown(filter.value, pageParam),
  initialPageParam: null as string | null,
  getNextPageParam: (last) => last.next,
})
const items = computed(() => known.data.value?.pages.flatMap((p) => p.items) ?? [])

/** The rooms seen so far, for the where filter: the list itself says where things came from. */
const rooms = computed(() => {
  const seen = new Map<string, string>()
  for (const i of items.value) if (i.from?.kind === 'room') seen.set(i.from.roomId, i.from.roomName)
  return [...seen].map(([id, name]) => ({ id, name }))
})
const agentChoices = computed(() => agents.data.value ?? [])

const who = (m: KnownItem) => (m.allAgents ? 'All my agents' : m.agent ? `Only ${agentName(m.agent)}` : 'No agent')
const fromText = (m: KnownItem) =>
  m.from?.kind === 'private' ? 'From your private chat' : `From ${m.from?.roomName ?? ''}`

const editing = ref<{ id: string; text: string } | null>(null)
const forgetting = ref<{ kind: 'note' | 'learned'; id: string; text: string } | null>(null)
const importOpen = ref(false)
// Forgetting or editing restarts the list from its first page: a row that moved is never skipped.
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
  const e = save.error.value ?? share.error.value ?? forget.error.value ?? known.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Something went wrong. Try again.'
})
const filtered = computed(() => !!filter.value.q || !!filter.value.agent || !!filter.value.from)
const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')
</script>

<template>
  <AdminPage
    title="What agents know"
    description="Notes and facts your agents learned from chats, scoped to the rooms where they were shared. Use Off the record in a chat menu to prevent learning, or forget an item to stop future use."
  >
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>

    <div class="flex flex-wrap items-center justify-end gap-2">
      <Button type="button" variant="outline" size="sm" data-open-import @click="importOpen = true">
        <Upload class="mr-1.5 size-4" />
        Import
      </Button>
      <DropdownMenu>
        <DropdownMenuTrigger as-child>
          <Button type="button" variant="outline" size="sm" data-export-menu>
            <Download class="mr-1.5 size-4" />
            Export
            <ChevronDown class="ml-1 size-4" />
          </Button>
        </DropdownMenuTrigger>
        <DropdownMenuContent align="end">
          <DropdownMenuItem as-child>
            <a :href="exportMemoriesUrl('json')" download="meshstead-memories.json" data-export-json>Export as JSON</a>
          </DropdownMenuItem>
          <DropdownMenuItem as-child>
            <a :href="exportMemoriesUrl('markdown')" download="meshstead-memories.md" data-export-markdown>Export as Markdown</a>
          </DropdownMenuItem>
        </DropdownMenuContent>
      </DropdownMenu>
    </div>

    <div class="flex flex-col gap-2 sm:flex-row">
      <Input v-model="search" data-search type="search" class="min-w-0 flex-1" placeholder="Search what agents know" aria-label="Search what agents know" maxlength="200" />
      <Select v-model="agent">
        <SelectTrigger data-agent-filter class="sm:w-44" aria-label="Agent"><SelectValue /></SelectTrigger>
        <SelectContent>
          <SelectGroup>
            <SelectItem :value="ALL">All agents</SelectItem>
            <SelectItem v-for="a in agentChoices" :key="a.id" :value="a.id">{{ a.displayName }}</SelectItem>
          </SelectGroup>
        </SelectContent>
      </Select>
      <Select v-model="from">
        <SelectTrigger data-from-filter class="sm:w-44" aria-label="Where"><SelectValue /></SelectTrigger>
        <SelectContent>
          <SelectGroup>
            <SelectItem :value="ALL">Everywhere</SelectItem>
            <SelectItem value="private">Private chats</SelectItem>
            <SelectItem v-for="r in rooms" :key="r.id" :value="`room:${r.id}`">{{ r.name }}</SelectItem>
          </SelectGroup>
        </SelectContent>
      </Select>
    </div>

    <div v-if="known.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading what agents know">
      <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>

    <Empty v-else-if="!items.length" data-empty>
      <EmptyHeader>
        <EmptyMedia variant="icon"><Brain /></EmptyMedia>
        <EmptyTitle>{{ filtered ? 'Nothing matches' : 'Nothing yet' }}</EmptyTitle>
        <EmptyDescription>{{ filtered ? 'Try other words, or every agent and every place.' : 'Nothing yet. Agents learn from your chats after they go quiet.' }}</EmptyDescription>
      </EmptyHeader>
    </Empty>

    <ul v-else class="flex flex-col gap-3">
      <li
        v-for="item in items"
        :key="`${item.kind}:${item.id}`"
        :data-memory="item.kind === 'note' ? '' : undefined"
        :data-learned="item.kind === 'learned' ? '' : undefined"
        class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft sm:flex-row sm:items-center sm:justify-between"
      >
        <form v-if="item.kind === 'note' && editing?.id === item.id" class="flex min-w-0 flex-1 gap-2" @submit.prevent="save.mutate(editing)">
          <Input v-model="editing.text" class="min-w-0 flex-1" maxlength="500" aria-label="Memory" />
          <Button type="submit" size="sm" class="min-h-9 pointer-coarse:min-h-11" :disabled="save.isPending.value || !editing.text.trim()">Save</Button>
          <Button type="button" variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" @click="editing = null">Cancel</Button>
        </form>
        <template v-else>
          <div class="min-w-0">
            <p class="text-[0.9375rem] break-words text-foreground">
              <Badge data-badge variant="secondary" class="mr-2 align-middle">{{ item.kind === 'note' ? 'Pinned' : 'Learned' }}</Badge>{{ item.text }}
            </p>
            <p v-if="item.kind === 'note'" data-who class="text-sm text-muted-foreground">{{ who(item) }} · {{ date(item.at) }}</p>
            <p v-else data-learned-meta class="text-sm text-muted-foreground">
              {{ agentName(item.agent) }} · {{ date(item.at) }} ·
              <RouterLink :to="`/rooms/${item.from?.roomId}/threads/${item.from?.threadId}`" class="underline hover:text-foreground">
                {{ fromText(item) }}
              </RouterLink>
            </p>
            <label v-if="item.kind === 'note'" data-all-agents class="mt-2 flex min-h-9 cursor-pointer items-center gap-2 text-sm pointer-coarse:min-h-11">
              <Checkbox :model-value="item.allAgents" :disabled="share.isPending.value" @update:model-value="(v) => share.mutate({ id: item.id, allAgents: v === true })" />
              Share with all my agents
            </label>
          </div>
          <div class="flex shrink-0 gap-2">
            <Button v-if="item.kind === 'note'" variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" data-edit @click="editing = { id: item.id, text: item.text }">Edit</Button>
            <Button
              variant="outline"
              size="sm"
              class="min-h-9 pointer-coarse:min-h-11"
              :data-forget="item.kind === 'note' ? '' : undefined"
              :data-forget-learned="item.kind === 'learned' ? '' : undefined"
              @click="forgetting = { kind: item.kind, id: item.id, text: item.text }"
            >Forget</Button>
          </div>
        </template>
      </li>
    </ul>

    <Button v-if="known.hasNextPage.value" data-more variant="outline" class="self-start" :disabled="known.isFetching.value" @click="known.fetchNextPage()">Show more</Button>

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

    <MemoryImportDialog v-model:open="importOpen" :agents="agentChoices" @imported="refresh()" />
  </AdminPage>
</template>
