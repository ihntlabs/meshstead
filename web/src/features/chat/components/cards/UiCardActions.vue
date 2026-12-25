<script setup lang="ts">
import { ArrowRight, Check, Copy, ExternalLink, Loader2, Send } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { inject, onBeforeUnmount, ref } from 'vue'
import { routerKey } from 'vue-router'
import { isInternalSpaPath } from '@/shared/lib/markdown'
import { Button, buttonVariants } from '@/shared/ui/button'
import { Tooltip, TooltipContent, TooltipProvider, TooltipTrigger } from '@/shared/ui/tooltip'
import { cn } from '@/shared/lib/utils'
import { isSafeCardUrl } from './parseUiCard'
import type { UiCardAction, UiCardActionStyle } from './types'

const props = defineProps<{
  actions: UiCardAction[]
  untrusted?: boolean
}>()

const emit = defineEmits<{
  actionPrompt: [text: string, autoSend: boolean]
}>()

const router = inject(routerKey, null)
const { copy } = useClipboard({ legacy: true })
const copiedIndex = ref<number | null>(null)
const pendingIndex = ref<number | null>(null)
let copiedTimer: ReturnType<typeof setTimeout> | null = null
let pendingTimer: ReturnType<typeof setTimeout> | null = null

onBeforeUnmount(() => {
  if (copiedTimer) clearTimeout(copiedTimer)
  if (pendingTimer) clearTimeout(pendingTimer)
})

function variantFor(style?: UiCardActionStyle): 'default' | 'secondary' | 'outline' | 'destructive' {
  if (style === 'primary') return 'default'
  if (style === 'secondary') return 'secondary'
  if (style === 'danger') return 'destructive'
  return 'outline'
}

function handleSendPrompt(index: number, prompt: string) {
  if (pendingIndex.value === index) return
  emit('actionPrompt', prompt, !props.untrusted)
  if (!props.untrusted) {
    pendingIndex.value = index
    if (pendingTimer) clearTimeout(pendingTimer)
    pendingTimer = setTimeout(() => {
      pendingIndex.value = null
      pendingTimer = null
    }, 1000)
  }
}

function handleInternalLinkClick(e: MouseEvent, url: string) {
  if (
    e.button === 0
    && !e.metaKey
    && !e.ctrlKey
    && !e.shiftKey
    && !e.altKey
    && isInternalSpaPath(url)
    && router
  ) {
    e.preventDefault()
    void router.push(url)
  }
}

async function handleCopy(index: number, text: string) {
  try {
    await copy(text)
  } catch {
    return
  }
  copiedIndex.value = index
  if (copiedTimer) clearTimeout(copiedTimer)
  copiedTimer = setTimeout(() => {
    copiedIndex.value = null
    copiedTimer = null
  }, 1500)
}
</script>

<template>
  <TooltipProvider>
    <div data-card-actions class="flex flex-wrap items-center gap-2 pt-1">
      <template v-for="(action, idx) in actions" :key="idx">
        <Tooltip v-if="action.type === 'send_prompt'">
          <TooltipTrigger as-child>
            <Button
              type="button"
              size="sm"
              class="pointer-coarse:min-h-11"
              :variant="variantFor(action.style)"
              :title="action.prompt"
              :disabled="pendingIndex === idx"
              :aria-busy="pendingIndex === idx ? 'true' : undefined"
              :data-pending="pendingIndex === idx ? 'true' : undefined"
              data-card-action="send_prompt"
              @click="handleSendPrompt(idx, action.prompt)"
            >
              <Loader2 v-if="pendingIndex === idx" class="size-3.5 animate-spin" />
              <Send v-else class="size-3.5" />
              <span>{{ action.label }}</span>
            </Button>
          </TooltipTrigger>
          <TooltipContent>
            <span class="break-words">{{ untrusted ? `Prefills composer: ${action.prompt}` : action.prompt }}</span>
          </TooltipContent>
        </Tooltip>

        <a
          v-else-if="action.type === 'open_url' && isInternalSpaPath(action.url)"
          :href="action.url"
          :data-internal-href="action.url"
          data-card-action="open_url"
          :class="cn(buttonVariants({ variant: variantFor(action.style), size: 'sm' }), 'pointer-coarse:min-h-11')"
          @click="handleInternalLinkClick($event, action.url)"
        >
          <span>{{ action.label }}</span>
          <ArrowRight class="size-3.5" />
        </a>

        <a
          v-else-if="action.type === 'open_url' && isSafeCardUrl(action.url)"
          :href="action.url"
          target="_blank"
          rel="noopener noreferrer"
          data-card-action="open_url"
          :class="cn(buttonVariants({ variant: variantFor(action.style), size: 'sm' }), 'pointer-coarse:min-h-11')"
        >
          <span>{{ action.label }}</span>
          <ExternalLink class="size-3.5" />
        </a>

        <Button
          v-else-if="action.type === 'copy'"
          type="button"
          size="sm"
          class="pointer-coarse:min-h-11"
          :variant="variantFor(action.style)"
          data-card-action="copy"
          @click="handleCopy(idx, action.text)"
        >
          <Check v-if="copiedIndex === idx" class="size-3.5 text-status-success" />
          <Copy v-else class="size-3.5" />
          <span>{{ copiedIndex === idx ? 'Copied' : action.label }}</span>
        </Button>
      </template>
    </div>
  </TooltipProvider>
</template>
