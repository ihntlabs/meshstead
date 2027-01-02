<script setup lang="ts">
import { ArrowLeft, Clock, FolderOpen, ListChecks, MessageSquareText, Monitor, Search, Users } from '@lucide/vue'
import { useMediaQuery } from '@vueuse/core'
import { computed, defineAsyncComponent, onWatcherCleanup, ref, useTemplateRef, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import AppShell from '@/app/AppShell.vue'
import NavButton from '@/app/NavButton.vue'
import { useQuickJump } from '@/app/useQuickJump'
import OnboardingChecklist from '@/features/admin/components/OnboardingChecklist.vue'
import { useSession } from '@/features/auth/store'
import { plainTitle } from '@/shared/lib/plainTitle'
import BrandMark from '@/shared/ui/BrandMark.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Sheet, SheetContent, SheetHeader, SheetTitle } from '@/shared/ui/sheet'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import ArchivedBanner from '../components/ArchivedBanner.vue'
import BridgedAgentHeaderPill from '../components/BridgedAgentHeaderPill.vue'
import ChatMenu from '../components/ChatMenu.vue'
import ChatMobileToolsMenu from '../components/ChatMobileToolsMenu.vue'
import Conversation from '../components/Conversation.vue'
import DeviceHeaderPill from '../components/DeviceHeaderPill.vue'
import PromptCachePill from '../components/PromptCachePill.vue'
import RoomMembersPanel from '../components/RoomMembersPanel.vue'
import RoomMenu from '../components/RoomMenu.vue'
import RoomNotices from '../components/RoomNotices.vue'
import RoomRetentionDialog from '../components/RoomRetentionDialog.vue'
import ThreadList from '../components/ThreadList.vue'
import WorkspaceSwitcherPill from '../components/WorkspaceSwitcherPill.vue'
import YoloConfirmDialog from '../components/YoloConfirmDialog.vue'

const AgentScreenPanel = defineAsyncComponent(() => import('../components/AgentScreenPanel.vue'))
const WorkspaceFilesPanel = defineAsyncComponent(() => import('../components/WorkspaceFilesPanel.vue'))
const WorkspacePreviewPanel = defineAsyncComponent(() => import('../components/WorkspacePreviewPanel.vue'))
import { useChatPanels } from '../composables/useChatPanels'
import { useChatSlashCommands } from '../composables/useChatSlashCommands'
import { useChat } from '../store'
import type { ComposerAttachment, ReasoningEffort } from '../types'

const route = useRoute()
const router = useRouter()
const chat = useChat()
const session = useSession()
const { openQuickJump } = useQuickJump()
const wide = useMediaQuery('(min-width: 1024px)')
const extraWide = useMediaQuery('(min-width: 1536px)')

const roomId = computed(() => (route.params.roomId as string | undefined) ?? null)
const threadId = computed(() => (route.params.threadId as string | undefined) ?? null)
const composingNew = computed(() => route.name === 'new-thread')
const isDirectRoom = computed(() => chat.currentRoom?.kind === 'Direct')
const isSharedRoom = computed(() => chat.currentRoom?.kind === 'Shared')
const isMainStream = computed(() =>
  (isDirectRoom.value || isSharedRoom.value)
  && !composingNew.value
  && (!threadId.value || threadId.value === chat.currentRoom?.mainThreadId),
)
const rightPanelOpen = computed(() => filesOpen.value || previewOpen.value || screenOpen.value)
const showDockedThreads = computed(() => wide.value && !isDirectRoom.value && (extraWide.value || !rightPanelOpen.value))
const activeThreadId = computed(() => threadId.value ?? chat.currentThreadId)
const sideThreads = computed(() => chat.threads.filter((t) => !t.isMain && t.id !== chat.currentRoom?.mainThreadId))
const conversationEl = useTemplateRef<InstanceType<typeof Conversation>>('conversationEl')

const roomAgents = computed(() => {
  const room = chat.currentRoom
  if (!room) return []
  return room.agents.map((id) => ({
    id,
    displayName: chat.agents.find((a) => a.id === id)?.displayName ?? id,
  }))
})

const currentPrivateAgent = computed(() => {
  const room = chat.currentRoom
  if (!room || room.kind !== 'Private' || room.agents.length === 0) return null
  return chat.agents.find((a) => a.id === room.agents[0]) ?? null
})

const sharedMemoryAgents = computed(() => {
  const room = chat.currentRoom
  if (!room) return []
  return room.agents
    .map((id) => chat.agents.find((a) => a.id === id))
    .filter((a): a is NonNullable<typeof a> => a?.memoryScope === 'Shared')
})

const sharedMemoryTooltip = computed(() => {
  if (!sharedMemoryAgents.value.length) return ''
  const names = sharedMemoryAgents.value.map((a) => a.displayName).join(', ')
  const allExcludePrivate = sharedMemoryAgents.value.every((a) => a.excludePrivateChatsFromSharedMemory)
  if (chat.currentRoom?.kind === 'Private' && allExcludePrivate) {
    return `${names} can read shared memory here, but private chats are not written to shared memory.`
  }
  return `${names} ${sharedMemoryAgents.value.length === 1 ? 'shares' : 'share'} memory across everyone who can use ${sharedMemoryAgents.value.length === 1 ? 'it' : 'them'}.`
})

const defaultScreenAgent = computed(() => screenPreferredAgent.value ?? roomAgents.value[0]?.id ?? null)

const {
  threadsSheetOpen,
  membersSheetOpen,
  filesRefreshKey,
  stoppingPreview,
  filesOpen,
  previewOpen,
  previewTarget,
  screenOpen,
  screenPreferredAgent,
  screenPreferredViewOnly,
  membersVisible,
  toggleMembersPanel,
  setMembersPanelOpen,
  toggleFilesPanel,
  toggleScreenPanel,
  openPreviewInNewTab,
  handleOpenPreview,
  stopCurrentPreview,
} = useChatPanels({
  wide,
  isSharedRoom,
  activeThreadId,
  roomId,
  threadId,
  composingNew,
  defaultScreenAgent: computed(() => roomAgents.value[0]?.id ?? null),
})

const roomMemberCount = computed(() => (chat.currentRoom ? chat.currentRoom.people.length + chat.currentRoom.agents.length : 0))

const membersDrawerOpen = ref(false)
const effectiveMembersOpen = computed(() =>
  isSharedRoom.value && (extraWide.value ? membersVisible.value : membersDrawerOpen.value),
)

function onToggleMembers() {
  if (extraWide.value) {
    toggleMembersPanel()
  } else {
    membersDrawerOpen.value = !membersDrawerOpen.value
  }
}

function onSetMembersOpen(next: boolean) {
  if (extraWide.value) {
    setMembersPanelOpen(next)
  } else {
    membersDrawerOpen.value = next
  }
}

watch([roomId, threadId, composingNew], () => {
  membersDrawerOpen.value = false
})

watch([filesOpen, screenOpen, previewOpen], ([f, s, p]) => {
  if (f || s || p) membersDrawerOpen.value = false
})

function handleMention(token: string) {
  if (!extraWide.value) {
    membersSheetOpen.value = false
    membersDrawerOpen.value = false
  }
  conversationEl.value?.insertMention(token)
}

async function handleSend(text: string, attachments?: ComposerAttachment[], reasoningEffort?: ReasoningEffort) {
  const ok = await send(text, attachments, reasoningEffort)
  conversationEl.value?.settleSend(ok, text, attachments)
}
/** Phone layout shows one level at a time: rooms → conversations → one conversation. Direct & Shared rooms open straight into their main stream. */
const depth = computed(() => {
  if (threadId.value || composingNew.value) return 2
  if (roomId.value) return isDirectRoom.value || isSharedRoom.value ? 2 : 1
  return 0
})
/** The room's conversations are on their way: the list shows its skeleton. */
const loadingRoom = ref(false)

async function resolveRoomLanding(room: string | null) {
  if (!room || loadingRoom.value || roomId.value !== room || threadId.value || composingNew.value) return
  const current = chat.currentRoom
  if (!current || current.id !== room) return
  if (current.kind === 'Direct' || current.kind === 'Shared') {
    const mainId = current.mainThreadId ?? chat.threads.find((t) => t.isMain)?.id ?? null
    await chat.openThread(mainId)
  } else if (wide.value && current.kind === 'Private' && chat.threads.length) {
    await router.replace(`/rooms/${room}/threads/${chat.threads[0]!.id}`)
  }
}

let navSeq = 0
let departedWhileLoadingRoom: string | null = null
watch(
  [roomId, threadId, composingNew],
  async ([room, thread, isNew], old) => {
    const seq = ++navSeq
    let cancelled = false
    onWatcherCleanup(() => {
      cancelled = true
    })
    const isStale = () => cancelled || seq !== navSeq

    loadingRoom.value = room !== old?.[0]
    try {
      await chat.openRoom(room)
      if (isStale()) return
      loadingRoom.value = false
      if (thread) {
        await chat.openThread(thread)
      } else if (isNew) {
        await chat.openThread(null)
      } else if (chat.currentRoom?.id === room && (chat.currentRoom.kind === 'Direct' || chat.currentRoom.kind === 'Shared')) {
        const mainId = chat.currentRoom.mainThreadId ?? chat.threads.find((t) => t.isMain)?.id ?? null
        await chat.openThread(mainId)
      } else {
        await chat.openThread(null)
        if (isStale()) return
        await resolveRoomLanding(room)
      }
    } catch {
      if (isStale()) {
        if (room && departedWhileLoadingRoom === room && !roomId.value) {
          departedWhileLoadingRoom = null
          toast.error("That room isn't available. It may have been removed, or you're no longer in it.")
        }
        return
      }
      toast.error("That room isn't available. It may have been removed, or you're no longer in it.")
      await router.replace('/')
    } finally {
      if (!isStale()) loadingRoom.value = false
    }
  },
  { immediate: true },
)

watch(
  () => [chat.currentRoom?.id, chat.currentRoom?.kind, chat.currentRoom?.mainThreadId] as const,
  ([id]) => {
    if (id && id === roomId.value && !threadId.value && !composingNew.value) {
      void resolveRoomLanding(id)
    }
  },
)

// The route owns where we are; the store only knows what it had open. When something we had open is deleted,
// the store raises `departed` and the page moves the URL off the room or chat that is gone.
watch(
  () => chat.departed,
  (d) => {
    if (!d || d.roomId !== roomId.value) return
    // The person who deleted it has their own delete flow's toast; everyone else is told here. A room still being opened
    // says so itself when its chats can't be read (a link to a room they are no longer in): one notice, not two.
    if (d.threadId === null) {
      if (!d.own && !loadingRoom.value) toast.info(d.removed ? "You're no longer in that room." : 'That room was deleted.')
      else if (loadingRoom.value) departedWhileLoadingRoom = d.roomId
      void router.replace('/')
    } else if (d.threadId === threadId.value) {
      if (!d.own) toast.info('That thread was deleted.')
      void router.replace(`/rooms/${d.roomId}`)
    }
  },
)

const { confirmingYolo, pendingYoloMinutes, yoloBusy, applyComposerYolo, send } = useChatSlashCommands({
  roomId,
  threadId,
  activeThreadId,
  composingNew,
  isDirectRoom,
  isSharedRoom,
})

const title = computed(() => {
  if (isMainStream.value) return chat.currentRoom?.name ?? ''
  if (composingNew.value) return 'New thread'
  return chat.currentThread ? plainTitle(chat.currentThread.title) : (chat.currentRoom?.name ?? '')
})
/** Who is here; while an agent answers, that takes its place. */
const answeringNames = computed(() => [...new Set(chat.timeline.flatMap((item) => (item.kind === 'typing' ? [item.agentName] : [])))])
const directPeerId = computed(() =>
  chat.currentRoom?.kind === 'Direct' ? chat.currentRoom.people.find((id) => id !== session.me?.personId) : undefined,
)
const directPeerPresence = computed(() => chat.presenceOf(directPeerId.value))
const retentionDialogOpen = ref(false)
const retentionDays = computed(() => chat.currentRoom?.chatRetentionDays ?? 0)
const retentionDaysLabel = computed(() => `${retentionDays.value} ${retentionDays.value === 1 ? 'day' : 'days'}`)
const retentionTooltip = computed(() => `Messages and inactive threads older than ${retentionDaysLabel.value} are automatically deleted during the daily sweep.`)
const canEditRetention = computed(() => {
  const room = chat.currentRoom
  if (!room || room.archivedAt !== null) return false
  if (room.kind === 'Shared') return room.canManage
  const me = session.me?.personId ?? null
  return me !== null && room.people.includes(me)
})
const subtitle = computed(() => {
  const room = chat.currentRoom
  if (!room) return ''
  if (answeringNames.value.length) return `${answeringNames.value.join(' and ')} ${answeringNames.value.length > 1 ? 'are' : 'is'} responding`
  if (room.kind === 'Private') return 'Private'
  if (room.kind === 'Direct') {
    if (directPeerPresence.value === 'online') return 'Online'
    if (directPeerPresence.value === 'away') return 'Away'
    return 'Direct message'
  }
  const peopleCount = room.people.length
  const agentCount = room.agents.length
  const onlineCount = room.people.filter((id) => chat.presenceOf(id) === 'online').length
  const parts: string[] = []
  if (room.openToOrg) parts.push(`Everyone (${peopleCount})`)
  else if (peopleCount > 0) parts.push(`${peopleCount} ${peopleCount === 1 ? 'person' : 'people'}`)
  if (agentCount > 0) parts.push(`${agentCount} ${agentCount === 1 ? 'agent' : 'agents'}`)
  if (onlineCount > 0) parts.push(`${onlineCount} online`)
  const summary = parts.join(' · ')
  if (isMainStream.value) return summary
  return summary ? `${room.name} · ${summary}` : room.name
})
</script>

<template>
  <AppShell :sidebar-only="depth === 0 && !wide" :answering="chat.answering">
    <div v-if="!roomId" class="hidden flex-1 flex-col items-center justify-center gap-6 overflow-y-auto p-8 lg:flex">
      <Empty class="border-0">
        <EmptyHeader class="gap-2">
          <EmptyMedia><BrandMark :size="72" /></EmptyMedia>
          <EmptyTitle class="font-serif text-[1.75rem] font-semibold tracking-[-0.01em]">Select a room</EmptyTitle>
          <EmptyDescription class="max-w-sm text-[0.9375rem] leading-relaxed text-muted-foreground">Choose an agent, direct message, or room from the sidebar.</EmptyDescription>
        </EmptyHeader>
      </Empty>
      <OnboardingChecklist />
    </div>

    <div v-else class="flex min-h-0 flex-1">
      <!-- Threads in this room -->
      <section
        v-if="showDockedThreads || depth === 1"
        class="page-in flex w-full flex-col border-r bg-background lg:w-72 lg:shrink-0"
        aria-label="Threads"
      >
        <header class="flex min-h-16 items-center gap-2 px-3 pt-[max(0.75rem,env(safe-area-inset-top))] pb-3 lg:px-4">
          <Button v-if="!wide" variant="ghost" size="icon" class="rounded-pill" aria-label="Back to rooms" @click="router.push('/')"><ArrowLeft /></Button>
          <h1 class="min-w-0 flex-1 truncate font-serif text-xl font-semibold tracking-[-0.01em]">{{ chat.currentRoom?.name }}</h1>
          <!-- Keyed: a question it has open is about that room, and goes with it. -->
          <RoomMenu v-if="chat.currentRoom" :key="chat.currentRoom.id" :room="chat.currentRoom" />
          <NavButton />
        </header>
        <div class="min-h-0 flex-1 overflow-y-auto px-2 pb-4">
          <ThreadList
            :loading="loadingRoom"
            :composing-new="composingNew"
            @open-main="router.push(`/rooms/${roomId}`)"
            @open-thread="(id) => router.push(`/rooms/${roomId}/threads/${id}`)"
            @new-thread="router.push(`/rooms/${roomId}/new`)"
            @leave-thread="router.replace(`/rooms/${roomId}`)"
          />
        </div>
      </section>

      <!-- The conversation -->
      <section v-if="wide || depth === 2" class="page-in @container flex min-w-0 flex-1 flex-col" aria-label="Conversation">
        <header
          :class="[
            'flex min-h-16 min-w-0 items-center gap-1 overflow-x-clip bg-background/90 px-1.5 pt-[max(0.5rem,env(safe-area-inset-top))] backdrop-blur sm:gap-2 sm:px-6',
            (currentPrivateAgent?.runtime === 'ExternalAcp' || currentPrivateAgent?.runtime === 'ExternalA2a') ? 'pb-1' : 'border-b pb-2',
          ]"
        >
          <Button
            v-if="!wide"
            variant="ghost"
            size="icon"
            class="shrink-0 rounded-pill pointer-coarse:min-h-11 pointer-coarse:min-w-10"
            :aria-label="isDirectRoom || isMainStream ? 'Back to rooms' : 'Back to conversations'"
            @click="router.push(isDirectRoom || isMainStream ? '/' : `/rooms/${roomId}`)"
          >
            <ArrowLeft />
          </Button>
          <div v-if="chat.currentRoom" class="hidden sm:contents">
            <SpeakerAvatar v-if="chat.currentRoom.kind === 'Private'" :name="chat.currentRoom.name" agent :working="chat.answering" />
            <SpeakerAvatar v-else-if="chat.currentRoom.kind === 'Direct'" :name="chat.currentRoom.name" :working="chat.answering" :presence="directPeerPresence" />
            <span v-else class="relative grid size-9 shrink-0 place-items-center rounded-person bg-secondary text-secondary-foreground" aria-hidden="true">
              <Users class="size-[1.125rem]" />
              <Transition name="ember"><span v-if="chat.answering" class="ember" /></Transition>
            </span>
          </div>
          <div class="flex min-w-0 flex-1 flex-col pl-1">
            <h2 class="truncate font-serif text-base leading-tight font-semibold tracking-[-0.01em] sm:text-lg">{{ title }}</h2>
            <p v-if="subtitle" class="truncate text-xs text-muted-foreground sm:text-sm" aria-live="polite">{{ subtitle }}</p>
          </div>
          <WorkspaceSwitcherPill
            v-if="(chat.currentRoom?.kind === 'Private' && currentPrivateAgent?.runtime !== 'ExternalAcp' && currentPrivateAgent?.runtime !== 'ExternalA2a') || chat.currentRoom?.kind === 'Shared'"
            :room-id="roomId"
            :is-private-room="chat.currentRoom.kind === 'Private'"
          />
          <div class="hidden md:contents">
            <div class="hidden @[44rem]:contents">
              <DeviceHeaderPill
                v-if="chat.currentRoom?.kind === 'Private' && currentPrivateAgent?.runtime !== 'ExternalAcp' && currentPrivateAgent?.runtime !== 'ExternalA2a'"
                :is-private-room="true"
              />
            </div>
            <div class="hidden @[40rem]:contents">
              <PromptCachePill
                v-if="chat.currentThread?.promptCache?.length"
                :entries="chat.currentThread.promptCache"
                :agent-name="chat.agentName"
              />
            </div>
            <span
              v-if="sharedMemoryAgents.length"
              data-shared-memory-pill
              :title="sharedMemoryTooltip"
              class="hidden shrink-0 items-center gap-1 rounded-full border border-border/70 bg-muted/60 px-2.5 py-0.5 text-xs font-medium text-muted-foreground @[48rem]:inline-flex"
            >
              Shared memory
            </span>
          </div>
          <button
            v-if="retentionDays > 0 && canEditRetention"
            type="button"
            data-room-retention-pill
            :title="retentionTooltip"
            class="hidden shrink-0 items-center gap-1.5 rounded-full border border-border/70 bg-muted/60 px-2.5 py-0.5 text-xs font-medium text-muted-foreground transition-colors hover:bg-muted hover:text-foreground pointer-coarse:min-h-11 @[44rem]:inline-flex"
            @click="retentionDialogOpen = true"
          >
            <Clock class="size-3.5 shrink-0" aria-hidden="true" />
            <span>Retention: {{ retentionDaysLabel }}</span>
          </button>
          <span
            v-else-if="retentionDays > 0"
            data-room-retention-pill
            :title="retentionTooltip"
            class="hidden shrink-0 items-center gap-1.5 rounded-full border border-border/70 bg-muted/60 px-2.5 py-0.5 text-xs font-medium text-muted-foreground @[44rem]:inline-flex"
          >
            <Clock class="size-3.5 shrink-0" aria-hidden="true" />
            <span>Retention: {{ retentionDaysLabel }}</span>
          </span>
          <Button
            v-if="!showDockedThreads && isSharedRoom"
            variant="ghost"
            size="icon"
            class="relative hidden shrink-0 rounded-pill sm:inline-flex"
            aria-label="Threads"
            data-open-threads
            @click="threadsSheetOpen = true"
          >
            <MessageSquareText />
            <Badge v-if="sideThreads.length" variant="secondary" class="absolute -top-0.5 -right-0.5 h-4 min-w-4 px-1 text-[0.65rem] tabular-nums">
              {{ sideThreads.length }}
            </Badge>
          </Button>
          <Button
            variant="ghost"
            size="icon"
            class="hidden shrink-0 rounded-pill sm:inline-flex"
            aria-label="Search messages"
            data-open-search
            @click="openQuickJump({ roomId: chat.currentRoomId })"
          >
            <Search />
          </Button>
          <ChatMobileToolsMenu
            :show-threads="!showDockedThreads && isSharedRoom"
            :thread-count="sideThreads.length"
            :show-search="true"
            :show-lists="Boolean(chat.currentRoom)"
            :show-members="Boolean(isSharedRoom && chat.currentRoom)"
            :member-count="roomMemberCount"
            :members-open="effectiveMembersOpen"
            :show-screen="Boolean(activeThreadId && roomAgents.length)"
            :screen-open="screenOpen"
            :show-files="Boolean(activeThreadId)"
            :files-open="filesOpen"
            @open-threads="threadsSheetOpen = true"
            @open-search="openQuickJump({ roomId: chat.currentRoomId })"
            @open-lists="chat.currentRoom && router.push(isSharedRoom ? `/lists?roomId=${encodeURIComponent(chat.currentRoom.id)}` : '/lists?scope=person')"
            @toggle-members="onToggleMembers"
            @toggle-screen="toggleScreenPanel"
            @toggle-files="toggleFilesPanel"
          />
          <Button
            v-if="chat.currentRoom"
            variant="ghost"
            size="icon"
            class="hidden shrink-0 rounded-pill @[38rem]:inline-flex"
            aria-label="Lists"
            data-open-lists
            @click="router.push(isSharedRoom ? `/lists?roomId=${encodeURIComponent(chat.currentRoom.id)}` : '/lists?scope=person')"
          >
            <ListChecks />
          </Button>
          <Button
            v-if="isSharedRoom && chat.currentRoom"
            :variant="effectiveMembersOpen ? 'secondary' : 'ghost'"
            size="sm"
            class="hidden h-9 shrink-0 gap-1.5 rounded-pill px-2.5 @[38rem]:inline-flex"
            aria-label="Members"
            data-open-members
            :aria-expanded="effectiveMembersOpen"
            @click="onToggleMembers"
          >
            <Users class="size-4" />
            <span class="text-xs font-semibold tabular-nums">{{ roomMemberCount }}</span>
          </Button>
          <Button
            v-if="activeThreadId && roomAgents.length"
            :variant="screenOpen ? 'secondary' : 'ghost'"
            size="icon"
            class="hidden shrink-0 rounded-pill @[38rem]:inline-flex"
            aria-label="Agent screen"
            data-open-screen
            :aria-expanded="screenOpen"
            @click="toggleScreenPanel"
          >
            <Monitor />
          </Button>
          <Button
            v-if="activeThreadId"
            :variant="filesOpen ? 'secondary' : 'ghost'"
            size="icon"
            class="hidden shrink-0 rounded-pill @[38rem]:inline-flex"
            aria-label="Files"
            :aria-expanded="filesOpen"
            @click="toggleFilesPanel"
          >
            <FolderOpen />
          </Button>
          <div
            v-if="chat.currentRoom && (isDirectRoom || (!wide && isSharedRoom && (isMainStream || composingNew)))"
            class="shrink-0"
          >
            <RoomMenu
              :key="`header-${chat.currentRoom.id}`"
              :room="chat.currentRoom"
            />
          </div>
          <div
            v-if="chat.currentThread && !isMainStream && !composingNew"
            class="shrink-0"
          >
            <ChatMenu
              :key="`header-thread-${chat.currentThread.id}`"
              :thread="chat.currentThread"
              :wide="wide"
              @hidden="router.replace(`/rooms/${roomId}`)"
            />
          </div>
          <NavButton class="shrink-0" />
        </header>
        <button
          v-if="retentionDays > 0 && canEditRetention"
          type="button"
          data-room-retention-mobile-bar
          :title="retentionTooltip"
          class="flex w-full items-center gap-1.5 border-b border-border/70 bg-muted/60 px-3 py-1.5 text-left text-xs text-muted-foreground transition-colors hover:bg-muted hover:text-foreground pointer-coarse:min-h-11 @[44rem]:hidden"
          @click="retentionDialogOpen = true"
        >
          <Clock class="size-3.5 shrink-0" aria-hidden="true" />
          <span>Auto-deletes after {{ retentionDaysLabel }}</span>
        </button>
        <div
          v-else-if="retentionDays > 0"
          data-room-retention-mobile-bar
          :title="retentionTooltip"
          class="flex w-full items-center gap-1.5 border-b border-border/70 bg-muted/60 px-3 py-1.5 text-xs text-muted-foreground @[44rem]:hidden"
        >
          <Clock class="size-3.5 shrink-0" aria-hidden="true" />
          <span>Auto-deletes after {{ retentionDaysLabel }}</span>
        </div>
        <div
          v-if="currentPrivateAgent?.runtime === 'ExternalAcp' || currentPrivateAgent?.runtime === 'ExternalA2a'"
          data-bridged-agent-bar
          class="flex flex-wrap items-center gap-1.5 border-b bg-background/90 px-3 py-1.5 backdrop-blur sm:px-6"
        >
          <BridgedAgentHeaderPill :agent="currentPrivateAgent" />
          <WorkspaceSwitcherPill v-if="currentPrivateAgent?.runtime === 'ExternalAcp'" :room-id="roomId" :is-private-room="true" />
          <div v-if="currentPrivateAgent?.runtime === 'ExternalAcp'" class="hidden md:contents">
            <DeviceHeaderPill :is-private-room="true" />
          </div>
        </div>
        <ArchivedBanner v-if="chat.currentRoom?.kind === 'Shared' && chat.currentRoom.archivedAt" :room="chat.currentRoom" />
        <Conversation ref="conversationEl" @send="handleSend" @checkpoints-changed="filesRefreshKey++" @open-preview="handleOpenPreview">
          <template #end>
            <RoomNotices v-if="(chat.currentRoom?.kind === 'Shared' || chat.currentRoom?.kind === 'Direct') && chat.currentRoomId" :room-id="chat.currentRoomId" mode="latest" />
          </template>
        </Conversation>
      </section>

      <Sheet v-if="!showDockedThreads && isSharedRoom" v-model:open="threadsSheetOpen">
        <SheetContent side="right" class="flex w-80 max-w-[90vw] flex-col p-0">
          <SheetHeader class="flex flex-row items-center justify-between gap-2 border-b px-4 py-3 pr-12">
            <SheetTitle class="min-w-0 truncate">{{ chat.currentRoom?.name }} threads</SheetTitle>
            <RoomMenu v-if="chat.currentRoom" :key="`sheet-${chat.currentRoom.id}`" :room="chat.currentRoom" />
          </SheetHeader>
          <div class="min-h-0 flex-1 overflow-y-auto p-3">
            <ThreadList
              :loading="loadingRoom"
              :composing-new="composingNew"
              @open-main="threadsSheetOpen = false; router.push(`/rooms/${roomId}`)"
              @open-thread="(id) => { threadsSheetOpen = false; router.push(`/rooms/${roomId}/threads/${id}`) }"
              @new-thread="threadsSheetOpen = false; router.push(`/rooms/${roomId}/new`)"
              @leave-thread="threadsSheetOpen = false; router.replace(`/rooms/${roomId}`)"
            />
          </div>
        </SheetContent>
      </Sheet>

      <!-- The chat's workspaces: a right-hand column on a wide screen, a sheet on a phone. Read-only. -->
      <WorkspaceFilesPanel
        v-if="activeThreadId"
        v-model:open="filesOpen"
        :thread-id="activeThreadId"
        :wide="wide"
        :refresh-key="filesRefreshKey"
        @open-preview="handleOpenPreview"
      />
      <WorkspacePreviewPanel
        v-if="activeThreadId"
        v-model:open="previewOpen"
        :thread-id="activeThreadId"
        :wide="wide"
        :target="previewTarget"
        :stopping="stoppingPreview"
        @open-tab="openPreviewInNewTab"
        @stop="stopCurrentPreview"
      />
      <RoomMembersPanel
        v-if="isSharedRoom && chat.currentRoom"
        :open="effectiveMembersOpen"
        :room="chat.currentRoom"
        :wide="extraWide"
        @update:open="onSetMembersOpen"
        @mention="handleMention"
        @open-room="(id) => router.push(`/rooms/${id}`)"
      />
      <AgentScreenPanel
        v-if="activeThreadId"
        v-model:open="screenOpen"
        :thread-id="activeThreadId"
        :wide="wide"
        :agents="roomAgents"
        :default-agent="defaultScreenAgent"
        :preferred-view-only="screenPreferredViewOnly"
        :is-private-room="chat.currentRoom?.kind === 'Private'"
        :room-id="roomId"
      />
    </div>
    <YoloConfirmDialog
      :open="confirmingYolo"
      :busy="yoloBusy"
      :shared="isSharedRoom"
      :initial-duration-minutes="pendingYoloMinutes"
      @confirm="(mins) => applyComposerYolo(true, `Auto-approve on for ${mins === 60 ? '1 hour' : '8 hours'}.`, mins)"
      @cancel="confirmingYolo = false"
    />
    <RoomRetentionDialog v-if="chat.currentRoom" v-model:open="retentionDialogOpen" :room="chat.currentRoom" />
  </AppShell>
</template>
