<script setup lang="ts">
import { nextTick, useTemplateRef } from 'vue'
import type { ToolInfo } from '../api'
import { Button } from '@/shared/ui/button'
import { FieldDescription, FieldLegend, FieldSet } from '@/shared/ui/field'
import { Skeleton } from '@/shared/ui/skeleton'
import ToolGroups from './ToolGroups.vue'

const props = defineProps<{
  tools: ToolInfo[]
  uninstalled: string[]
  loading: boolean
  disabled: boolean
  allToolsOn: boolean
}>()

const emit = defineEmits<{
  addSuggested: [names: string[]]
}>()

const selected = defineModel<string[]>({ required: true })
const allToolsButtons = useTemplateRef<HTMLElement>('allToolsButtons')

async function focusAllToolsButton(selector: string) {
  await nextTick()
  allToolsButtons.value?.querySelector<HTMLButtonElement>(selector)?.focus()
}

function turnOnAllTools() {
  emit('addSuggested', props.tools.map((t) => t.name))
  void focusAllToolsButton('[data-tools-off-all]')
}

function turnOffAllTools() {
  selected.value = selected.value.filter((name) => !props.tools.some((t) => t.name === name))
  void focusAllToolsButton('[data-tools-on-all]')
}
</script>

<template>
  <FieldSet :disabled="disabled" :class="disabled && 'opacity-60'">
    <FieldLegend variant="label">Tools</FieldLegend>
    <FieldDescription>Enabled tools for this agent. Tools marked “requires approval” prompt before each run.</FieldDescription>
    <div ref="allToolsButtons" class="flex flex-wrap gap-2" role="group" aria-label="All tools">
      <Button type="button" size="sm" variant="outline" data-tools-on-all class="pointer-coarse:min-h-11" :disabled="disabled || loading || !tools.length || allToolsOn" @click="turnOnAllTools">Turn on all</Button>
      <Button type="button" size="sm" variant="outline" data-tools-off-all class="pointer-coarse:min-h-11" :disabled="disabled || loading || !tools.some((t) => selected.includes(t.name))" @click="turnOffAllTools">Turn off all</Button>
    </div>
    <div v-if="loading" class="flex flex-col gap-2" aria-busy="true" aria-label="Loading tools">
      <Skeleton v-for="n in 3" :key="n" class="h-16 rounded-xl" />
    </div>
    <p v-else-if="!tools.length" class="text-muted-foreground">No tools are installed.</p>
    <ToolGroups v-else v-model="selected" :tools="tools" />
    <p v-for="name in uninstalled" :key="name" data-uninstalled class="flex items-center justify-between gap-3 text-sm">
      <span class="min-w-0 break-words">No longer installed: <span class="font-mono">{{ name }}</span></span>
      <Button type="button" size="sm" variant="outline" class="pointer-coarse:min-h-11" :aria-label="`Remove ${name}`" @click="selected = selected.filter((n) => n !== name)">Remove</Button>
    </p>
  </FieldSet>
</template>
