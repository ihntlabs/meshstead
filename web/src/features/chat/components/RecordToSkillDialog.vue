<script setup lang="ts">
import { ShieldCheck } from '@lucide/vue'
import { useMutation, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { createSharedSkill, createSkill } from '@/features/settings/skillsApi'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Textarea } from '@/shared/ui/textarea'
import type { CompiledBrowserSkillDraft } from '../types'

const props = defineProps<{
  draft: CompiledBrowserSkillDraft | null
  agentId: string
  agentName?: string
  roomId: string | null
}>()

const open = defineModel<boolean>('open', { required: true })

const idPrefix = useId()
const queryClient = useQueryClient()
const session = useSession()

const isAdmin = computed(() => session.me?.role === 'Admin')
const canChooseScope = computed(() => isAdmin.value && Boolean(props.roomId))

const name = ref('')
const description = ref('')
const body = ref('')
const scope = ref<'room' | 'library'>('room')
const formError = ref<string | null>(null)

watch(
  () => [open.value, props.draft] as const,
  ([isOpen, draft]) => {
    if (!isOpen || !draft) return
    name.value = draft.name
    description.value = draft.description
    body.value = draft.body || draft.markdown
    scope.value = props.roomId ? 'room' : 'library'
    formError.value = null
  },
  { immediate: true },
)

const stepSummary = computed(() => {
  const count = props.draft?.stepCount ?? 0
  return `${count} ${count === 1 ? 'step' : 'steps'} captured`
})

const hostsSummary = computed(() => {
  const hosts = props.draft?.hosts ?? []
  if (!hosts.length) return ''
  if (hosts.length <= 3) return hosts.join(', ')
  return `${hosts.slice(0, 3).join(', ')} +${hosts.length - 3} more`
})

const maskedNotice = computed(() => {
  const count = props.draft?.maskedFieldCount ?? 0
  if (count <= 0) return ''
  return `${count} sensitive ${count === 1 ? 'field' : 'fields'} automatically masked — passwords were never captured.`
})

const saveMutation = useMutation({
  mutationFn: async () => {
    const trimmedName = name.value.trim()
    const trimmedDescription = description.value.trim()
    const trimmedBody = body.value.trim()
    if (scope.value === 'library' && isAdmin.value) {
      return createSharedSkill({
        name: trimmedName,
        description: trimmedDescription,
        body: trimmedBody,
        allAgents: true,
      })
    }
    return createSkill(props.agentId, {
      name: trimmedName,
      description: trimmedDescription,
      body: trimmedBody,
      scope: 'room',
      roomId: props.roomId ?? undefined,
    })
  },
  onSuccess: async (created) => {
    formError.value = null
    toast.success(`Saved skill "${created.name}".`)
    await queryClient.invalidateQueries({ queryKey: keys.skills.root() })
    open.value = false
  },
  onError: (err) => {
    formError.value = err instanceof ApiError ? err.message : 'Could not save skill.'
  },
})

const canSave = computed(
  () =>
    !saveMutation.isPending.value &&
    Boolean(name.value.trim()) &&
    Boolean(body.value.trim()) &&
    (scope.value === 'library' ? isAdmin.value : Boolean(props.agentId)),
)

function handleSubmit() {
  if (!canSave.value) return
  formError.value = null
  saveMutation.mutate()
}

function handleOpenAutoFocus(e: Event) {
  if (typeof window !== 'undefined' && !window.matchMedia?.('(pointer: fine)').matches) {
    e.preventDefault()
  }
}

const dialogOpen = computed({
  get: () => open.value,
  set: (value: boolean) => {
    if (!value && saveMutation.isPending.value) return
    open.value = value
  },
})
</script>

<template>
  <Dialog v-model:open="dialogOpen">
    <DialogContent
      data-record-skill-dialog
      class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-2xl"
      @open-auto-focus="handleOpenAutoFocus"
    >
      <DialogHeader>
        <DialogTitle>Review recorded skill</DialogTitle>
        <DialogDescription>
          <span>{{ stepSummary }}</span>
          <template v-if="hostsSummary">
            <span aria-hidden="true"> · </span>
            <span class="font-mono text-xs">{{ hostsSummary }}</span>
          </template>
          <span>. Edit the instructions below before saving.</span>
        </DialogDescription>
      </DialogHeader>

      <div
        v-if="maskedNotice"
        data-record-skill-masked-notice
        role="status"
        class="flex items-start gap-2 rounded-lg border border-notice-border bg-notice px-3 py-2 text-xs text-notice-foreground"
      >
        <ShieldCheck class="mt-0.5 size-4 shrink-0 text-notice-strong" aria-hidden="true" />
        <span>{{ maskedNotice }}</span>
      </div>

      <p
        v-if="formError"
        data-record-skill-error
        role="alert"
        class="rounded-lg border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm font-medium text-destructive"
      >
        {{ formError }}
      </p>

      <form :id="`${idPrefix}-form`" class="flex flex-col gap-3" @submit.prevent="handleSubmit">
        <div class="grid gap-3 sm:grid-cols-2">
          <div class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-name`">Skill name</Label>
            <Input
              :id="`${idPrefix}-name`"
              v-model="name"
              data-record-skill-name
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              placeholder="download-monthly-invoice"
              :disabled="saveMutation.isPending.value"
            />
          </div>

          <div class="flex flex-col gap-1.5">
            <Label :for="`${idPrefix}-scope`">Scope</Label>
            <Select v-if="canChooseScope" v-model="scope" :disabled="saveMutation.isPending.value">
              <SelectTrigger :id="`${idPrefix}-scope`" data-record-skill-scope class="w-full">
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem value="room">This private room</SelectItem>
                <SelectItem value="library">Shared library</SelectItem>
              </SelectContent>
            </Select>
            <p
              v-else
              :id="`${idPrefix}-scope`"
              data-record-skill-scope-static
              class="flex min-h-9 items-center rounded-md border border-border bg-muted/40 px-3 text-sm text-foreground"
            >
              {{ scope === 'library' ? 'Shared library' : 'This private room' }}
            </p>
          </div>
        </div>

        <div class="flex flex-col gap-1.5">
          <Label :for="`${idPrefix}-description`">Description</Label>
          <Input
            :id="`${idPrefix}-description`"
            v-model="description"
            data-record-skill-description
            placeholder="Briefly explain when the agent should use this skill"
            :disabled="saveMutation.isPending.value"
          />
        </div>

        <div class="flex flex-col gap-1.5">
          <Label :for="`${idPrefix}-body`">Procedure (SKILL.md)</Label>
          <Textarea
            :id="`${idPrefix}-body`"
            v-model="body"
            data-record-skill-body
            rows="10"
            class="font-mono text-xs leading-relaxed"
            :disabled="saveMutation.isPending.value"
          />
        </div>
      </form>

      <DialogFooter class="gap-2">
        <Button
          type="button"
          variant="outline"
          class="min-h-11 sm:min-h-9"
          :disabled="saveMutation.isPending.value"
          @click="dialogOpen = false"
        >
          Cancel
        </Button>
        <Button
          type="submit"
          :form="`${idPrefix}-form`"
          data-record-skill-save
          class="min-h-11 sm:min-h-9"
          :disabled="!canSave"
        >
          {{ saveMutation.isPending.value ? 'Saving…' : 'Save skill' }}
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
</template>
