<script setup lang="ts">
import { Shield } from '@lucide/vue'
import { useId, useTemplateRef } from 'vue'
import type { WorkspaceNetworkMode } from '@/features/admin/api'
import { Badge } from '@/shared/ui/badge'
import { Checkbox } from '@/shared/ui/checkbox'

const props = withDefaults(defineProps<{
  disabled?: boolean
}>(), {
  disabled: false,
})

const mode = defineModel<WorkspaceNetworkMode>('mode', { default: 'allowlist' })
const presets = defineModel<string[]>('presets', { default: () => ['packages', 'github'] })

const uid = useId()
const groupLabelId = `${uid}-workspace-network-label`
const radioRefs = useTemplateRef<HTMLButtonElement[]>('radioRefs')

const MODE_OPTIONS: Array<{
  value: WorkspaceNetworkMode
  label: string
  description: string
  recommended?: boolean
}> = [
  {
    value: 'allowlist',
    label: 'Allow-list',
    description: 'Only reach selected developer hosts. Change anytime in Admin → Sandbox.',
    recommended: true,
  },
  {
    value: 'full',
    label: 'Full internet',
    description: 'Reach any public HTTPS host.',
  },
  {
    value: 'off',
    label: 'Off',
    description: 'No outbound internet from workspace commands.',
  },
]

const PRESET_OPTIONS = [
  { id: 'packages', label: 'Package registries' },
  { id: 'github', label: 'GitHub' },
  { id: 'containers', label: 'Container registries' },
] as const

function chooseMode(next: WorkspaceNetworkMode) {
  if (props.disabled || mode.value === next) return
  mode.value = next
}

function onRadioKeydown(e: KeyboardEvent, index: number) {
  if (props.disabled) return
  let nextIndex: number | null = null
  if (e.key === 'ArrowRight' || e.key === 'ArrowDown') nextIndex = (index + 1) % MODE_OPTIONS.length
  else if (e.key === 'ArrowLeft' || e.key === 'ArrowUp') nextIndex = (index - 1 + MODE_OPTIONS.length) % MODE_OPTIONS.length
  else if (e.key === 'Home') nextIndex = 0
  else if (e.key === 'End') nextIndex = MODE_OPTIONS.length - 1
  if (nextIndex === null) return
  e.preventDefault()
  const option = MODE_OPTIONS[nextIndex]
  if (!option) return
  chooseMode(option.value)
  radioRefs.value?.[nextIndex]?.focus()
}

function togglePreset(presetId: string, checked: boolean | 'indeterminate') {
  if (props.disabled) return
  const isChecked = checked === true
  const current = presets.value
  if (isChecked && !current.includes(presetId)) {
    presets.value = [...current, presetId]
  } else if (!isChecked && current.includes(presetId)) {
    presets.value = current.filter((id) => id !== presetId)
  }
}
</script>

<template>
  <section
    data-quickstart-network-policy
    class="flex flex-col gap-3 rounded-2xl border border-border bg-muted/25 p-3.5"
    :aria-labelledby="groupLabelId"
  >
    <div class="flex items-center gap-2 text-sm font-medium text-foreground">
      <Shield class="size-4 shrink-0 text-primary" aria-hidden="true" />
      <span :id="groupLabelId">Workspace internet access</span>
    </div>

    <div role="radiogroup" :aria-labelledby="groupLabelId" class="flex flex-col gap-2">
      <button
        v-for="(opt, idx) in MODE_OPTIONS"
        :key="opt.value"
        ref="radioRefs"
        type="button"
        role="radio"
        :aria-checked="mode === opt.value"
        :tabindex="mode === opt.value ? 0 : -1"
        :data-quickstart-network-mode="opt.value"
        :disabled="disabled"
        :class="[
          'flex min-h-11 flex-col items-start gap-0.5 rounded-xl border px-3 py-2.5 text-left transition-colors pointer-coarse:min-h-11',
          mode === opt.value
            ? 'border-primary bg-primary/10 text-foreground'
            : 'border-border bg-card text-foreground hover:bg-muted/50',
        ]"
        @click="chooseMode(opt.value)"
        @keydown="onRadioKeydown($event, idx)"
      >
        <span class="flex flex-wrap items-center gap-2 text-sm font-medium">
          <span>{{ opt.label }}</span>
          <Badge v-if="opt.recommended" variant="secondary" class="px-1.5 py-0 text-[11px] font-medium">
            Recommended
          </Badge>
        </span>
        <span class="text-xs leading-relaxed text-muted-foreground">{{ opt.description }}</span>
      </button>
    </div>

    <div
      v-if="mode === 'allowlist'"
      data-quickstart-network-presets
      class="flex flex-col gap-2 rounded-xl border border-border bg-card/70 p-3"
    >
      <span class="text-xs font-medium text-muted-foreground">Allowed host presets</span>
      <div class="flex flex-wrap gap-2">
        <label
          v-for="preset in PRESET_OPTIONS"
          :key="preset.id"
          :for="`${uid}-preset-${preset.id}`"
          class="inline-flex min-h-9 cursor-pointer items-center gap-2 rounded-lg border border-border bg-background px-2.5 py-1.5 text-xs font-medium text-foreground pointer-coarse:min-h-11"
        >
          <Checkbox
            :id="`${uid}-preset-${preset.id}`"
            :data-quickstart-network-preset="preset.id"
            :disabled="disabled"
            :model-value="presets.includes(preset.id)"
            @update:model-value="(val) => togglePreset(preset.id, val)"
          />
          <span>{{ preset.label }}</span>
        </label>
      </div>
      <p
        v-if="presets.length === 0"
        data-quickstart-network-empty-warning
        class="text-xs leading-relaxed text-status-warning"
      >
        No presets selected. Workspace commands won't reach any external hosts until you add presets or domains in Admin → Sandbox.
      </p>
    </div>
  </section>
</template>
