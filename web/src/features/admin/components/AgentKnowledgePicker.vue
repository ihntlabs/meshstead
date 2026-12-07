<script setup lang="ts">
import { useQuery } from '@tanstack/vue-query'
import { computed } from 'vue'
import { listCollections } from '@/features/knowledge/api'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { FieldDescription, FieldLegend, FieldSet } from '@/shared/ui/field'

const props = defineProps<{
  modelValue: string[]
}>()

const emit = defineEmits<{
  'update:modelValue': [value: string[]]
}>()

const collectionsQuery = useQuery({
  queryKey: keys.knowledge.collections(),
  queryFn: listCollections,
})
const collections = computed(() => collectionsQuery.data.value ?? [])

function toggleCollection(id: string) {
  const next = [...props.modelValue]
  const idx = next.indexOf(id)
  if (idx >= 0) next.splice(idx, 1)
  else next.push(id)
  emit('update:modelValue', next)
}
</script>

<template>
  <FieldSet data-agent-knowledge-picker>
    <FieldLegend>Knowledge collections</FieldLegend>
    <FieldDescription>
      Attached collections are automatically searchable and readable by this agent — no extra knowledge read tools need to be ticked below. Leave all unchecked to allow searching any readable collection (requires ticking read tools manually).
    </FieldDescription>

    <p v-if="collections.length === 0" class="text-sm text-muted-foreground">
      No knowledge collections exist yet. Create collections under Knowledge, Memory &amp; Skills.
    </p>
    <div v-else class="grid gap-1.5 rounded-xl border p-3 sm:grid-cols-2">
      <label
        v-for="col in collections"
        :key="col.id"
        class="flex cursor-pointer items-center gap-2.5 rounded-lg px-2 py-1.5 text-sm hover:bg-muted/60"
      >
        <input
          type="checkbox"
          class="check"
          :checked="modelValue.includes(col.id)"
          @change="toggleCollection(col.id)"
        />
        <span class="min-w-0 flex-1 truncate font-medium">{{ col.name }}</span>
        <span class="shrink-0 text-xs text-muted-foreground">{{ col.documentCount }} docs</span>
        <Badge variant="outline" class="shrink-0 text-[10px]">{{ col.scopeKind }}</Badge>
      </label>
    </div>
  </FieldSet>
</template>
