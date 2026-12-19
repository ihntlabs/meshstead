<script setup lang="ts">
import { BookmarkCheck, Circle, Square } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import * as chatApi from '../api'
import type { CompiledBrowserSkillDraft } from '../types'

const props = defineProps<{
  open: boolean
  isPrivateRoom: boolean
  threadId: string
  agent: string
}>()

const emit = defineEmits<{
  recordingStarted: []
  recordingStopped: [draft: CompiledBrowserSkillDraft]
}>()

const queryClient = useQueryClient()
const localRecording = shallowRef<boolean | null>(null)

watch(
  () => [props.threadId, props.agent] as const,
  () => {
    localRecording.value = null
  },
)

const enabled = computed(
  () => props.open && props.isPrivateRoom && Boolean(props.threadId) && Boolean(props.agent),
)

const sessionQuery = useQuery({
  queryKey: computed(() => keys.browserProfiles.threadSession(props.threadId, props.agent)),
  queryFn: () => chatApi.getThreadBrowserSession(props.threadId, props.agent),
  enabled,
})

const status = computed(() => sessionQuery.data.value ?? null)
const secretKeyConfigured = computed(() => status.value?.secretKeyConfigured ?? true)
const privateEligible = computed(() => status.value?.privateEligible ?? true)
const isRecording = computed(() => localRecording.value ?? status.value?.recordingActive ?? false)

const statusLabel = computed(() => {
  const s = status.value
  if (!s) return ''
  if (!s.privateEligible) return 'Ephemeral session'
  if (s.profile) {
    const domains = s.profile.domains
    if (domains.length === 0) return 'Session saved'
    if (domains.length === 1) return `Saved: ${domains[0]}`
    return `Saved: ${domains[0]} (+${domains.length - 1})`
  }
  return 'Session not saved'
})

const saveMutation = useMutation({
  mutationFn: () => chatApi.saveThreadBrowserProfile(props.threadId, props.agent),
  onSuccess: async () => {
    toast.success('Browser session saved securely.')
    await queryClient.invalidateQueries({ queryKey: keys.browserProfiles.root() })
  },
  onError: (err) => {
    toast.error(err instanceof ApiError ? err.message : 'Could not save browser session.')
  },
})

const startMutation = useMutation({
  mutationFn: () => chatApi.startScreenRecording(props.threadId, props.agent),
  onSuccess: async () => {
    localRecording.value = true
    emit('recordingStarted')
    await queryClient.invalidateQueries({
      queryKey: keys.browserProfiles.threadSession(props.threadId, props.agent),
    })
  },
  onError: (err) => {
    toast.error(err instanceof ApiError ? err.message : 'Could not start recording.')
  },
})

const stopMutation = useMutation({
  mutationFn: () => chatApi.stopScreenRecording(props.threadId, props.agent),
  onSuccess: async (draft) => {
    localRecording.value = false
    emit('recordingStopped', draft)
    await queryClient.invalidateQueries({
      queryKey: keys.browserProfiles.threadSession(props.threadId, props.agent),
    })
  },
  onError: (err) => {
    toast.error(err instanceof ApiError ? err.message : 'Could not stop recording.')
  },
})

const recordingBusy = computed(() => startMutation.isPending.value || stopMutation.isPending.value)
const saveDisabled = computed(
  () => saveMutation.isPending.value || !secretKeyConfigured.value || !privateEligible.value,
)
const saveTooltip = computed(() => {
  if (!secretKeyConfigured.value) {
    return 'Configure a secrets encryption key on this server to save browser sessions.'
  }
  if (!privateEligible.value) {
    return 'Browser sessions can only be saved in private 1:1 chats.'
  }
  return undefined
})
</script>

<template>
  <div
    v-if="isPrivateRoom && threadId && agent"
    data-screen-session-toolbar
    class="flex flex-wrap items-center justify-between gap-2 border-b border-border/60 bg-muted/30 px-3 py-2 text-xs"
  >
    <div class="flex min-w-0 items-center gap-2 text-muted-foreground">
      <span
        v-if="isRecording"
        data-screen-recording-indicator
        class="inline-flex items-center gap-1.5 font-medium text-foreground"
      >
        <span class="size-2 shrink-0 rounded-full bg-destructive" aria-hidden="true" />
        Recording…
      </span>
      <span v-else-if="statusLabel" data-screen-profile-status class="truncate">
        {{ statusLabel }}
      </span>
      <span v-if="!isRecording && status && !secretKeyConfigured" class="hidden text-muted-foreground/80 sm:inline">
        · Encryption key required
      </span>
    </div>

    <div class="flex flex-wrap items-center gap-1.5">
      <Button
        type="button"
        variant="outline"
        size="sm"
        class="h-8 gap-1.5 px-2.5 text-xs pointer-coarse:min-h-11"
        data-save-browser-profile
        :disabled="saveDisabled"
        :title="saveTooltip"
        @click="saveMutation.mutate()"
      >
        <BookmarkCheck class="size-3.5" aria-hidden="true" />
        {{ saveMutation.isPending.value ? 'Saving…' : 'Save session' }}
      </Button>

      <Button
        v-if="!isRecording"
        type="button"
        variant="outline"
        size="sm"
        class="h-8 gap-1.5 px-2.5 text-xs pointer-coarse:min-h-11"
        data-start-screen-recording
        :disabled="recordingBusy || !privateEligible"
        @click="startMutation.mutate()"
      >
        <Circle class="size-3 fill-destructive text-destructive" aria-hidden="true" />
        {{ startMutation.isPending.value ? 'Starting…' : 'Record skill' }}
      </Button>

      <Button
        v-else
        type="button"
        variant="secondary"
        size="sm"
        class="h-8 gap-1.5 px-2.5 text-xs text-destructive hover:bg-destructive/10 pointer-coarse:min-h-11"
        data-stop-screen-recording
        :disabled="recordingBusy"
        @click="stopMutation.mutate()"
      >
        <Square class="size-3 fill-current" aria-hidden="true" />
        {{ stopMutation.isPending.value ? 'Stopping…' : 'Stop & review skill' }}
      </Button>
    </div>
  </div>
</template>
