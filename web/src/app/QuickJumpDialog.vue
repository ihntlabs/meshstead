<script setup lang="ts">
import { Bot, Hash, Kanban, ListChecks, MessageSquare, Search, Settings, User } from '@lucide/vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { refDebounced, useEventListener } from '@vueuse/core'
import { computed, nextTick, ref, useTemplateRef, watch } from 'vue'
import { useRouter } from 'vue-router'
import { isPluginEnabled } from '@/features/auth/api'
import { useSession } from '@/features/auth/store'
import { listBoards } from '@/features/boards/api'
import { searchChat } from '@/features/chat/api'
import { useChat } from '@/features/chat/store'
import { listSharedLists } from '@/features/lists/api'
import { cn } from '@/shared/lib/utils'
import { queryClient as defaultQueryClient } from '@/shared/query/client'
import { keys } from '@/shared/query/keys'
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Spinner } from '@/shared/ui/spinner'
import { useQuickJump } from './useQuickJump'

type JumpGroup = 'Rooms' | 'Agents' | 'Direct messages' | 'Work boards' | 'Shared lists' | 'Threads' | 'Messages' | 'Settings'

interface JumpItem {
  id: string
  group: JumpGroup
  label: string
  subtitle?: string
  keywords?: string
  adminOnly?: boolean
  run: () => Promise<unknown> | unknown
}

const router = useRouter()
const chat = useChat()
const session = useSession()

const { open, scopedRoomId, toggleQuickJump } = useQuickJump()
const query = ref('')
const debouncedQuery = refDebounced(query, 200)
const activeIndex = ref(0)
const navigating = ref(false)
const inputWrapper = useTemplateRef<HTMLElement>('inputWrapper')
const resultsContainer = useTemplateRef<HTMLElement>('resultsContainer')

function resolveQueryClient() {
  try {
    return useQueryClient()
  } catch {
    return defaultQueryClient
  }
}

const qc = resolveQueryClient()

const boardsQuery = useQuery(
  {
    queryKey: keys.boards.list(),
    queryFn: listBoards,
    enabled: open,
  },
  qc,
)

const listsQuery = useQuery(
  {
    queryKey: keys.lists.all(),
    queryFn: () => listSharedLists(),
    enabled: open,
  },
  qc,
)

const trimmedDebouncedQuery = computed(() => debouncedQuery.value.trim())
const searchEnabled = computed(() => open.value && trimmedDebouncedQuery.value.length >= 2)
const searchQuery = useQuery(
  {
    queryKey: computed(() => keys.chat.search(trimmedDebouncedQuery.value, scopedRoomId.value)),
    queryFn: () => searchChat(trimmedDebouncedQuery.value, { roomId: scopedRoomId.value }),
    enabled: searchEnabled,
  },
  qc,
)

const isAdmin = computed(() => session.me?.role === 'Admin')
const mailCalEnabled = computed(() => isPluginEnabled(session.me, 'mail_calendar'))

function goTo(to: string) {
  return router?.push(to)
}

const settingsDestinations: JumpItem[] = [
  // Account & Security
  { id: 'settings:account:profile', group: 'Settings', label: 'Profile', subtitle: 'Account & Security', keywords: 'account profile name', to: '/settings/account?tab=profile' },
  { id: 'settings:account:sign-in', group: 'Settings', label: 'Sign-in', subtitle: 'Account & Security', keywords: 'password passkey auth', to: '/settings/account?tab=sign-in' },
  { id: 'settings:account:notifications', group: 'Settings', label: 'Notifications', subtitle: 'Account & Security', keywords: 'push alerts devices', to: '/settings/account?tab=notifications' },
  { id: 'settings:account:usage', group: 'Settings', label: 'Personal usage', subtitle: 'Account & Security', keywords: 'usage spend tokens cost budget cap monthly personal', to: '/settings/account?tab=usage' },

  // Connected Accounts
  { id: 'settings:integrations:connections', group: 'Settings', label: 'Connections', subtitle: 'Connected Accounts', keywords: 'oauth git github', to: '/settings/integrations?tab=connections' },
  { id: 'settings:integrations:channels', group: 'Settings', label: 'Channels', subtitle: 'Connected Accounts', keywords: 'telegram discord slack', to: '/settings/integrations?tab=channels' },
  { id: 'settings:integrations:mail-cal', group: 'Settings', label: 'Mail & Calendar', subtitle: 'Connected Accounts', keywords: 'email imap smtp caldav', to: '/settings/integrations?tab=mail-cal' },

  // Secrets & API Keys
  { id: 'settings:credentials:secrets', group: 'Settings', label: 'Secrets', subtitle: 'Secrets & API Keys', keywords: 'env credentials keys', to: '/settings/credentials?tab=secrets' },
  { id: 'settings:credentials:api-keys', group: 'Settings', label: 'API keys', subtitle: 'Secrets & API Keys', keywords: 'tokens personal api', to: '/settings/credentials?tab=api-keys' },

  // Devices
  { id: 'settings:devices', group: 'Settings', label: 'Devices', subtitle: 'Companion devices & pairing', keywords: 'devices laptop workstation pair meshstead-node', to: '/settings/devices' },

  // Memory & Skills
  { id: 'settings:memory:knowledge', group: 'Settings', label: 'Knowledge', subtitle: 'Memory & Skills', keywords: 'collections documents rag', to: '/settings/memory?tab=knowledge' },
  { id: 'settings:memory:memory', group: 'Settings', label: 'Memory', subtitle: 'Memory & Skills', keywords: 'memories learned facts', to: '/settings/memory?tab=memory' },
  { id: 'settings:memory:skills', group: 'Settings', label: 'Skills', subtitle: 'Memory & Skills', keywords: 'skills instructions', to: '/settings/memory?tab=skills' },

  // Jobs & Safety
  { id: 'settings:jobs:jobs', group: 'Settings', label: 'Jobs', subtitle: 'Jobs & Safety', keywords: 'cron schedule tasks automations', to: '/settings/jobs' },
  { id: 'settings:jobs:approvals', group: 'Settings', label: 'Personal approvals', subtitle: 'Jobs & Safety', keywords: 'approvals standing safety', to: '/settings/jobs?tab=approvals' },
  { id: 'settings:jobs:activity', group: 'Settings', label: 'Network activity', subtitle: 'Jobs & Safety', keywords: 'outbound requests logs', to: '/settings/jobs?tab=activity' },

  // Organization & Access (Admin)
  { id: 'admin:org:general', group: 'Settings', label: 'Organization settings', subtitle: 'Organization & Access', keywords: 'org organization name rename settings', adminOnly: true, to: '/admin/org?tab=general' },
  { id: 'admin:org:sso', group: 'Settings', label: 'Single sign-on', subtitle: 'Organization & Access', keywords: 'sso oidc saml', adminOnly: true, to: '/admin/org?tab=sso' },
  { id: 'admin:org:system-email', group: 'Settings', label: 'System email', subtitle: 'Organization & Access', keywords: 'smtp email invites recovery', adminOnly: true, to: '/admin/org?tab=system-email' },
  { id: 'admin:org:audit', group: 'Settings', label: 'Audit log', subtitle: 'Organization & Access', keywords: 'audit log security history events', adminOnly: true, to: '/admin/org?tab=audit' },

  // Members & Rooms (Admin)
  { id: 'admin:people:people', group: 'Settings', label: 'Members', subtitle: 'Members & Rooms', keywords: 'users people members invites', adminOnly: true, to: '/admin/people?tab=people' },
  { id: 'admin:people:groups', group: 'Settings', label: 'Groups', subtitle: 'Members & Rooms', keywords: 'teams permissions', adminOnly: true, to: '/admin/people?tab=groups' },
  { id: 'admin:people:rooms', group: 'Settings', label: 'Rooms', subtitle: 'Members & Rooms', keywords: 'rooms shared channels admin', adminOnly: true, to: '/admin/people?tab=rooms' },

  // Agents & Models (Admin)
  { id: 'admin:agents:agents', group: 'Settings', label: 'Agents', subtitle: 'Agents & Models', keywords: 'bots personas models', adminOnly: true, to: '/admin/agents?tab=agents' },
  { id: 'admin:agents:providers', group: 'Settings', label: 'Providers', subtitle: 'Agents & Models', keywords: 'providers llm api keys openai anthropic model keys', adminOnly: true, to: '/admin/agents?tab=providers' },
  { id: 'admin:agents:capabilities', group: 'Settings', label: 'Capabilities', subtitle: 'Agents & Models', keywords: 'capabilities search voice image embeddings', adminOnly: true, to: '/admin/agents?tab=capabilities' },
  { id: 'admin:agents:web-search', group: 'Settings', label: 'Web search', subtitle: 'Agents & Models · Capabilities', keywords: 'brave searxng search', adminOnly: true, to: '/admin/agents?tab=capabilities' },
  { id: 'admin:agents:gifs', group: 'Settings', label: 'GIFs (KLIPY)', subtitle: 'Agents & Models · Capabilities', keywords: 'gif gifs klipy sticker reactions', adminOnly: true, to: '/admin/agents?tab=capabilities' },
  { id: 'admin:agents:voice', group: 'Settings', label: 'Voice (STT & TTS)', subtitle: 'Agents & Models · Capabilities', keywords: 'speech to text text to speech audio whisper', adminOnly: true, to: '/admin/agents?tab=capabilities' },
  { id: 'admin:agents:image-gen', group: 'Settings', label: 'Image generation', subtitle: 'Agents & Models · Capabilities', keywords: 'images dall-e', adminOnly: true, to: '/admin/agents?tab=capabilities' },
  { id: 'admin:agents:decision-classifier', group: 'Settings', label: 'Decision classifier', subtitle: 'Agents & Models · Capabilities', keywords: 'decision classifier gemini jev routing triage', adminOnly: true, to: '/admin/agents?tab=capabilities' },
  { id: 'admin:agents:embeddings', group: 'Settings', label: 'Semantic embeddings', subtitle: 'Agents & Models · Capabilities', keywords: 'embeddings vector search knowledge', adminOnly: true, to: '/admin/agents?tab=capabilities#embeddings' },
  { id: 'admin:agents:external-memory', group: 'Settings', label: 'External memory', subtitle: 'Agents & Models · Capabilities', keywords: 'hindsight external memory banks', adminOnly: true, to: '/admin/agents?tab=capabilities' },
  { id: 'admin:agents:usage', group: 'Settings', label: 'Usage', subtitle: 'Agents & Models', keywords: 'tokens cost 30-day', adminOnly: true, to: '/admin/agents?tab=usage' },

  // Integrations & Bots (Admin)
  { id: 'admin:integrations:plugins', group: 'Settings', label: 'Plugins & MCP', subtitle: 'Integrations & Bots', keywords: 'mcp servers plugins tools', adminOnly: true, to: '/admin/integrations?tab=plugins' },
  { id: 'admin:integrations:bots', group: 'Settings', label: 'Messaging bots', subtitle: 'Integrations & Bots', keywords: 'telegram discord slack admin organization bots', adminOnly: true, to: '/admin/integrations?tab=bots' },
  { id: 'admin:integrations:oauth', group: 'Settings', label: 'OAuth apps', subtitle: 'Integrations & Bots', keywords: 'oauth apps google github client id secret', adminOnly: true, to: '/admin/integrations?tab=oauth' },
  { id: 'admin:integrations:webhooks', group: 'Settings', label: 'Webhooks', subtitle: 'Integrations & Bots', keywords: 'webhooks inbound github linear events', adminOnly: true, to: '/admin/integrations?tab=webhooks' },

  // Infrastructure & Safety (Admin)
  { id: 'admin:infrastructure:sandbox', group: 'Settings', label: 'Sandbox', subtitle: 'Infrastructure & Safety', keywords: 'containers docker podman', adminOnly: true, to: '/admin/infrastructure?tab=sandbox' },
  { id: 'admin:infrastructure:network', group: 'Settings', label: 'Network rules', subtitle: 'Infrastructure & Safety', keywords: 'allowlist firewall domains', adminOnly: true, to: '/admin/infrastructure?tab=network' },
  { id: 'admin:infrastructure:lan-bridges', group: 'Settings', label: 'Hosts & bridges', subtitle: 'Infrastructure & Safety', keywords: 'hosts workspace host ssh server lan bridge home assistant ha mcp iot', adminOnly: true, to: '/admin/infrastructure?tab=hosts' },
  { id: 'admin:infrastructure:approvals', group: 'Settings', label: 'Organization approvals', subtitle: 'Infrastructure & Safety', keywords: 'org standing approvals safety', adminOnly: true, to: '/admin/infrastructure?tab=approvals' },
].map((dest): JumpItem => {
  const { to, ...rest } = dest as Omit<JumpItem, 'run'> & { to: string }
  return {
    ...rest,
    run: () => goTo(to),
  }
})

const allItems = computed<JumpItem[]>(() => {
  const rooms: JumpItem[] = chat.activeRooms.map((r) => ({
    id: `room:${r.id}`,
    group: 'Rooms',
    label: r.name || 'Room',
    subtitle: [r.kind === 'Shared' ? 'Room' : r.kind === 'Private' ? 'Agent' : 'Direct message', r.folderName].filter(Boolean).join(' · '),
    keywords: `${r.kind} room ${r.folderName ?? ''} ${r.pinnedAt ? 'pinned' : ''}`.trim(),
    run: () => goTo(`/rooms/${encodeURIComponent(r.id)}`),
  }))

  const agents: JumpItem[] = chat.agents
    .filter((a) => !(a.runtime === 'ExternalAcp' && !a.isPersonalExternal))
    .map((a) => ({
      id: `agent:${a.id}`,
      group: 'Agents',
      label: a.displayName,
      subtitle: a.role || 'Agent',
      keywords: `agent chat ${a.id}`,
      run: async () => {
        const roomId = await chat.openPrivateRoom(a.id)
        await goTo(`/rooms/${encodeURIComponent(roomId)}`)
      },
    }))

  const people: JumpItem[] = chat.people
    .filter((p) => !p.disabledAt && p.id !== session.me?.personId)
    .map((p) => ({
      id: `person:${p.id}`,
      group: 'Direct messages',
      label: p.displayName,
      subtitle: 'Direct message',
      keywords: `person member dm ${p.role}`,
      run: async () => {
        const roomId = await chat.openDirectRoom(p.id)
        await goTo(`/rooms/${encodeURIComponent(roomId)}`)
      },
    }))

  const boards: JumpItem[] = [
    {
      id: 'boards:index',
      group: 'Work boards',
      label: 'Boards',
      subtitle: 'Kanban boards',
      keywords: 'work boards kanban tasks',
      run: () => goTo('/boards'),
    },
    ...(boardsQuery.data.value?.boards ?? []).map((b) => ({
      id: `board:${b.id}`,
      group: 'Work boards' as const,
      label: b.name,
      subtitle: `${b.totalCards} ${b.totalCards === 1 ? 'card' : 'cards'}`,
      keywords: `board kanban ${b.description ?? ''}`,
      run: () => goTo(`/boards/${encodeURIComponent(b.id)}`),
    })),
  ]

  const lists: JumpItem[] = [
    {
      id: 'lists:index',
      group: 'Shared lists',
      label: 'Lists',
      subtitle: 'Personal & room checklists',
      keywords: 'shared lists checklist shopping tasks',
      run: () => goTo('/lists'),
    },
    ...(listsQuery.data.value ?? []).map((l) => ({
      id: `list:${l.id}`,
      group: 'Shared lists' as const,
      label: l.name,
      subtitle: `${l.scopeKind === 'room' ? (l.roomName ?? 'Room') : 'Personal'} · ${l.doneCount}/${l.totalCount}`,
      keywords: `list checklist ${l.roomName ?? 'personal'}`,
      run: () => goTo(`/lists/${encodeURIComponent(l.id)}`),
    })),
  ]

  const settings = settingsDestinations.filter(
    (item) => (!item.adminOnly || isAdmin.value) && (item.id !== 'settings:integrations:mail-cal' || mailCalEnabled.value),
  )

  return [...rooms, ...agents, ...people, ...boards, ...lists, ...settings]
})

const GROUP_ORDER: JumpGroup[] = ['Rooms', 'Agents', 'Direct messages', 'Work boards', 'Shared lists', 'Threads', 'Messages', 'Settings']

const matchedItems = computed(() => {
  const q = query.value.trim().toLowerCase()
  const staticMatches = !q
    ? allItems.value
    : allItems.value.filter((item) => {
        const haystack = `${item.label} ${item.subtitle ?? ''} ${item.group} ${item.keywords ?? ''}`.toLowerCase()
        return haystack.includes(q)
      })

  if (!q) return staticMatches

  const seenThreadIds = new Set<string>()
  const threadItems: JumpItem[] = []

  if (chat.currentRoomId && (!scopedRoomId.value || scopedRoomId.value === chat.currentRoomId)) {
    const roomId = chat.currentRoomId
    const roomName = chat.currentRoom?.name || 'Room'
    for (const t of chat.threads) {
      if (!t.title.toLowerCase().includes(q)) continue
      seenThreadIds.add(t.id)
      threadItems.push({
        id: `thread:${t.id}`,
        group: 'Threads',
        label: t.title,
        subtitle: roomName,
        run: () => goTo(`/rooms/${encodeURIComponent(roomId)}/threads/${encodeURIComponent(t.id)}`),
      })
    }
  }

  const serverSearch = searchEnabled.value ? searchQuery.data.value : undefined
  for (const hit of serverSearch?.threads ?? []) {
    if (seenThreadIds.has(hit.threadId)) continue
    seenThreadIds.add(hit.threadId)
    threadItems.push({
      id: `thread:${hit.threadId}`,
      group: 'Threads',
      label: hit.title,
      subtitle: hit.roomName,
      run: () => goTo(`/rooms/${encodeURIComponent(hit.roomId)}/threads/${encodeURIComponent(hit.threadId)}`),
    })
  }

  const messageItems: JumpItem[] = (serverSearch?.messages ?? []).map((m) => ({
    id: `message:${m.messageId}`,
    group: 'Messages',
    label: m.snippet,
    subtitle: `${m.roomName} · ${m.threadTitle} · ${m.authorName}`,
    run: () =>
      goTo(
        `/rooms/${encodeURIComponent(m.roomId)}/threads/${encodeURIComponent(m.threadId)}?messageId=${encodeURIComponent(m.messageId)}`,
      ),
  }))

  return [...staticMatches, ...threadItems, ...messageItems]
})

const groupedItems = computed(() => {
  const byGroup = new Map<JumpGroup, JumpItem[]>()
  for (const item of matchedItems.value) {
    const list = byGroup.get(item.group) ?? []
    list.push(item)
    byGroup.set(item.group, list)
  }
  const groups: { group: JumpGroup; items: { item: JumpItem; index: number }[] }[] = []
  let nextIndex = 0
  for (const group of GROUP_ORDER) {
    const items = byGroup.get(group)
    if (items?.length) {
      groups.push({
        group,
        items: items.map((item) => ({ item, index: nextIndex++ })),
      })
    }
  }
  return groups
})

const filteredItems = computed(() => groupedItems.value.flatMap((section) => section.items.map((entry) => entry.item)))

watch(filteredItems, () => {
  activeIndex.value = 0
})

watch(activeIndex, async () => {
  if (!open.value) return
  await nextTick()
  const activeEl = resultsContainer.value?.querySelector<HTMLElement>('[data-active="true"]')
  if (typeof activeEl?.scrollIntoView === 'function') {
    activeEl.scrollIntoView({ block: 'nearest' })
  }
})

watch(open, async (isOpen) => {
  if (!isOpen) {
    scopedRoomId.value = null
    return
  }
  query.value = ''
  activeIndex.value = 0
  await nextTick()
  if (typeof window.matchMedia !== 'function' || window.matchMedia('(pointer: fine)').matches) {
    const input = inputWrapper.value?.querySelector('input')
    input?.focus()
  }
})

async function selectItem(item: JumpItem) {
  if (navigating.value) return
  navigating.value = true
  try {
    await item.run()
    open.value = false
  } finally {
    navigating.value = false
  }
}

function onInputKeydown(e: KeyboardEvent) {
  const len = filteredItems.value.length
  if (!len) return
  if (e.key === 'ArrowDown') {
    e.preventDefault()
    activeIndex.value = (activeIndex.value + 1) % len
  } else if (e.key === 'ArrowUp') {
    e.preventDefault()
    activeIndex.value = (activeIndex.value - 1 + len) % len
  } else if (e.key === 'Enter') {
    e.preventDefault()
    const target = filteredItems.value[activeIndex.value]
    if (target) void selectItem(target)
  }
}

useEventListener(window, 'keydown', (e: KeyboardEvent) => {
  if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 'k') {
    e.preventDefault()
    toggleQuickJump()
  }
})

function toggleRoomScope() {
  if (!chat.currentRoomId) return
  scopedRoomId.value = scopedRoomId.value === chat.currentRoomId ? null : chat.currentRoomId
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent class="gap-0 overflow-hidden p-0 sm:max-w-lg" :show-close-button="false">
      <DialogHeader class="sr-only">
        <DialogTitle>Quick jump</DialogTitle>
        <DialogDescription>Search rooms, agents, members, and settings.</DialogDescription>
      </DialogHeader>

      <div ref="inputWrapper" class="flex items-center gap-2 border-b px-3 py-2.5">
        <Search class="size-4 shrink-0 text-muted-foreground" />
        <Input
          v-model="query"
          placeholder="Jump to room, agent, board, thread, or message..."
          aria-label="Quick jump search"
          class="h-8 border-0 bg-transparent px-0 shadow-none focus-visible:ring-0"
          @keydown="onInputKeydown"
        />
        <button
          v-if="chat.currentRoomId"
          type="button"
          data-scope-room
          :aria-pressed="Boolean(scopedRoomId)"
          :class="cn(
            'shrink-0 rounded-full border px-2.5 py-1 text-xs font-medium transition-colors',
            scopedRoomId
              ? 'border-primary bg-primary/10 text-primary'
              : 'border-border bg-muted/50 text-muted-foreground hover:text-foreground',
          )"
          @click="toggleRoomScope"
        >
          This room
        </button>
      </div>

      <div class="flex items-center justify-between border-b bg-muted/30 px-3 py-1.5 text-[11px] text-muted-foreground">
        <span>Message search matches whole words</span>
        <span v-if="searchEnabled && searchQuery.isFetching.value" class="inline-flex items-center gap-1" data-search-loading>
          <Spinner class="size-3" />
          Searching…
        </span>
      </div>

      <div ref="resultsContainer" class="max-h-80 overflow-y-auto p-1.5" role="listbox" aria-label="Quick jump results">
        <p v-if="!filteredItems.length" class="px-3 py-6 text-center text-sm text-muted-foreground">
          No matching rooms, agents, people, or settings.
        </p>

        <div v-for="section in groupedItems" :key="section.group" class="mb-1 last:mb-0">
          <div class="px-2.5 py-1 text-[11px] font-medium tracking-wide text-muted-foreground uppercase">
            {{ section.group }}
          </div>
          <button
            v-for="{ item, index } in section.items"
            :key="item.id"
            type="button"
            role="option"
            :aria-selected="index === activeIndex"
            :data-active="index === activeIndex ? 'true' : undefined"
            :class="cn(
              'flex w-full items-center gap-2.5 rounded-lg px-2.5 py-2 text-left text-sm transition-colors',
              index === activeIndex ? 'bg-accent text-accent-foreground' : 'hover:bg-accent/50',
            )"
            @mouseenter="activeIndex = index"
            @click="selectItem(item)"
          >
            <Hash v-if="item.group === 'Rooms'" class="size-4 shrink-0 text-muted-foreground" />
            <Bot v-else-if="item.group === 'Agents'" class="size-4 shrink-0 text-muted-foreground" />
            <User v-else-if="item.group === 'Direct messages'" class="size-4 shrink-0 text-muted-foreground" />
            <Kanban v-else-if="item.group === 'Work boards'" class="size-4 shrink-0 text-muted-foreground" />
            <ListChecks v-else-if="item.group === 'Shared lists'" class="size-4 shrink-0 text-muted-foreground" />
            <MessageSquare v-else-if="item.group === 'Threads'" class="size-4 shrink-0 text-muted-foreground" />
            <Search v-else-if="item.group === 'Messages'" class="size-4 shrink-0 text-muted-foreground" />
            <Settings v-else class="size-4 shrink-0 text-muted-foreground" />
            <span class="min-w-0 flex-1 truncate font-medium">{{ item.label }}</span>
            <span v-if="item.subtitle" class="max-w-[50%] shrink-0 truncate text-xs text-muted-foreground">{{ item.subtitle }}</span>
          </button>
        </div>
      </div>
    </DialogContent>
  </Dialog>
</template>
