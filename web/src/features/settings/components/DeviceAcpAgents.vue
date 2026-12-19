<script setup lang="ts">
import { Terminal } from '@lucide/vue'
import { formatAcpPresetLabel } from '@/features/chat/lib/acpPreset'
import { Badge } from '@/shared/ui/badge'
import type { AdvertisedAcpAgentView } from '../devicesApi'

defineProps<{
  agents?: AdvertisedAcpAgentView[] | null
}>()
</script>

<template>
  <div v-if="agents?.length" data-device-acp-agents class="flex min-w-0 flex-wrap items-center gap-1.5 pt-0.5">
    <Badge
      v-for="agent in agents"
      :key="agent.slug"
      variant="outline"
      :data-device-acp-agent-chip="agent.slug"
      class="h-auto max-w-full flex-wrap justify-start gap-x-1 gap-y-0.5 border-primary/30 bg-primary/10 py-0.5 text-left text-xs font-medium whitespace-normal text-primary"
    >
      <Terminal class="size-3 shrink-0" aria-hidden="true" />
      <span>{{ formatAcpPresetLabel(agent.preset) }}</span>
      <span class="min-w-0 font-mono font-normal break-all">@{{ agent.agentId }}</span>
      <span v-if="agent.defaultRootAlias" class="min-w-0 font-mono font-normal break-all text-primary/80">· root: {{ agent.defaultRootAlias }}</span>
    </Badge>
  </div>
</template>
