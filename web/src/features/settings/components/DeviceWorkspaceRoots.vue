<script setup lang="ts">
import { GitBranch } from '@lucide/vue'
import { computed } from 'vue'
import { Badge } from '@/shared/ui/badge'
import type { AdvertisedWorkspaceRootView, NodeWorkspacePosture } from '../devicesApi'

const props = defineProps<{
  posture?: NodeWorkspacePosture
  roots?: AdvertisedWorkspaceRootView[] | null
}>()

const postureClass = computed(() => {
  if (props.posture === 'Unconfined') return 'border-status-warning/40 text-status-warning'
  if (props.posture === 'DevToolchain') return 'border-primary/30 text-primary'
  return 'text-muted-foreground'
})
</script>

<template>
  <div v-if="posture || roots?.length" data-device-workspace-roots class="flex flex-wrap items-center gap-1.5 pt-0.5">
    <Badge
      v-if="posture"
      variant="outline"
      data-device-workspace-posture
      :class="['text-xs', postureClass]"
    >
      {{ posture }}
    </Badge>
    <Badge
      v-for="root in roots ?? []"
      :key="root.alias"
      variant="secondary"
      :data-device-root-chip="root.alias"
      class="gap-1 font-mono text-xs font-normal"
    >
      <GitBranch v-if="root.isGitRepo" class="size-3 shrink-0 text-primary" aria-hidden="true" />
      <span>{{ root.alias }}</span>
      <span class="text-muted-foreground">· {{ root.displayLeaf }}</span>
      <span v-if="root.isGitRepo" class="font-sans text-[0.6875rem] text-muted-foreground">git</span>
    </Badge>
  </div>
</template>
