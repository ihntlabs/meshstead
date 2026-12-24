<script setup lang="ts">
import { Check, Copy } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { useId } from 'vue'
import { Button } from '@/shared/ui/button'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'

const props = defineProps<{
  branch?: string | null
  fetchCommand?: string | null
}>()

const cmdInputId = useId()
const { copy, copied } = useClipboard({ source: () => props.fetchCommand ?? '', legacy: true })
</script>

<template>
  <div v-if="branch || fetchCommand" data-clone-fetch-snippet class="space-y-2 rounded-lg border border-primary/25 bg-primary/5 p-2.5">
    <div v-if="branch" class="flex items-baseline justify-between gap-2 text-xs">
      <span class="shrink-0 text-muted-foreground">Branch</span>
      <code data-clone-branch class="min-w-0 truncate font-mono text-foreground">{{ branch }}</code>
    </div>

    <div v-if="fetchCommand" class="space-y-1">
      <Label :for="cmdInputId" class="text-[0.6875rem] text-muted-foreground">Fetch into your repo</Label>
      <div class="flex items-center gap-1.5">
        <Input
          :id="cmdInputId"
          :model-value="fetchCommand"
          readonly
          autocorrect="off"
          autocapitalize="off"
          spellcheck="false"
          data-clone-fetch-command
          class="h-8 min-w-0 flex-1 bg-background font-mono text-[0.6875rem] pointer-coarse:min-h-11"
        />
        <Button
          type="button"
          variant="outline"
          size="icon"
          data-copy-clone-fetch
          class="size-8 shrink-0 pointer-coarse:min-h-11 pointer-coarse:min-w-11"
          aria-label="Copy git fetch command"
          @click="copy(fetchCommand)"
        >
          <Check v-if="copied" class="size-3.5 text-status-success" aria-hidden="true" />
          <Copy v-else class="size-3.5" aria-hidden="true" />
        </Button>
      </div>
    </div>
  </div>
</template>
