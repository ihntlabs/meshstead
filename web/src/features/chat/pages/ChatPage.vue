<script setup lang="ts">
import { ArrowLeft, FolderOpen, MessageSquareText, Monitor, Users } from '@lucide/vue'
import { useMediaQuery } from '@vueuse/core'
import { computed, defineAsyncComponent, onWatcherCleanup, ref, useTemplateRef, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import AppShell from '@/app/AppShell.vue'
import NavButton from '@/app/NavButton.vue'
import { useSession } from '@/features/auth/store'
import { plainTitle } from '@/shared/lib/plainTitle'
import BrandMark from '@/shared/ui/BrandMark.vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Sheet, SheetContent, SheetHeader, SheetTitle } from '@/shared/ui/sheet'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import { openPreview, setThreadYolo } from '../api'
import ArchivedBanner from '../components/ArchivedBanner.vue'
import ChatMenu from '../components/ChatMenu.vue'
import Conversation from '../components/Conversation.vue'
import RoomMembersPanel from '../components/RoomMembersPanel.vue'
import RoomMenu from '../components/RoomMenu.vue'
import RoomNotices from '../components/RoomNotices.vue'
import ThreadList from '../components/ThreadList.vue'
import YoloConfirmDialog from '../components/YoloConfirmDialog.vue'

const AgentScreenPanel = defineAsyncComponent(() => import('../components/AgentScreenPanel.vue'))
const WorkspaceFilesPanel = defineAsyncComponent(() => import('../components/WorkspaceFilesPanel.vue'))
const WorkspacePreviewPanel = defineAsyncComponent(() => import('../components/WorkspacePreviewPanel.vue'))
import type { ComposerAttachment, PreviewTarget } from '../types'
import { useChat } from '../store'

const route = useRoute()
const router = useRouter()
const chat = useChat()
const session = useSession()
const wide = useMediaQuery('(min-width: 1024px)')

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
const activeThreadId = computed(() => threadId.value ?? chat.currentThreadId)
const sideThreads = computed(() => chat.threads.filter((t) => !t.isMain && t.id !== chat.currentRoom?.mainThreadId))
const threadsSheetOpen = ref(false)
const membersSheetOpen = ref(false)
const conversationEl = useTemplateRef<InstanceType<typeof Conversation>>('conversationEl')
/** The Files panel's open state lives with the page; the panel clears the workspace/folder/file selection on a thread change. */
const filesOpen = ref(false)
/** Live workspace preview panel state (mutually exclusive with Files & Screen panels). */
const previewOpen = ref(false)
const previewTarget = ref<PreviewTarget | null>(null)
/** Live agent virtual desktop (noVNC) panel state. */
const screenOpen = ref(false)
const screenPreferredAgent = ref<string | null>(null)
const screenPreferredViewOnly = ref(true)
/** Bumped when the conversation says the thread's checkpoints were re-read: the panel refreshes badges, keeping the open path. */
const filesRefreshKey = ref(0)

const roomAgents = computed(() => {
  const room = chat.currentRoom
  if (!room) return []
  return room.agents.map((id) => ({
    id,
    displayName: chat.agents.find((a) => a.id === id)?.displayName ?? id,
  }))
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

const roomMemberCount = computed(() => (chat.currentRoom ? chat.currentRoom.people.length + chat.currentRoom.agents.length : 0))
const membersVisible = computed(() =>
  isSharedRoom.value
  && (wide.value
    ? chat.membersPanelPreferredOpen && !filesOpen.value && !previewOpen.value && !screenOpen.value
    : membersSheetOpen.value),
)

function toggleMembersPanel() {
  if (!isSharedRoom.value) return
  if (wide.value) {
    if (filesOpen.value || previewOpen.value || screenOpen.value) {
      filesOpen.value = false
      previewOpen.value = false
      screenOpen.value = false
      chat.setMembersPanelPreferredOpen(true)
    } else {
      chat.setMembersPanelPreferredOpen(!chat.membersPanelPreferredOpen)
    }
    return
  }
  membersSheetOpen.value = !membersSheetOpen.value
}

function setMembersPanelOpen(next: boolean) {
  if (wide.value) chat.setMembersPanelPreferredOpen(next)
  else membersSheetOpen.value = next
}

function handleMention(token: string) {
  if (!wide.value) membersSheetOpen.value = false
  conversationEl.value?.insertMention(token)
}

function toggleFilesPanel() {
  filesOpen.value = !filesOpen.value
  if (filesOpen.value) {
    previewOpen.value = false
    screenOpen.value = false
  }
}

function toggleScreenPanel() {
  screenOpen.value = !screenOpen.value
  if (screenOpen.value) {
    filesOpen.value = false
    previewOpen.value = false
  }
}

async function openPreviewInNewTab(target: PreviewTarget) {
  const tid = activeThreadId.value
  if (!tid) return
  const blank = window.open('', '_blank')
  try {
    const res = await openPreview(tid, {
      reference: target.reference,
      agent: target.agent,
      port: target.port,
      path: target.path,
    })
    if (blank) {
      blank.opener = null
      blank.location.href = res.url
    } else {
      window.open(res.url, '_blank', 'noopener,noreferrer')
    }
  } catch (e) {
    blank?.close()
    toast.error(e instanceof Error ? e.message : "Couldn't open the live preview.")
  }
}

function handleOpenPreview(target: PreviewTarget, newTab: boolean) {
  if (!newTab && target.port === 6080 && target.path.startsWith('/vnc.html')) {
    screenPreferredAgent.value = target.agent ?? defaultScreenAgent.value
    screenPreferredViewOnly.value = !target.path.includes('view_only=0')
    screenOpen.value = true
    filesOpen.value = false
    previewOpen.value = false
    return
  }
  if (newTab) {
    void openPreviewInNewTab(target)
    return
  }
  previewTarget.value = target
  previewOpen.value = true
  filesOpen.value = false
  screenOpen.value = false
}

const stoppingPreview = ref(false)
async function stopCurrentPreview() {
  const roomId = chat.currentRoomId
  const target = previewTarget.value
  if (!roomId || !target || stoppingPreview.value) return
  stoppingPreview.value = true
  try {
    await chat.stopPreviewWorkspace({
      roomId,
      threadId: activeThreadId.value,
      reference: target.reference,
      agent: target.agent,
    })
    previewOpen.value = false
    previewTarget.value = null
    filesRefreshKey.value++
    toast.success('Preview server stopped.')
  } catch (e) {
    toast.error(e instanceof Error ? e.message : 'Could not stop preview server.')
  } finally {
    stoppingPreview.value = false
  }
}

watch(
  () => chat.latestLiveScreen,
  (ev) => {
    if (!ev || ev.threadId !== activeThreadId.value) return
    screenPreferredAgent.value = ev.agent || defaultScreenAgent.value
    screenPreferredViewOnly.value = ev.viewOnly
    filesOpen.value = false
    previewOpen.value = false
    screenOpen.value = true
  },
)

watch([roomId, threadId, composingNew], () => {
  previewOpen.value = false
  previewTarget.value = null
  screenOpen.value = false
  screenPreferredAgent.value = null
  screenPreferredViewOnly.value = true
  threadsSheetOpen.value = false
  membersSheetOpen.value = false
})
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

const confirmingYolo = ref(false)
const yoloBusy = ref(false)

async function applyComposerYolo(enabled: boolean, message: string) {
  const pid = session.me?.personId
  if (!pid) return
  yoloBusy.value = true
  try {
    let tid = activeThreadId.value
    if (!tid) {
      if (!enabled || !roomId.value) return
      if (!composingNew.value && (isSharedRoom.value || isDirectRoom.value)) {
        tid = await chat.ensureMainThread(roomId.value)
        await chat.openThread(tid)
      } else {
        tid = await chat.startThread('New thread')
        await router.replace(`/rooms/${roomId.value}/threads/${tid}`)
      }
    }
    const res = await setThreadYolo(tid, enabled)
    chat.setThreadYoloState(tid, pid, res.active, res.until)
    confirmingYolo.value = false
    toast.success(message)
  } catch (e) {
    toast.error(`Auto-approve could not be updated: ${e instanceof Error ? e.message : 'unknown error'}.`)
  } finally {
    yoloBusy.value = false
  }
}

async function send(text: string, attachments?: ComposerAttachment[]) {
  const trimmed = text.trim().toLowerCase()
  if (trimmed === '/yolo' || trimmed === '/yolo on' || trimmed === '/yolo off') {
    if (chat.currentRoom?.archivedAt) {
      toast.error('This room is archived.')
      return
    }
    if (trimmed === '/yolo off') {
      if (!activeThreadId.value || !chat.myThreadYolo) {
        toast.info('Auto-approve is already off.')
        return
      }
      await applyComposerYolo(false, 'Auto-approve disabled.')
      return
    }
    if (chat.myThreadYolo) {
      await applyComposerYolo(true, 'Auto-approve extended for 8 hours.')
      return
    }
    confirmingYolo.value = true
    return
  }

  if (trimmed === '/new') {
    if (roomId.value) await router.push(`/rooms/${roomId.value}/new`)
    return
  }

  const rawTrimmed = text.trim()
  const steerMatch = /^\/steer(?:\s+([\s\S]*))?$/i.exec(rawTrimmed)
  if (steerMatch) {
    const running = chat.timeline.flatMap((item) => (item.kind === 'typing' ? [item] : []))
    if (!running.length) {
      toast.info('No active response to steer.')
      return
    }
    const rest = (steerMatch[1] ?? '').trim()
    if (!rest) {
      toast.info('Add an instruction after /steer, e.g. /steer use TypeScript')
      return
    }
    let target = running[running.length - 1]!
    let instruction = rest
    if (running.length > 1 && rest.startsWith('@')) {
      for (const turn of running) {
        for (const handle of [turn.agent, turn.agentName]) {
          if (!handle) continue
          const prefix = `@${handle}`
          if (rest.toLowerCase().startsWith(prefix.toLowerCase())) {
            const after = rest.slice(prefix.length)
            if (after === '' || /^\s/.test(after)) {
              target = turn
              instruction = after.trim()
              break
            }
          }
        }
        if (instruction !== rest) break
      }
      if (!instruction) {
        toast.info('Add an instruction after /steer, e.g. /steer use TypeScript')
        return
      }
    }
    try {
      await chat.steerTurn(target.turnId, instruction)
      toast.success(`Steered ${target.agentName}.`)
    } catch (e) {
      toast.error(e instanceof Error ? e.message : 'Could not steer response. Try again.')
    }
    return
  }

  if (trimmed === '/stop') {
    const running = chat.timeline.flatMap((item) => (item.kind === 'typing' ? [item.turnId] : []))
    if (!running.length) {
      toast.info('No active response.')
      return
    }
    try {
      await Promise.all(running.map((id) => chat.stopTurn(id)))
      toast.success('Response stopped.')
    } catch (e) {
      toast.error(e instanceof Error ? e.message : 'Could not stop response. Try again.')
    }
    return
  }

  try {
    const id = await chat.send(text, attachments, { asNewThread: composingNew.value })
    if (composingNew.value || (chat.currentRoom?.kind === 'Private' && id !== threadId.value)) {
      await router.replace(`/rooms/${roomId.value}/threads/${id}`)
    }
  } catch (e) {
    toast.error(`Your message wasn't sent: ${e instanceof Error ? e.message : 'unknown error'}.`)
  }
}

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
const subtitle = computed(() => {
  const room = chat.currentRoom
  if (!room) return ''
  if (answeringNames.value.length) return `${answeringNames.value.join(' and ')} ${answeringNames.value.length > 1 ? 'are' : 'is'} responding`
  if (room.kind === 'Private') return 'Agent'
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
    <div v-if="!roomId" class="hidden flex-1 items-center justify-center p-8 lg:flex">
      <Empty class="border-0">
        <EmptyHeader class="gap-2">
          <EmptyMedia><BrandMark :size="72" /></EmptyMedia>
          <EmptyTitle class="font-serif text-[1.75rem] font-semibold tracking-[-0.01em]">Select a room</EmptyTitle>
          <EmptyDescription class="max-w-sm text-[0.9375rem] leading-relaxed text-muted-foreground">Choose an agent, direct message, or room from the sidebar.</EmptyDescription>
        </EmptyHeader>
      </Empty>
    </div>

    <div v-else class="flex min-h-0 flex-1">
      <!-- Threads in this room -->
      <section
        v-if="(wide && !isDirectRoom) || depth === 1"
        class="page-in flex w-full flex-col border-r bg-background lg:w-72 lg:shrink-0"
        aria-label="Threads"
      >
        <header class="flex min-h-16 items-center gap-2 px-3 pt-[max(0.75rem,env(safe-area-inset-top))] pb-3 lg:px-4">
          <Button v-if="!wide" variant="ghost" size="icon" class="rounded-pill" aria-label="Back to rooms" @click="router.push('/')"><ArrowLeft /></Button>
          <h1 class="min-w-0 flex-1 truncate font-serif text-xl font-semibold tracking-[-0.01em]">{{ chat.currentRoom?.name }}</h1>
          <!-- Keyed: a question it has open is about that room, and goes with it. -->
          <RoomMenu v-if="chat.currentRoom?.kind === 'Shared' || chat.currentRoom?.kind === 'Direct'" :key="chat.currentRoom.id" :room="chat.currentRoom" />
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
      <section v-if="wide || depth === 2" class="page-in flex min-w-0 flex-1 flex-col" aria-label="Conversation">
        <header class="flex min-h-16 items-center gap-2 border-b bg-background/90 px-2 pt-[max(0.5rem,env(safe-area-inset-top))] pb-2 backdrop-blur sm:px-6">
          <Button
            v-if="!wide"
            variant="ghost"
            size="icon"
            class="rounded-pill"
            :aria-label="isDirectRoom || isMainStream ? 'Back to rooms' : 'Back to conversations'"
            @click="router.push(isDirectRoom || isMainStream ? '/' : `/rooms/${roomId}`)"
          >
            <ArrowLeft />
          </Button>
          <template v-if="chat.currentRoom">
            <SpeakerAvatar v-if="chat.currentRoom.kind === 'Private'" :name="chat.currentRoom.name" agent :working="chat.answering" />
            <SpeakerAvatar v-else-if="chat.currentRoom.kind === 'Direct'" :name="chat.currentRoom.name" :working="chat.answering" :presence="directPeerPresence" />
            <span v-else class="relative grid size-9 shrink-0 place-items-center rounded-person bg-secondary text-secondary-foreground" aria-hidden="true">
              <Users class="size-[1.125rem]" />
              <Transition name="ember"><span v-if="chat.answering" class="ember" /></Transition>
            </span>
          </template>
          <div class="flex min-w-0 flex-1 flex-col pl-1">
            <h2 class="truncate font-serif text-lg leading-tight font-semibold tracking-[-0.01em]">{{ title }}</h2>
            <p v-if="subtitle" class="truncate text-sm text-muted-foreground" aria-live="polite">{{ subtitle }}</p>
          </div>
          <span
            v-if="sharedMemoryAgents.length"
            data-shared-memory-pill
            :title="sharedMemoryTooltip"
            class="inline-flex shrink-0 items-center gap-1 rounded-full border border-border/70 bg-muted/60 px-2.5 py-0.5 text-xs font-medium text-muted-foreground"
          >
            Shared memory
          </span>
          <Button
            v-if="!wide && isSharedRoom"
            variant="ghost"
            size="icon"
            class="relative rounded-pill"
            aria-label="Threads"
            data-open-threads
            @click="threadsSheetOpen = true"
          >
            <MessageSquareText />
            <Badge v-if="sideThreads.length" variant="secondary" class="absolute -top-0.5 -right-0.5 h-4 min-w-4 px-1 text-[0.65rem] tabular-nums">
              {{ sideThreads.length }}
            </Badge>
          </Button>
          <RoomMenu
            v-if="chat.currentRoom && (isDirectRoom || (!wide && isSharedRoom))"
            :key="`header-${chat.currentRoom.id}`"
            :room="chat.currentRoom"
          />
          <ChatMenu
            v-if="chat.currentThread && !isMainStream && !composingNew"
            :key="`header-thread-${chat.currentThread.id}`"
            :thread="chat.currentThread"
            @hidden="router.replace(`/rooms/${roomId}`)"
          />
          <Button
            v-if="isSharedRoom && chat.currentRoom"
            :variant="membersVisible ? 'secondary' : 'ghost'"
            size="sm"
            class="h-9 gap-1.5 rounded-pill px-2.5"
            aria-label="Members"
            data-open-members
            :aria-expanded="membersVisible"
            @click="toggleMembersPanel"
          >
            <Users class="size-4" />
            <span class="text-xs font-semibold tabular-nums">{{ roomMemberCount }}</span>
          </Button>
          <Button
            v-if="activeThreadId && roomAgents.length"
            :variant="screenOpen ? 'secondary' : 'ghost'"
            size="icon"
            class="rounded-pill"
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
            class="rounded-pill"
            aria-label="Files"
            :aria-expanded="filesOpen"
            @click="toggleFilesPanel"
          >
            <FolderOpen />
          </Button>
          <NavButton />
        </header>
        <ArchivedBanner v-if="chat.currentRoom?.kind === 'Shared' && chat.currentRoom.archivedAt" :room="chat.currentRoom" />
        <Conversation ref="conversationEl" @send="send" @checkpoints-changed="filesRefreshKey++" @open-preview="handleOpenPreview">
          <template #end>
            <RoomNotices v-if="chat.currentRoom?.kind === 'Shared' && chat.currentRoomId" :room-id="chat.currentRoomId" mode="latest" />
          </template>
        </Conversation>
      </section>

      <Sheet v-if="!wide && isSharedRoom" v-model:open="threadsSheetOpen">
        <SheetContent side="right" class="flex w-80 max-w-[90vw] flex-col p-0">
          <SheetHeader class="border-b px-4 py-3">
            <SheetTitle>{{ chat.currentRoom?.name }} threads</SheetTitle>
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
        :open="membersVisible"
        :room="chat.currentRoom"
        :wide="wide"
        @update:open="setMembersPanelOpen"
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
      />
    </div>
    <YoloConfirmDialog
      :open="confirmingYolo"
      :busy="yoloBusy"
      @confirm="applyComposerYolo(true, 'Yolo mode on for 8 hours.')"
      @cancel="confirmingYolo = false"
    />
  </AppShell>
</template>
