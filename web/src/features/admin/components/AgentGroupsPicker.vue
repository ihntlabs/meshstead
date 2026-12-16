<script setup lang="ts">
import { useQuery } from '@tanstack/vue-query'
import { computed, shallowRef, useId, watch } from 'vue'
import { keys } from '@/shared/query/keys'
import { Checkbox } from '@/shared/ui/checkbox'
import { FieldDescription, FieldLabel, FieldLegend, FieldSet } from '@/shared/ui/field'
import { RadioGroup, RadioGroupItem } from '@/shared/ui/radio-group'
import { listGroups } from '../groupsApi'

const modelValue = defineModel<string[]>({ required: true })
const scopeName = useId()

const groupsQuery = useQuery({ queryKey: keys.groups.all(), queryFn: listGroups })
const groups = computed(() => groupsQuery.data.value ?? [])

const scope = shallowRef<'all' | 'groups'>(modelValue.value.length > 0 ? 'groups' : 'all')

watch(
  modelValue,
  (next) => {
    if (next.length > 0) scope.value = 'groups'
  },
)

function chooseScope(nextScope: 'all' | 'groups') {
  scope.value = nextScope
  if (nextScope === 'all' && modelValue.value.length > 0) {
    modelValue.value = []
  }
}

function toggleGroup(groupId: string) {
  const next = [...modelValue.value]
  const idx = next.indexOf(groupId)
  if (idx >= 0) next.splice(idx, 1)
  else next.push(groupId)
  modelValue.value = next
}
</script>

<template>
  <FieldSet data-agent-groups-picker>
    <FieldLegend>Access scope</FieldLegend>
    <FieldDescription>Choose whether everyone in the organization can talk to this agent, or restrict it to specific groups.</FieldDescription>
    <RadioGroup
      :model-value="scope"
      :name="scopeName"
      class="grid gap-2 sm:grid-cols-2"
      @update:model-value="(v) => chooseScope(String(v) as 'all' | 'groups')"
    >
      <label class="flex min-h-12 cursor-pointer items-center gap-3 rounded-xl border bg-card px-3.5 py-2.5 font-semibold transition-colors hover:bg-muted/60 has-[[data-state=checked]]:border-primary/40 has-[[data-state=checked]]:bg-primary/[0.06]">
        <RadioGroupItem value="all" />
        <span>Everyone in org</span>
      </label>
      <label class="flex min-h-12 cursor-pointer items-center gap-3 rounded-xl border bg-card px-3.5 py-2.5 font-semibold transition-colors hover:bg-muted/60 has-[[data-state=checked]]:border-primary/40 has-[[data-state=checked]]:bg-primary/[0.06]">
        <RadioGroupItem value="groups" />
        <span>Specific groups</span>
      </label>
    </RadioGroup>

    <div v-if="scope === 'groups'" class="mt-2 grid gap-2">
      <FieldLabel>Allowed groups</FieldLabel>
      <p v-if="groups.length === 0" class="text-sm text-muted-foreground">
        No groups exist yet. Create groups under Members &amp; Rooms → Groups.
      </p>
      <div v-else class="grid gap-1.5 rounded-xl border p-3 sm:grid-cols-2">
        <label
          v-for="g in groups"
          :key="g.id"
          class="flex cursor-pointer items-center gap-2.5 rounded-lg px-2 py-1.5 text-sm hover:bg-muted/60"
        >
          <Checkbox
            :model-value="modelValue.includes(g.id)"
            @update:model-value="() => toggleGroup(g.id)"
          />
          <span class="min-w-0 flex-1 truncate font-medium">{{ g.name }}</span>
        </label>
      </div>
    </div>
  </FieldSet>
</template>
