<script setup lang="ts">
import { ChevronRight } from '@lucide/vue'
import { computed, reactive, useId } from 'vue'
import { cn } from '@/shared/lib/utils'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import type { ToolInfo } from '../api'

/**
 * The tools an agent may use, in closed groups with how many are on, each with a switch for the whole group. A group the page has no place
 * for (a plugin's own) comes after the known ones, and "Other" last. The boxes stay in the page while their group is closed.
 */
const props = defineProps<{ tools: ToolInfo[] }>()
const on = defineModel<string[]>({ required: true })

const order = ['Workspace', 'Device', 'Web', 'Media', 'Memory', 'Skills', 'Jobs', 'Lists', 'Apps', 'Basics']
const rank = (group: string) => (group === 'Other' ? order.length + 1 : order.includes(group) ? order.indexOf(group) : order.length)

const groups = computed(() => {
  const byName = new Map<string, ToolInfo[]>()
  for (const tool of props.tools) byName.set(tool.group ?? 'Other', [...(byName.get(tool.group ?? 'Other') ?? []), tool])
  return [...byName]
    .map(([name, tools]) => ({ name, tools, count: tools.filter((t) => on.value.includes(t.name)).length }))
    .sort((a, b) => rank(a.name) - rank(b.name) || a.name.localeCompare(b.name))
})

const id = useId()
const open = reactive(new Set<string>())
const toggleOpen = (group: string) => (open.has(group) ? open.delete(group) : open.add(group))

function toggle(name: string) {
  on.value = on.value.includes(name) ? on.value.filter((n) => n !== name) : [...on.value, name]
}
function setGroup(group: { tools: ToolInfo[]; count: number }) {
  const names = group.tools.map((t) => t.name)
  on.value = group.count === names.length ? on.value.filter((n) => !names.includes(n)) : [...new Set([...on.value, ...names])]
}
</script>

<template>
  <div class="flex flex-col divide-y overflow-hidden rounded-xl border bg-card">
    <div v-for="(group, i) in groups" :key="group.name" :data-tool-group="group.name">
      <div class="flex items-center gap-2 pr-3">
        <button
          type="button"
          data-group-open
          class="flex min-h-12 flex-1 items-center gap-2 px-3.5 py-2.5 text-left transition-colors hover:bg-muted/60 focus-visible:bg-muted/60"
          :aria-expanded="open.has(group.name)"
          :aria-controls="`${id}-${i}`"
          @click="toggleOpen(group.name)"
        >
          <ChevronRight :class="cn('size-4 shrink-0 text-muted-foreground transition-transform', open.has(group.name) && 'rotate-90')" aria-hidden="true" />
          <span class="font-semibold">{{ group.name }}</span>
          <span data-group-count class="text-sm text-muted-foreground">{{ group.count }} of {{ group.tools.length }} on</span>
        </button>
        <Button type="button" size="sm" variant="outline" data-group-switch :aria-label="`Turn ${group.count === group.tools.length ? 'off' : 'on'} all ${group.name} tools`" @click="setGroup(group)">
          {{ group.count === group.tools.length ? 'Turn off' : 'Turn on' }}
        </Button>
      </div>
      <div v-show="open.has(group.name)" :id="`${id}-${i}`" class="flex flex-col divide-y border-t">
        <label
          v-for="tool in group.tools"
          :key="tool.name"
          class="flex min-h-12 cursor-pointer items-start gap-3.5 px-3.5 py-3 transition-colors hover:bg-muted/60 has-[[data-state=checked]]:bg-primary/[0.06] has-[:focus-visible]:bg-muted/60"
        >
          <Checkbox
            :id="`agent-tool-${tool.name}`"
            class="mt-0.5"
            :model-value="on.includes(tool.name)"
            @update:model-value="() => toggle(tool.name)"
          />
          <span class="flex min-w-0 flex-1 flex-col gap-1">
            <span class="flex flex-wrap items-center gap-2">
              <span class="font-mono text-[0.9375rem] font-semibold break-all">{{ tool.name }}</span>
              <Badge v-if="tool.effect === 'Destructive'" variant="outline" class="border-notice-border bg-notice text-notice-foreground">requires approval</Badge>
            </span>
            <span class="text-sm leading-snug text-muted-foreground">{{ tool.description }}</span>
            <span v-if="tool.note" data-tool-note class="text-sm leading-snug font-medium text-notice-foreground">{{ tool.note }}</span>
          </span>
        </label>
      </div>
    </div>
  </div>
</template>
