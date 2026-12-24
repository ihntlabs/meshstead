import { computed, ref, shallowRef, type Ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { openPreview } from '../api'
import { usePreviewConfigQuery } from './useChatConfig'
import { useChat } from '../store'
import type { PreviewTarget, TurnPart } from '../types'

export type ActiveSidePanel =
  | { kind: 'none' }
  | { kind: 'files' }
  | { kind: 'preview'; target: PreviewTarget }
  | { kind: 'screen'; agent: string | null; viewOnly: boolean }

export interface UseChatPanelsOptions {
  wide: Ref<boolean>
  isSharedRoom: Ref<boolean>
  activeThreadId: Ref<string | null>
  roomId: Ref<string | null>
  threadId: Ref<string | null>
  composingNew: Ref<boolean>
  defaultScreenAgent: Ref<string | null>
  previewEnabled?: Ref<boolean>
}

function parseLivePreviewTarget(part: TurnPart): PreviewTarget | null {
  const inner = part.part
  if (inner.kind !== 'preview' || inner.kindVersion !== 1 || typeof inner.data !== 'object' || inner.data === null) return null
  const d = inner.data as Record<string, unknown>
  if (
    typeof d.agent !== 'string' || !d.agent
    || typeof d.port !== 'number' || !Number.isInteger(d.port) || d.port < 1 || d.port > 65535 || d.port === 3128
    || d.port === 6080
    || typeof d.path !== 'string' || !d.path.startsWith('/')
    || typeof d.title !== 'string' || !d.title
  ) {
    return null
  }
  return { agent: d.agent, port: d.port, path: d.path, title: d.title }
}

export function useChatPanels(options: UseChatPanelsOptions) {
  const {
    wide,
    isSharedRoom,
    activeThreadId,
    roomId,
    threadId,
    composingNew,
    defaultScreenAgent,
  } = options

  const chat = useChat()
  const previewConfigQuery = options.previewEnabled ? null : usePreviewConfigQuery()
  const isPreviewEnabled = computed(() =>
    options.previewEnabled ? options.previewEnabled.value : (previewConfigQuery?.data.value?.enabled ?? false),
  )

  const activePanel = shallowRef<ActiveSidePanel>({ kind: 'none' })
  const threadsSheetOpen = ref(false)
  const membersSheetOpen = ref(false)
  const filesRefreshKey = ref(0)
  const stoppingPreview = ref(false)
  const dismissedPreviewThreads = new Set<string>()
  const seenPreviewPartIds = new Set<string>()
  let seededThreadId: string | null = null

  const filesOpen = computed({
    get: () => activePanel.value.kind === 'files',
    set: (open: boolean) => {
      activePanel.value = open ? { kind: 'files' } : { kind: 'none' }
    },
  })

  const previewOpen = computed({
    get: () => activePanel.value.kind === 'preview',
    set: (open: boolean) => {
      if (!open && activePanel.value.kind === 'preview') {
        if (activeThreadId.value) dismissedPreviewThreads.add(activeThreadId.value)
        activePanel.value = { kind: 'none' }
      }
    },
  })

  const previewTarget = computed<PreviewTarget | null>(() =>
    activePanel.value.kind === 'preview' ? activePanel.value.target : null,
  )

  const screenOpen = computed({
    get: () => activePanel.value.kind === 'screen',
    set: (open: boolean) => {
      activePanel.value = open
        ? { kind: 'screen', agent: null, viewOnly: true }
        : { kind: 'none' }
    },
  })

  const screenPreferredAgent = computed(() =>
    activePanel.value.kind === 'screen' ? activePanel.value.agent : null,
  )

  const screenPreferredViewOnly = computed(() =>
    activePanel.value.kind === 'screen' ? activePanel.value.viewOnly : true,
  )

  const membersVisible = computed(() =>
    isSharedRoom.value
    && (wide.value
      ? chat.membersPanelPreferredOpen && activePanel.value.kind === 'none'
      : membersSheetOpen.value),
  )

  function toggleMembersPanel() {
    if (!isSharedRoom.value) return
    if (wide.value) {
      if (activePanel.value.kind !== 'none') {
        activePanel.value = { kind: 'none' }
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

  function toggleFilesPanel() {
    filesOpen.value = !filesOpen.value
  }

  function toggleScreenPanel() {
    screenOpen.value = !screenOpen.value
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
      activePanel.value = {
        kind: 'screen',
        agent: target.agent ?? defaultScreenAgent.value,
        viewOnly: !target.path.includes('view_only=0'),
      }
      return
    }
    if (newTab) {
      void openPreviewInNewTab(target)
      return
    }
    if (activeThreadId.value) dismissedPreviewThreads.delete(activeThreadId.value)
    activePanel.value = { kind: 'preview', target }
  }

  async function stopCurrentPreview() {
    const currentRoomId = chat.currentRoomId
    const target = previewTarget.value
    if (!currentRoomId || !target || stoppingPreview.value) return
    stoppingPreview.value = true
    try {
      await chat.stopPreviewWorkspace({
        roomId: currentRoomId,
        threadId: activeThreadId.value,
        reference: target.reference,
        agent: target.agent,
      })
      activePanel.value = { kind: 'none' }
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
      activePanel.value = {
        kind: 'screen',
        agent: ev.agent || defaultScreenAgent.value,
        viewOnly: ev.viewOnly,
      }
    },
  )

  watch(
    [activeThreadId, () => chat.loadingThread, () => chat.parts],
    ([tid, loading, partsByTurn]) => {
      if (!tid || loading) {
        seededThreadId = null
        seenPreviewPartIds.clear()
        return
      }
      const allParts = Object.values(partsByTurn).flat()
      if (seededThreadId !== tid) {
        seededThreadId = tid
        seenPreviewPartIds.clear()
        for (const p of allParts) {
          if (p.part.kind === 'preview') seenPreviewPartIds.add(p.part.partId)
        }
        return
      }
      const freshTargets: PreviewTarget[] = []
      for (const p of allParts) {
        if (p.threadId !== tid || p.part.kind !== 'preview' || seenPreviewPartIds.has(p.part.partId)) continue
        seenPreviewPartIds.add(p.part.partId)
        const target = parseLivePreviewTarget(p)
        if (target) freshTargets.push(target)
      }
      if (!freshTargets.length || !isPreviewEnabled.value) return
      const latest = freshTargets.at(-1)!
      const cur = activePanel.value
      const sameOpen = cur.kind === 'preview' && cur.target.port === latest.port && cur.target.path === latest.path
      if (sameOpen) {
        activePanel.value = { kind: 'preview', target: { ...latest } }
        return
      }
      if (wide.value && !dismissedPreviewThreads.has(tid)) {
        activePanel.value = { kind: 'preview', target: latest }
      }
    },
    { immediate: true },
  )

  watch(filesRefreshKey, () => {
    if (activePanel.value.kind === 'preview') {
      activePanel.value = { kind: 'preview', target: { ...activePanel.value.target } }
    }
  })

  watch([roomId, threadId, composingNew], () => {
    activePanel.value = { kind: 'none' }
    threadsSheetOpen.value = false
    membersSheetOpen.value = false
  })

  return {
    activePanel,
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
  }
}
