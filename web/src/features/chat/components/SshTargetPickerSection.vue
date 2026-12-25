<script setup lang="ts">
import { AlertTriangle, Terminal } from '@lucide/vue'
import { computed, useId } from 'vue'
import { RouterLink } from 'vue-router'
import { Label } from '@/shared/ui/label'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import type { EligibleSshTargetView } from '../types'

const props = defineProps<{
  targets: EligibleSshTargetView[]
  isShared: boolean
}>()

const emit = defineEmits<{
  close: []
}>()

const selectedId = defineModel<string>({ default: '' })
const sshSelectId = useId()

const selectedTarget = computed<EligibleSshTargetView | null>(() => {
  if (props.targets.length === 0) return null
  return props.targets.find((t) => t.id === selectedId.value) ?? props.targets[0] ?? null
})
</script>

<template>
  <div data-ssh-picker-section class="space-y-2.5 border-t border-border/60 pt-3">
    <div v-if="targets.length === 0" class="space-y-1 text-xs text-muted-foreground">
      <p>No SSH targets available yet.</p>
      <RouterLink
        :to="isShared ? '/admin/infrastructure' : '/settings/devices'"
        class="inline-block font-medium text-primary hover:underline"
        @click="emit('close')"
      >
        {{ isShared ? 'Configure SSH targets in Admin → Sandbox' : 'Manage personal SSH targets' }}
      </RouterLink>
    </div>

    <template v-else>
      <div class="space-y-1">
        <Label :for="targets.length > 1 ? sshSelectId : undefined" class="text-xs text-muted-foreground">
          SSH target
        </Label>
        <Select v-if="targets.length > 1" v-model="selectedId">
          <SelectTrigger :id="sshSelectId" data-workspace-ssh-select class="w-full pointer-coarse:min-h-11">
            <SelectValue placeholder="Choose SSH target…" />
          </SelectTrigger>
          <SelectContent>
            <SelectItem v-for="t in targets" :key="t.id" :value="t.id">
              {{ t.name }}{{ t.verified ? '' : ' (unverified)' }}
            </SelectItem>
          </SelectContent>
        </Select>
        <p v-else-if="selectedTarget" class="flex items-center gap-1.5 text-sm font-medium text-foreground">
          <Terminal class="size-3.5 shrink-0 text-primary" aria-hidden="true" />
          <span class="truncate">{{ selectedTarget.name }}</span>
        </p>
      </div>

      <p v-if="selectedTarget" class="font-mono text-[0.6875rem] break-words text-muted-foreground">
        {{ selectedTarget.username }}@{{ selectedTarget.host }}:{{ selectedTarget.port }} · {{ selectedTarget.rootPath }}
      </p>

      <p
        v-if="selectedTarget && !selectedTarget.verified"
        data-ssh-unverified-warning
        role="status"
        class="flex items-start gap-2 rounded-lg border border-status-warning/40 bg-status-warning/10 px-2.5 py-2 text-xs text-status-warning"
      >
        <AlertTriangle class="mt-0.5 size-3.5 shrink-0" aria-hidden="true" />
        <span>This target has not passed a connection test yet. Make sure its public key is in <code class="font-mono">authorized_keys</code>.</span>
      </p>
    </template>
  </div>
</template>
