<script setup lang="ts">
import { RotateCcw } from '@lucide/vue'
import { Button } from '@/shared/ui/button'
import { Spinner } from '@/shared/ui/spinner'
import type { StoppedTurnInfo } from '../types'

defineProps<{
  stoppedTurns: StoppedTurnInfo[]
  regeneratingTurnIds: ReadonlySet<string>
  disabled?: boolean
}>()

const emit = defineEmits<{
  regenerate: [turnId: string]
}>()
</script>

<template>
  <div v-if="stoppedTurns.length" data-stopped-turn-bar class="mt-4 flex flex-col gap-2">
    <div
      v-for="item in stoppedTurns"
      :key="item.turnId"
      class="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-border/70 bg-muted/50 px-3 py-2 text-xs text-muted-foreground"
    >
      <span>{{ item.agentName }} stopped.</span>
      <Button
        type="button"
        variant="outline"
        size="sm"
        data-regenerate-stopped-turn
        class="h-7 gap-1.5 px-2.5 text-xs pointer-coarse:min-h-11"
        :disabled="disabled || regeneratingTurnIds.has(item.turnId)"
        @click="emit('regenerate', item.turnId)"
      >
        <Spinner v-if="regeneratingTurnIds.has(item.turnId)" class="size-3" />
        <RotateCcw v-else class="size-3" />
        {{ regeneratingTurnIds.has(item.turnId) ? 'Regenerating…' : 'Regenerate' }}
      </Button>
    </div>
  </div>
</template>
