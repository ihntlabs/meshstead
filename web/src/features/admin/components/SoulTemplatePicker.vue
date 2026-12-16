<script setup lang="ts">
import { BookOpen, ChevronDown, ChevronUp } from '@lucide/vue'
import { useQuery } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Skeleton } from '@/shared/ui/skeleton'
import { listSoulTemplates, type SoulTemplate } from '../api'

// The persona text and the ticked tools as the page has them now. Choosing a soul is the page's to apply, and so is ticking tools.
const props = defineProps<{ soul: string; tools: string[] }>()
// `update:role` suggests the template's summary as the agent's role; the page keeps a role already written.
const emit = defineEmits<{ 'update:soul': [soul: string]; 'update:role': [summary: string]; turnOn: [tools: string[]] }>()

const templatesQuery = useQuery({ queryKey: keys.soulTemplates.all(), queryFn: listSoulTemplates })
const templates = computed(() => templatesQuery.data.value ?? [])

const open = ref(false)
/** The template awaiting the replace confirmation, or null. */
const pending = ref<SoulTemplate | null>(null)
/** The last template whose soul the page has. Cancelled or superseded choices leave it null. */
const applied = ref<SoulTemplate | null>(null)

function choose(template: SoulTemplate) {
  // A persona already written needs a moment to confirm; a blank one is just replaced.
  if (props.soul.trim() !== '') pending.value = template
  else apply(template)
}

function apply(template: SoulTemplate) {
  applied.value = template
  open.value = false
  emit('update:soul', template.soul)
  emit('update:role', template.summary)
}

function replace() {
  if (pending.value) apply(pending.value)
  pending.value = null
}

/** The applied template's suggested tools the agent doesn't have ticked yet, in the template's order. */
const missing = computed(() => (applied.value ? applied.value.suggestedTools.filter((name) => !props.tools.includes(name)) : []))
</script>

<template>
  <div class="space-y-2" data-soul-template-picker>
    <div class="flex flex-wrap items-center justify-between gap-2">
      <Button
        type="button"
        variant="outline"
        size="sm"
        data-browse-soul-templates
        class="pointer-coarse:min-h-11"
        :aria-expanded="open"
        @click="open = !open"
      >
        <BookOpen class="mr-1.5 size-4" aria-hidden="true" />
        Browse persona templates
        <ChevronUp v-if="open" class="ml-1.5 size-4" aria-hidden="true" />
        <ChevronDown v-else class="ml-1.5 size-4" aria-hidden="true" />
      </Button>
    </div>

    <div v-if="open" data-soul-templates-panel class="space-y-2">
      <div v-if="templatesQuery.isPending.value" class="flex flex-col gap-2" aria-busy="true" aria-label="Loading persona templates">
        <Skeleton v-for="n in 2" :key="n" class="h-16 rounded-xl" />
      </div>
      <p v-else-if="!templates.length" class="text-sm text-muted-foreground">No persona templates installed.</p>
      <div v-else class="flex flex-col divide-y overflow-hidden rounded-xl border bg-card" role="group" aria-label="Persona templates">
        <div v-for="t in templates" :key="t.id" class="flex items-start justify-between gap-3.5 px-3.5 py-3">
          <div class="min-w-0 flex-1">
            <p class="font-semibold">{{ t.title }}</p>
            <p class="text-sm leading-snug text-muted-foreground">{{ t.summary }}</p>
          </div>
          <Button type="button" variant="outline" size="sm" data-use-soul class="shrink-0 pointer-coarse:min-h-11" @click="choose(t)">
            Use template
          </Button>
        </div>
      </div>
    </div>

    <p v-if="applied && applied.suggestedTools.length" class="flex flex-wrap items-center gap-2 text-sm">
      Recommended tools: {{ applied.suggestedTools.join(', ') }}
      <Button v-if="missing.length" type="button" size="sm" variant="outline" data-turn-on class="pointer-coarse:min-h-11" @click="emit('turnOn', missing)">
        Enable recommended
      </Button>
    </p>

    <Dialog :open="pending !== null" @update:open="(isOpen) => (pending = isOpen ? pending : null)">
      <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-md">
        <DialogHeader>
          <DialogTitle>Replace current persona?</DialogTitle>
          <DialogDescription>{{ pending?.title }} will replace the current persona text. Enabled tools are not changed.</DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button type="button" variant="outline" data-cancel @click="pending = null">Cancel</Button>
          <Button type="button" data-replace @click="replace">Replace</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </div>
</template>
