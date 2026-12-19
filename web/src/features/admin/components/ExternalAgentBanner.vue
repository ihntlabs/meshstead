<script setup lang="ts">
import { Globe, RefreshCw } from '@lucide/vue'
import type { AgentSummary } from '@/features/chat/types'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'

defineProps<{
  agent: AgentSummary | null
  isExternalAcp: boolean
  isExternalA2a: boolean
}>()

const emit = defineEmits<{
  editA2a: []
}>()
</script>

<template>
  <p v-if="isExternalAcp" data-external-acp-notice role="status" class="mb-4 rounded-xl border border-primary/30 bg-primary/10 px-3.5 py-2.5 text-sm text-primary">
    Managed by <code class="font-mono text-xs">meshstead-node</code>. Runtime, model, routing, and tools are configured locally on the owner's workstation.
  </p>
  <div v-else-if="isExternalA2a && agent?.a2a" data-external-a2a-notice role="status" class="mb-4 flex flex-col gap-3 rounded-xl border border-primary/30 bg-primary/10 px-3.5 py-3 text-sm sm:flex-row sm:items-center sm:justify-between">
    <div class="min-w-0 space-y-1">
      <p class="flex flex-wrap items-center gap-1.5 font-medium text-primary">
        <Globe class="size-4 shrink-0" aria-hidden="true" />
        <span>External HTTP A2A v1.0 Peer</span>
        <Badge variant="outline" class="font-mono text-[0.6875rem]">{{ agent.a2a.streamingSupported ? 'Streaming' : 'Standard' }}</Badge>
      </p>
      <p class="font-mono text-xs break-all text-muted-foreground">{{ agent.a2a.baseUrl }}</p>
      <div v-if="agent.a2a.skills.length" class="flex flex-wrap gap-1 pt-0.5">
        <Badge v-for="s in agent.a2a.skills" :key="s.id" variant="secondary" class="text-[0.6875rem] font-normal">{{ s.name }}</Badge>
      </div>
    </div>
    <Button type="button" size="sm" variant="outline" data-edit-a2a-peer class="shrink-0 pointer-coarse:min-h-11" @click="emit('editA2a')">
      <RefreshCw class="size-3.5" aria-hidden="true" />
      Edit / Rediscover
    </Button>
  </div>
</template>
