<script setup lang="ts">
import { ArrowLeft, Bot, Hash, Search, Share2, User } from '@lucide/vue'
import { computed, onMounted, ref, useId } from 'vue'
import { type LocationQuery, useRoute, useRouter } from 'vue-router'
import { useSession } from '@/features/auth/store'
import { setPendingDraft } from '@/features/chat/lib/pendingDraft'
import { useChat } from '@/features/chat/store'
import { Button } from '@/shared/ui/button'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Textarea } from '@/shared/ui/textarea'

const MAX_SHARED_CHARS = 10_000

function queryParam(query: LocationQuery, key: string): string {
  const raw = query[key]
  const first = Array.isArray(raw) ? raw[0] : raw
  return typeof first === 'string' ? first.trim() : ''
}

function buildInitialDraft(query: LocationQuery): string {
  const title = queryParam(query, 'title')
  const text = queryParam(query, 'text')
  const url = queryParam(query, 'url')

  const parts: string[] = []
  if (title && title !== text && title !== url) parts.push(title)
  if (text) parts.push(text)
  if (url && !text.includes(url)) parts.push(url)

  return parts.join('\n\n').slice(0, MAX_SHARED_CHARS)
}

type DestinationGroup = 'Rooms' | 'Agents' | 'Direct messages'

interface Destination {
  id: string
  group: DestinationGroup
  label: string
  subtitle: string
  newThread?: boolean
  openRoom: () => Promise<string>
}

const route = useRoute()
const router = useRouter()
const chat = useChat()
const session = useSession()

const draftId = useId()
const searchId = useId()

const draftText = ref(buildInitialDraft(route.query))
const filterQuery = ref('')
const opening = ref(false)
const errorMessage = ref<string | null>(null)

onMounted(() => {
  if (!chat.activeRooms.length && !chat.agents.length && !chat.people.length) {
    void chat.loadDirectory().catch(() => undefined)
  }
})

const destinations = computed<Destination[]>(() => {
  const rooms: Destination[] = chat.activeRooms.map((r) => ({
    id: `room:${r.id}`,
    group: 'Rooms',
    label: r.name || 'Room',
    subtitle: r.kind === 'Shared' ? 'Room' : r.kind === 'Private' ? 'Agent' : 'Direct message',
    newThread: r.kind === 'Private',
    openRoom: async () => r.id,
  }))

  const agents: Destination[] = chat.agents
    .filter((a) => !(a.runtime === 'ExternalAcp' && !a.isPersonalExternal))
    .map((a) => ({
      id: `agent:${a.id}`,
      group: 'Agents',
      label: a.displayName,
      subtitle: a.role || 'Agent',
      newThread: true,
      openRoom: () => chat.openPrivateRoom(a.id),
    }))

  const people: Destination[] = chat.people
    .filter((p) => !p.disabledAt && p.id !== session.me?.personId)
    .map((p) => ({
      id: `person:${p.id}`,
      group: 'Direct messages',
      label: p.displayName,
      subtitle: 'Direct message',
      openRoom: () => chat.openDirectRoom(p.id),
    }))

  return [...rooms, ...agents, ...people]
})

const filteredDestinations = computed(() => {
  const q = filterQuery.value.trim().toLowerCase()
  if (!q) return destinations.value
  return destinations.value.filter((d) => `${d.label} ${d.subtitle}`.toLowerCase().includes(q))
})

const groupedDestinations = computed(() => {
  const byGroup = new Map<DestinationGroup, Destination[]>()
  for (const item of filteredDestinations.value) {
    const list = byGroup.get(item.group) ?? []
    list.push(item)
    byGroup.set(item.group, list)
  }
  const order: DestinationGroup[] = ['Rooms', 'Agents', 'Direct messages']
  return order.flatMap((group) => {
    const items = byGroup.get(group)
    return items?.length ? [{ group, items }] : []
  })
})

async function selectDestination(dest: Destination) {
  if (opening.value) return
  opening.value = true
  errorMessage.value = null
  try {
    const roomId = await dest.openRoom()
    setPendingDraft(roomId, draftText.value)
    await router.push(dest.newThread ? `/rooms/${encodeURIComponent(roomId)}/new` : `/rooms/${encodeURIComponent(roomId)}`)
  } catch (err) {
    errorMessage.value = err instanceof Error ? err.message : 'Could not open that conversation.'
  } finally {
    opening.value = false
  }
}

function groupIcon(group: DestinationGroup) {
  if (group === 'Rooms') return Hash
  if (group === 'Agents') return Bot
  return User
}
</script>

<template>
  <div class="min-h-dvh bg-background text-foreground">
    <div class="mx-auto flex w-full max-w-2xl flex-col gap-6 px-4 py-6 sm:px-6 sm:py-10">
      <header class="flex items-center justify-between gap-3">
        <div class="flex items-center gap-2.5">
          <div class="flex size-9 items-center justify-center rounded-lg bg-primary/10 text-primary">
            <Share2 class="size-4" aria-hidden="true" />
          </div>
          <div>
            <h1 class="font-serif text-lg font-semibold leading-tight">Share to chat</h1>
            <p class="text-xs text-muted-foreground">Edit the shared text, then pick a room, agent, or person.</p>
          </div>
        </div>
        <Button variant="ghost" size="sm" @click="router.push('/')">
          <ArrowLeft class="size-4" aria-hidden="true" />
          Back
        </Button>
      </header>

      <section class="flex flex-col gap-2 rounded-xl border border-border bg-card p-4 shadow-sm">
        <Label :for="draftId" class="text-sm font-medium">Message</Label>
        <Textarea
          :id="draftId"
          v-model="draftText"
          rows="5"
          placeholder="Nothing was shared yet — type a message here…"
          class="min-h-28 resize-y"
        />
        <p class="text-xs text-muted-foreground">{{ draftText.length.toLocaleString() }} characters</p>
      </section>

      <section class="flex flex-col gap-3 rounded-xl border border-border bg-card p-4 shadow-sm">
        <div class="flex flex-col gap-2">
          <Label :for="searchId" class="text-sm font-medium">Send to</Label>
          <div class="relative">
            <Search class="pointer-events-none absolute top-1/2 left-3 size-4 -translate-y-1/2 text-muted-foreground" aria-hidden="true" />
            <Input
              :id="searchId"
              v-model="filterQuery"
              type="search"
              placeholder="Filter rooms, agents, or people…"
              class="pl-9"
            />
          </div>
        </div>

        <p v-if="errorMessage" role="alert" class="rounded-lg border border-destructive/30 bg-destructive/10 px-3 py-2 text-sm text-destructive">
          {{ errorMessage }}
        </p>

        <div v-if="groupedDestinations.length" class="flex flex-col gap-4">
          <div v-for="section in groupedDestinations" :key="section.group" class="flex flex-col gap-1">
            <h2 class="px-1 text-xs font-semibold tracking-wide text-muted-foreground uppercase">
              {{ section.group }}
            </h2>
            <div class="flex flex-col gap-1">
              <button
                v-for="dest in section.items"
                :key="dest.id"
                type="button"
                :disabled="opening"
                class="flex min-h-11 w-full items-center gap-3 rounded-lg px-3 py-2 text-left transition-colors hover:bg-accent focus-visible:bg-accent focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none disabled:opacity-50"
                @click="selectDestination(dest)"
              >
                <component :is="groupIcon(dest.group)" class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
                <span class="min-w-0 flex-1">
                  <span class="block truncate text-sm font-medium text-foreground">{{ dest.label }}</span>
                  <span class="block truncate text-xs text-muted-foreground">{{ dest.subtitle }}</span>
                </span>
              </button>
            </div>
          </div>
        </div>
        <p v-else class="py-6 text-center text-sm text-muted-foreground">
          No matching rooms, agents, or people.
        </p>
      </section>
    </div>
  </div>
</template>
