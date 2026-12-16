<script setup lang="ts">
import { Lock, LockOpen, Plus, X } from '@lucide/vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import type { EnvRow } from '../composables/useIntegrations'

defineProps<{
  rows: EnvRow[]
}>()

const emit = defineEmits<{
  add: []
  remove: [idx: number]
  keyInput: [row: EnvRow]
  toggleSecret: [row: EnvRow]
}>()
</script>

<template>
  <div class="flex flex-col gap-2">
    <div class="flex items-center justify-between gap-2">
      <div>
        <span class="text-sm font-medium">Environment variables</span>
        <p class="text-xs text-muted-foreground">Plain values are visible and saved as config; mark tokens or passwords as Secret to seal at rest and scrub from outputs.</p>
      </div>
      <Button type="button" size="sm" variant="outline" data-mcp-env-add @click="emit('add')">
        <Plus class="size-3.5" />
        Add variable
      </Button>
    </div>

    <div v-for="(row, idx) in rows" :key="row.id" data-mcp-env-row class="flex flex-col gap-1">
      <div class="grid grid-cols-[1fr_1fr_auto_auto] items-center gap-2">
        <Input
          v-model="row.key"
          placeholder="ENV_VAR_NAME"
          autocorrect="off"
          autocapitalize="none"
          spellcheck="false"
          class="font-mono text-xs"
          data-mcp-env-key
          @update:model-value="emit('keyInput', row)"
        />
        <SecretInput
          v-if="row.isSecret"
          v-model="row.value"
          autocomplete="new-password"
          :placeholder="row.saved ? 'Saved — leave blank to keep' : 'Secret value'"
          class="font-mono text-xs"
          data-mcp-env-val
        />
        <Input
          v-else
          v-model="row.value"
          type="text"
          autocomplete="off"
          autocorrect="off"
          autocapitalize="none"
          spellcheck="false"
          placeholder="Plain value (e.g. /workspace/app.db)"
          class="font-mono text-xs"
          data-mcp-env-val
        />
        <Button
          type="button"
          size="sm"
          :variant="row.isSecret ? 'secondary' : 'outline'"
          :aria-pressed="row.isSecret"
          :title="row.isSecret ? 'Sealed secret (click to make plain config)' : 'Plain config value (click to mark as secret)'"
          data-mcp-env-secret
          @click="emit('toggleSecret', row)"
        >
          <Lock v-if="row.isSecret" class="size-3.5" />
          <LockOpen v-else class="size-3.5" />
          {{ row.isSecret ? 'Secret' : 'Plain' }}
        </Button>
        <Button type="button" size="icon-sm" variant="ghost" aria-label="Remove variable" data-mcp-env-remove @click="emit('remove', idx)">
          <X class="size-4" />
        </Button>
      </div>
      <p v-if="row.description || row.required !== undefined" data-mcp-env-meta class="flex flex-wrap items-center gap-1.5 pl-1 text-[11px] text-muted-foreground">
        <Badge v-if="row.required !== undefined" :variant="row.required ? 'secondary' : 'outline'" class="text-[10px]">
          {{ row.required ? 'Required' : 'Optional' }}
        </Badge>
        <span v-if="row.description">{{ row.description }}</span>
      </p>
    </div>
  </div>
</template>
