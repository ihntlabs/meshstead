<script setup lang="ts">
import { Brain, ChevronDown, Download, Upload, Users } from '@lucide/vue'
import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { refDebounced } from '@vueuse/core'
import { computed, ref, useTemplateRef } from 'vue'
import { RouterLink } from 'vue-router'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { listAgents } from '@/features/admin/api'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import {
  DropdownMenu,
  DropdownMenuCheckboxItem,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/shared/ui/dropdown-menu'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import {
  editMemory,
  exportMemoriesUrl,
  forgetLearned,
  forgetMemory,
  type KnownItem,
  type LearnedFrom,
  listKnown,
  listPeopleCards,
  shareMemory,
} from '../memoriesApi'
import MemoryImportDialog from '../components/MemoryImportDialog.vue'

const ALL = 'all'

const queryClient = useQueryClient()
const agents = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const agentName = (id: string) => agents.data.value?.find((a) => a.id === id)?.displayName ?? id

const view = ref<'all' | 'people'>('all')
const viewTablistRef = useTemplateRef<HTMLElement>('viewTablist')

function onViewTabKeydown(event: KeyboardEvent) {
  const order: Array<'all' | 'people'> = ['all', 'people']
  const currentIdx = order.indexOf(view.value)
  let nextIdx: number
  switch (event.key) {
    case 'ArrowRight':
      nextIdx = (currentIdx + 1) % order.length
      break
    case 'ArrowLeft':
      nextIdx = (currentIdx - 1 + order.length) % order.length
      break
    case 'Home':
      nextIdx = 0
      break
    case 'End':
      nextIdx = order.length - 1
      break
    default:
      return
  }
  const nextView = order[nextIdx]
  if (!nextView) return
  event.preventDefault()
  view.value = nextView
  const selector = nextView === 'all' ? '[data-view-all]' : '[data-view-people]'
  viewTablistRef.value?.querySelector<HTMLButtonElement>(selector)?.focus()
}
const exportIncludeLearned = ref(false)
const search = ref('')
const searched = refDebounced(search, 300)
const agent = ref(ALL)
const from = ref(ALL)
const selectedAgent = computed(() => (agent.value === ALL ? undefined : agent.value))
const filter = computed(() => ({
  q: searched.value.trim() || undefined,
  agent: selectedAgent.value,
  from: from.value === ALL ? undefined : from.value,
}))

const known = useInfiniteQuery({
  queryKey: computed(() => keys.memories.known(filter.value)),
  queryFn: ({ pageParam }) => listKnown(filter.value, pageParam),
  initialPageParam: null as string | null,
  getNextPageParam: (last) => last.next,
})
const items = computed(() => known.data.value?.pages.flatMap((p) => p.items) ?? [])
const externalWithoutDeletion = computed(() => known.data.value?.pages.some((p) => p.externalMemoryWithoutDeletion) ?? false)

const peopleCardsQuery = useQuery({
  queryKey: computed(() => keys.memories.peopleCards(selectedAgent.value)),
  queryFn: () => listPeopleCards(selectedAgent.value),
  enabled: computed(() => view.value === 'people'),
})

const filteredPeopleCards = computed(() => {
  const cards = peopleCardsQuery.data.value ?? []
  const q = searched.value.trim().toLowerCase()
  if (!q) return cards
  return cards
    .map((card) => {
      if (card.displayName.toLowerCase().includes(q)) return card
      const matchingFacts = card.facts.filter((f) => f.text.toLowerCase().includes(q))
      return matchingFacts.length > 0 ? { ...card, facts: matchingFacts } : null
    })
    .filter((c): c is NonNullable<typeof c> => c !== null)
})

const initials = (name: string) =>
  name
    .trim()
    .split(/\s+/)
    .slice(0, 2)
    .map((part) => part[0]?.toUpperCase() ?? '')
    .join('') || '?'

/** The rooms seen so far, for the where filter: the list itself says where things came from. */
const rooms = computed(() => {
  const seen = new Map<string, string>()
  for (const i of items.value) if (i.from?.kind === 'room') seen.set(i.from.roomId, i.from.roomName)
  return [...seen].map(([id, name]) => ({ id, name }))
})
const agentChoices = computed(() => agents.data.value ?? [])

const who = (m: KnownItem) => (m.allAgents ? 'All my agents' : m.agent ? `Only ${agentName(m.agent)}` : 'No agent')
const fromLabel = (source: LearnedFrom | null) =>
  source?.kind === 'private' ? 'From your private chat' : `From ${source?.roomName ?? ''}`
const fromText = (m: KnownItem) => fromLabel(m.from)

const editing = ref<{ id: string; text: string } | null>(null)
const forgetting = ref<{ kind: 'note' | 'learned'; id: string; text: string } | null>(null)
const forgetDialogOpen = computed({
  get: () => forgetting.value !== null,
  set: (open: boolean) => {
    if (!open) forgetting.value = null
  },
})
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
  const e = save.error.value ?? share.error.value ?? forget.error.value ?? known.error.value ?? peopleCardsQuery.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Something went wrong. Try again.'
})
const filtered = computed(() => !!filter.value.q || !!filter.value.agent || !!filter.value.from)
const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')
</script>

<template>
  <AdminPage
    title="Memory"
    description="Facts and notes remembered by agents from your threads, scoped by room. Use Off the record in a thread menu to prevent learning, or forget an item to remove it."
  >
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>

    <p
      v-if="externalWithoutDeletion"
      data-external-memory-deletion-notice
      class="rounded-xl border border-status-warning/40 bg-status-warning/10 px-4 py-3 text-sm text-foreground"
    >
      Forgetting removes items from Meshstead, but your organization's external memory provider does not support deletion.
    </p>

    <div class="flex flex-wrap items-center justify-between gap-2">
      <div ref="viewTablist" class="flex items-center gap-1 rounded-xl border bg-muted/40 p-1" role="tablist" aria-label="Memory view">
        <Button
          type="button"
          size="sm"
          role="tab"
          :aria-selected="view === 'all'"
          :tabindex="view === 'all' ? 0 : -1"
          :variant="view === 'all' ? 'default' : 'ghost'"
          class="min-h-8 pointer-coarse:min-h-11"
          data-view-all
          @click="view = 'all'"
          @keydown="onViewTabKeydown"
        >
          All memories
        </Button>
        <Button
          type="button"
          size="sm"
          role="tab"
          :aria-selected="view === 'people'"
          :tabindex="view === 'people' ? 0 : -1"
          :variant="view === 'people' ? 'default' : 'ghost'"
          class="min-h-8 pointer-coarse:min-h-11"
          data-view-people
          @click="view = 'people'"
          @keydown="onViewTabKeydown"
        >
          <Users class="mr-1.5 size-4" />
          People cards
        </Button>
      </div>

      <div class="flex flex-wrap items-center gap-2">
        <Button type="button" variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" data-open-import @click="importOpen = true">
          <Upload class="mr-1.5 size-4" />
          Import
        </Button>
        <DropdownMenu>
          <DropdownMenuTrigger as-child>
            <Button type="button" variant="outline" size="sm" class="min-h-9 pointer-coarse:min-h-11" data-export-menu>
              <Download class="mr-1.5 size-4" />
              Export
              <ChevronDown class="ml-1 size-4" />
            </Button>
          </DropdownMenuTrigger>
          <DropdownMenuContent align="end" class="max-w-[calc(100vw-2rem)]">
            <DropdownMenuCheckboxItem
              v-model="exportIncludeLearned"
              data-export-include-learned
              @select.prevent
            >
              Include learned memories
            </DropdownMenuCheckboxItem>
            <DropdownMenuSeparator />
            <DropdownMenuItem as-child>
              <a :href="exportMemoriesUrl('json', exportIncludeLearned)" download="meshstead-memories.json" data-export-json>Export as JSON</a>
            </DropdownMenuItem>
            <DropdownMenuItem as-child>
              <a :href="exportMemoriesUrl('markdown', exportIncludeLearned)" download="meshstead-memories.md" data-export-markdown>Export as Markdown</a>
            </DropdownMenuItem>
          </DropdownMenuContent>
        </DropdownMenu>
      </div>
    </div>

    <div class="flex flex-col gap-2 sm:flex-row">
      <Input
        v-model="search"
        data-search
        type="search"
        class="min-w-0 flex-1"
        :placeholder="view === 'people' ? 'Search people or facts…' : 'Search memory…'"
        aria-label="Search memory"
        maxlength="200"
      />
      <Select v-model="agent">
        <SelectTrigger data-agent-filter class="sm:w-44" aria-label="Agent"><SelectValue /></SelectTrigger>
        <SelectContent>
          <SelectGroup>
            <SelectItem :value="ALL">All agents</SelectItem>
            <SelectItem v-for="a in agentChoices" :key="a.id" :value="a.id">{{ a.displayName }}</SelectItem>
          </SelectGroup>
        </SelectContent>
      </Select>
      <Select v-if="view === 'all'" v-model="from">
        <SelectTrigger data-from-filter class="sm:w-44" aria-label="Where"><SelectValue /></SelectTrigger>
        <SelectContent>
          <SelectGroup>
            <SelectItem :value="ALL">Everywhere</SelectItem>
            <SelectItem value="private">Private threads</SelectItem>
            <SelectItem v-for="r in rooms" :key="r.id" :value="`room:${r.id}`">{{ r.name }}</SelectItem>
          </SelectGroup>
        </SelectContent>
      </Select>
    </div>

    <template v-if="view === 'people'">
      <div v-if="peopleCardsQuery.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading people cards">
        <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
      </div>

      <Empty v-else-if="!filteredPeopleCards.length" data-people-cards-empty>
        <EmptyHeader>
          <EmptyMedia variant="icon"><Users /></EmptyMedia>
          <EmptyTitle>{{ searched.trim() || selectedAgent ? 'No matching people cards' : 'No people cards yet' }}</EmptyTitle>
          <EmptyDescription>
            {{ searched.trim() || selectedAgent ? 'Try a different search query or agent filter.' : 'Facts agents learn about you and people in your rooms appear grouped here.' }}
          </EmptyDescription>
        </EmptyHeader>
      </Empty>

      <div v-else data-people-cards class="grid gap-4 md:grid-cols-2">
        <section
          v-for="card in filteredPeopleCards"
          :key="card.personId"
          data-person-card
          class="flex min-w-0 flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft"
        >
          <div class="flex items-center justify-between gap-3">
            <div class="flex min-w-0 items-center gap-2.5">
              <span
                class="flex size-9 shrink-0 items-center justify-center rounded-full bg-primary/15 text-xs font-semibold text-primary"
                aria-hidden="true"
              >
                {{ initials(card.displayName) }}
              </span>
              <div class="min-w-0">
                <div class="flex flex-wrap items-center gap-1.5">
                  <h3 class="truncate text-[0.9375rem] font-semibold text-foreground">{{ card.displayName }}</h3>
                  <Badge v-if="card.isSelf" variant="secondary" class="text-[11px]">You</Badge>
                </div>
                <p class="text-xs text-muted-foreground">
                  {{ card.facts.length }} {{ card.facts.length === 1 ? 'fact' : 'facts' }}
                </p>
              </div>
            </div>
          </div>

          <ul class="flex flex-col gap-2.5 border-t pt-3">
            <li
              v-for="fact in card.facts"
              :key="fact.id"
              data-person-card-fact
              class="flex flex-col gap-2 rounded-xl border bg-muted/20 p-3 sm:flex-row sm:items-start sm:justify-between"
            >
              <div class="min-w-0 flex-1">
                <p class="text-sm break-words text-foreground">{{ fact.text }}</p>
                <p class="mt-1 text-xs text-muted-foreground">
                  {{ agentName(fact.agent) }} · {{ date(fact.at) }} ·
                  <RouterLink :to="`/rooms/${fact.from.roomId}/threads/${fact.from.threadId}`" class="underline hover:text-foreground">
                    {{ fromLabel(fact.from) }}
                  </RouterLink>
                </p>
              </div>
              <Button
                variant="outline"
                size="sm"
                class="min-h-8 shrink-0 self-start pointer-coarse:min-h-11"
                data-forget-card-fact
                @click="forgetting = { kind: 'learned', id: fact.id, text: fact.text }"
              >
                Forget
              </Button>
            </li>
          </ul>
        </section>
      </div>
    </template>

    <template v-else>
    <div v-if="known.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading memory">
      <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>

    <Empty v-else-if="!items.length" data-empty>
      <EmptyHeader>
        <EmptyMedia variant="icon"><Brain /></EmptyMedia>
        <EmptyTitle>{{ filtered ? 'No matching memories' : 'No memories yet' }}</EmptyTitle>
        <EmptyDescription>{{ filtered ? 'Try a different query or filter.' : 'Memories learned from threads appear here.' }}</EmptyDescription>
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
    </template>

    <ConfirmDialog
      v-model:open="forgetDialogOpen"
      title="Forget this?"
      :description="externalWithoutDeletion && forgetting ? `${forgetting.text} — Note: your organization's external memory provider does not support deletion, so a copy may remain there.` : (forgetting?.text ?? '')"
      confirm-label="Forget"
      confirming-label="Forgetting…"
      confirm-test-id="confirm-forget-memory"
      variant="destructive"
      :busy="forget.isPending.value"
      @confirm="forgetting && forget.mutate({ kind: forgetting.kind, id: forgetting.id })"
    />

    <MemoryImportDialog v-model:open="importOpen" :agents="agentChoices" @imported="refresh()" />
  </AdminPage>
</template>
