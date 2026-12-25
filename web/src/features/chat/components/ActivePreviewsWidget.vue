<script setup lang="ts">
import { useQueryClient } from '@tanstack/vue-query'
import { ChevronDown, Globe, Square } from '@lucide/vue'
import { computed, ref } from 'vue'
import { useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { useActivePreviewsQuery } from '../composables/useChatConfig'
import { useChat } from '../store'
import type { ActivePreview } from '../types'

const chat = useChat()
const router = useRouter()
const queryClient = useQueryClient()
const activePreviewsQuery = useActivePreviewsQuery()
const activePreviews = computed(() => activePreviewsQuery.data.value ?? [])

const expanded = ref(false)
const stoppingId = ref<string | null>(null)
const stoppingAll = ref(false)

async function openRoomFor(p: ActivePreview) {
  await router.push(`/rooms/${p.roomId}`)
  if (p.threadId && p.threadId !== chat.currentThreadId) {
    await chat.openThread(p.threadId)
  }
}

async function stopOne(p: ActivePreview) {
  if (stoppingId.value || stoppingAll.value) return
  stoppingId.value = p.id
  try {
    await chat.stopPreviewWorkspace({
      roomId: p.roomId,
      threadId: p.threadId,
      reference: p.reference,
      agent: p.agent,
    })
    await queryClient.invalidateQueries({ queryKey: keys.chat.activePreviews() })
    toast.success('Preview stopped.')
  } catch (err) {
    toast.error(err instanceof Error ? err.message : 'Could not stop preview.')
  } finally {
    stoppingId.value = null
  }
}

async function stopAll() {
  if (stoppingAll.value || stoppingId.value) return
  stoppingAll.value = true
  try {
    await chat.stopAllActivePreviews()
    await queryClient.invalidateQueries({ queryKey: keys.chat.activePreviews() })
    toast.success('All previews stopped.')
  } catch (err) {
    toast.error(err instanceof Error ? err.message : 'Could not stop all previews.')
  } finally {
    stoppingAll.value = false
  }
}
</script>

<template>
  <div v-if="activePreviews.length > 0" data-active-previews class="px-1 pb-1">
    <button
      type="button"
      data-active-previews-trigger
      :aria-expanded="expanded"
      class="flex min-h-9 w-full items-center gap-2 rounded-xl px-2.5 py-1.5 text-left text-xs font-medium text-sidebar-foreground transition-colors hover:bg-sidebar-accent/70 pointer-coarse:min-h-11"
      @click="expanded = !expanded"
    >
      <span class="size-2 shrink-0 rounded-full bg-status-success" aria-hidden="true" />
      <Globe class="size-3.5 shrink-0 text-muted-foreground" aria-hidden="true" />
      <span class="min-w-0 flex-1 truncate">Active previews</span>
      <span class="rounded-full bg-sidebar-accent px-1.5 py-0.5 text-[11px] font-semibold tabular-nums">
        {{ activePreviews.length }}
      </span>
      <ChevronDown
        :class="['size-3.5 shrink-0 text-muted-foreground transition-transform', expanded && 'rotate-180']"
        aria-hidden="true"
      />
    </button>

    <div
      v-if="expanded"
      data-active-previews-list
      class="mt-1 flex flex-col gap-1 rounded-xl border border-sidebar-border bg-card/80 p-2 text-xs shadow-soft"
    >
      <div v-if="activePreviews.length > 1" class="flex items-center justify-between px-1 pb-1">
        <span class="text-[11px] text-muted-foreground">{{ activePreviews.length }} workspaces running</span>
        <Button
          type="button"
          variant="ghost"
          size="sm"
          data-stop-all-previews
          class="h-6 px-2 text-[11px] text-muted-foreground hover:text-destructive pointer-coarse:min-h-11"
          :disabled="stoppingAll || Boolean(stoppingId)"
          @click="stopAll"
        >
          Stop all
        </Button>
      </div>

      <div
        v-for="p in activePreviews"
        :key="p.id"
        data-active-preview-item
        class="flex items-center justify-between gap-2 rounded-lg px-1.5 py-1 hover:bg-muted/60"
      >
        <button
          type="button"
          class="min-w-0 flex-1 text-left pointer-coarse:min-h-11"
          @click="openRoomFor(p)"
        >
          <p class="truncate font-medium text-foreground">
            {{ p.roomName }}<span v-if="p.agentName" class="font-normal text-muted-foreground"> · {{ p.agentName }}</span>
          </p>
          <p class="truncate font-mono text-[11px] text-muted-foreground tabular-nums">
            {{ p.ports.map((port) => `:${port}`).join(' ') }}
          </p>
        </button>
        <Button
          type="button"
          variant="ghost"
          size="icon-xs"
          data-stop-active-preview
          class="shrink-0 text-muted-foreground hover:text-destructive pointer-coarse:min-h-11 pointer-coarse:min-w-11"
          :disabled="stoppingAll || stoppingId === p.id"
          :aria-label="`Stop preview in ${p.roomName}`"
          title="Stop preview server"
          @click="stopOne(p)"
        >
          <Square class="size-3 fill-current" />
        </Button>
      </div>
    </div>
  </div>
</template>
