<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { renderMarkdown } from '@/shared/lib/markdown'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Input } from '@/shared/ui/input'
import { Textarea } from '@/shared/ui/textarea'
import { listThreads, previewShareExcerpt, shareExcerpt } from '../api'
import { useChat } from '../store'

/**
 * Preview-before-share modal: turns private conversation messages into an editable excerpt, shows the rendered
 * preview, and posts only after explicit confirmation to a chosen shared room.
 */
const props = defineProps<{ threadId: string; messageIds?: string[] }>()
const emit = defineEmits<{ shared: [result: { roomId: string; threadId: string }]; cancel: [] }>()

const chat = useChat()
const queryClient = useQueryClient()

const previewQuery = useQuery({
  queryKey: computed(() => ['share-preview', props.threadId, ...(props.messageIds ?? [])]),
  queryFn: () => previewShareExcerpt(props.threadId, props.messageIds),
})

const targetRoomId = ref('')
const targetThreadId = ref('')
const title = ref('')
const excerpt = ref('')
const initialized = ref(false)

watch(
  () => previewQuery.data.value,
  (preview) => {
    if (!preview || initialized.value) return
    initialized.value = true
    targetRoomId.value = preview.targetRooms[0]?.id ?? ''
    title.value = preview.suggestedTitle
    excerpt.value = preview.excerpt
  },
  { immediate: true },
)

watch(targetRoomId, () => {
  targetThreadId.value = ''
})

const threadsQuery = useQuery({
  queryKey: computed(() => ['share-target-threads', targetRoomId.value]),
  queryFn: () => listThreads(targetRoomId.value),
  enabled: computed(() => !!targetRoomId.value),
})

const targetThreads = computed(() => threadsQuery.data.value ?? [])
const renderedPreview = computed(() => renderMarkdown(excerpt.value.trim()))

const share = useMutation({
  mutationFn: () =>
    shareExcerpt(props.threadId, {
      targetRoomId: targetRoomId.value,
      targetThreadId: targetThreadId.value || null,
      title: !targetThreadId.value && title.value.trim() ? title.value.trim() : undefined,
      excerpt: excerpt.value,
    }),
  onSuccess: async (result) => {
    toast.success('Excerpt shared.')
    void queryClient.invalidateQueries({ queryKey: ['share-target-threads', result.roomId] })
    await chat.loadDirectory().catch(() => {})
    emit('shared', { roomId: result.roomId, threadId: result.threadId })
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'The excerpt was not shared.'),
})
</script>

<template>
  <Dialog :open="true" @update:open="(open) => { if (!open) emit('cancel') }">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-xl" :show-close-button="false">
      <form class="grid gap-4" @submit.prevent="targetRoomId && excerpt.trim() && !share.isPending.value && share.mutate()">
        <DialogHeader>
          <DialogTitle>Share excerpt to shared room</DialogTitle>
          <DialogDescription>Preview and trim what you want to share before anything leaves your private chat.</DialogDescription>
        </DialogHeader>

        <p v-if="previewQuery.isPending.value" class="text-sm text-muted-foreground">Building excerpt preview…</p>
        <p v-else-if="previewQuery.isError.value" role="alert" class="rounded-xl border border-destructive/40 bg-destructive/10 px-3 py-2 text-sm text-destructive">
          {{ previewQuery.error.value instanceof ApiError ? previewQuery.error.value.message : 'Could not build an excerpt preview.' }}
        </p>
        <template v-else-if="previewQuery.data.value">
          <p v-if="!previewQuery.data.value.targetRooms.length" class="rounded-xl border bg-muted/50 px-3 py-2 text-sm text-muted-foreground">
            No shared rooms are available to share into yet.
          </p>
          <template v-else>
            <div data-share-preview-notice class="rounded-xl border bg-muted/40 px-3 py-2 text-xs text-muted-foreground">
              Preview before sharing ({{ previewQuery.data.value.messageCount }} message{{ previewQuery.data.value.messageCount === 1 ? '' : 's' }} selected). Edit freely — your private thread is not linked.
              <span v-if="previewQuery.data.value.truncated"> Older parts were trimmed to keep the excerpt concise.</span>
            </div>

            <label class="flex flex-col gap-1.5 text-sm font-semibold">
              Shared room
              <select
                v-model="targetRoomId"
                data-share-target-room
                class="h-10 rounded-xl border border-input bg-card px-3 text-sm font-normal outline-none focus-visible:border-ring focus-visible:ring-3 focus-visible:ring-ring/50"
              >
                <option v-for="room in previewQuery.data.value.targetRooms" :key="room.id" :value="room.id">
                  {{ room.name }}{{ room.openToOrg ? ' (Everyone in org)' : '' }}
                </option>
              </select>
            </label>

            <label v-if="targetThreads.length" class="flex flex-col gap-1.5 text-sm font-semibold">
              Conversation
              <select
                v-model="targetThreadId"
                data-share-target-thread
                class="h-10 rounded-xl border border-input bg-card px-3 text-sm font-normal outline-none focus-visible:border-ring focus-visible:ring-ring/50"
              >
                <option value="">Start a new conversation</option>
                <option v-for="t in targetThreads" :key="t.id" :value="t.id">{{ t.title }}</option>
              </select>
            </label>

            <label v-if="!targetThreadId" class="flex flex-col gap-1.5 text-sm font-semibold">
              Conversation title
              <Input v-model="title" data-share-title type="text" maxlength="120" placeholder="Shared excerpt" />
            </label>

            <label class="flex flex-col gap-1.5 text-sm font-semibold">
              Excerpt
              <Textarea
                :model-value="excerpt"
                data-share-excerpt
                class="min-h-32 text-sm font-normal"
                @update:model-value="(v) => (excerpt = String(v))"
              />
            </label>

            <div class="grid gap-1.5">
              <span class="text-xs font-semibold tracking-wide text-muted-foreground uppercase">Preview</span>
              <div
                data-share-rendered-preview
                class="message-prose max-h-48 overflow-y-auto rounded-xl border bg-muted/25 px-3.5 py-2.5 text-sm"
                v-html="renderedPreview"
              />
            </div>
          </template>
        </template>

        <DialogFooter>
          <Button type="button" variant="outline" @click="emit('cancel')">Cancel</Button>
          <Button
            type="submit"
            :disabled="!previewQuery.data.value?.targetRooms.length || !targetRoomId || !excerpt.trim() || share.isPending.value"
          >
            {{ share.isPending.value ? 'Sharing…' : 'Share to room' }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
