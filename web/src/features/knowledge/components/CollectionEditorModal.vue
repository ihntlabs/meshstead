<script setup lang="ts">
import { useQuery } from '@tanstack/vue-query'
import { computed, ref, useId, watch } from 'vue'
import { listGroups } from '@/features/admin/groupsApi'
import { useSession } from '@/features/auth/store'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Field, FieldDescription, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { RadioGroup, RadioGroupItem } from '@/shared/ui/radio-group'
import { Textarea } from '@/shared/ui/textarea'
import type { CreateKnowledgeCollectionInput, KnowledgeCollectionView, KnowledgeScopeKind, UpdateKnowledgeCollectionInput } from '../types'

const props = defineProps<{
  open: boolean
  collection: KnowledgeCollectionView | null
  saving?: boolean
  error?: string | null
}>()

const emit = defineEmits<{
  'update:open': [value: boolean]
  save: [payload: { id?: string; data: CreateKnowledgeCollectionInput | UpdateKnowledgeCollectionInput }]
}>()

const uid = useId()
const session = useSession()
const isAdmin = computed(() => session.me?.role === 'Admin')
const groupsQuery = useQuery({ queryKey: keys.groups.all(), queryFn: listGroups })
const groups = computed(() => groupsQuery.data.value ?? [])

const name = ref('')
const slug = ref('')
const description = ref('')
const scopeKind = ref<KnowledgeScopeKind>('Personal')
const groupIds = ref<string[]>([])

watch(
  () => [props.open, props.collection] as const,
  ([open, col]) => {
    if (!open) return
    if (col) {
      name.value = col.name
      slug.value = col.slug
      description.value = col.description
      scopeKind.value = col.scopeKind
      groupIds.value = [...col.groupIds]
    } else {
      name.value = ''
      slug.value = ''
      description.value = ''
      scopeKind.value = isAdmin.value ? 'Org' : 'Personal'
      groupIds.value = []
    }
  },
  { immediate: true },
)

function toggleGroup(id: string) {
  const next = [...groupIds.value]
  const idx = next.indexOf(id)
  if (idx >= 0) next.splice(idx, 1)
  else next.push(id)
  groupIds.value = next
}

function submit() {
  const data: CreateKnowledgeCollectionInput = {
    name: name.value.trim(),
    slug: slug.value.trim() || undefined,
    description: description.value.trim(),
    scopeKind: scopeKind.value,
    groupIds: scopeKind.value === 'Group' ? groupIds.value : [],
  }
  emit('save', { id: props.collection?.id, data })
}
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent class="max-h-[90dvh] overflow-y-auto sm:max-w-lg">
      <DialogHeader>
        <DialogTitle>{{ collection ? 'Edit collection' : 'New knowledge collection' }}</DialogTitle>
        <DialogDescription>
          Organize reference documents, notes, handbooks, and PDFs into a collection your agents can search.
        </DialogDescription>
      </DialogHeader>

      <form class="grid gap-4 py-2" @submit.prevent="submit">
        <Field>
          <FieldLabel for="kc-name">Name</FieldLabel>
          <Input id="kc-name" v-model="name" required maxlength="100" placeholder="Engineering Runbooks" />
        </Field>

        <Field>
          <FieldLabel for="kc-desc">Description</FieldLabel>
          <Textarea id="kc-desc" v-model="description" rows="2" maxlength="500" placeholder="Optional summary of what lives here" />
        </Field>

        <Field>
          <FieldLabel>Who can see it</FieldLabel>
          <RadioGroup v-model="scopeKind" aria-label="Who can see it" class="grid gap-2 sm:grid-cols-3">
            <label
              v-if="isAdmin"
              :for="`${uid}-scope-org`"
              class="flex cursor-pointer items-center gap-2 rounded-lg border px-3 py-2 text-sm font-medium hover:bg-muted/60"
            >
              <RadioGroupItem :id="`${uid}-scope-org`" value="Org" />
              <span>Everyone in org</span>
            </label>
            <label
              :for="`${uid}-scope-group`"
              class="flex cursor-pointer items-center gap-2 rounded-lg border px-3 py-2 text-sm font-medium hover:bg-muted/60"
            >
              <RadioGroupItem :id="`${uid}-scope-group`" value="Group" />
              <span>Specific groups</span>
            </label>
            <label
              :for="`${uid}-scope-personal`"
              class="flex cursor-pointer items-center gap-2 rounded-lg border px-3 py-2 text-sm font-medium hover:bg-muted/60"
            >
              <RadioGroupItem :id="`${uid}-scope-personal`" value="Personal" />
              <span>Just me</span>
            </label>
          </RadioGroup>
        </Field>

        <details :open="!!collection" class="rounded-lg border px-3 py-2 text-sm">
          <summary class="cursor-pointer font-medium text-muted-foreground hover:text-foreground">
            Advanced options
          </summary>
          <div class="mt-3 grid gap-2">
            <Field>
              <FieldLabel for="kc-slug">Slug</FieldLabel>
              <Input
                id="kc-slug"
                v-model="slug"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                maxlength="64"
                placeholder="engineering-runbooks (auto-generated if blank)"
              />
              <FieldDescription>Lowercase letters, numbers, and hyphens (2–64 chars).</FieldDescription>
            </Field>
          </div>
        </details>

        <Field v-if="scopeKind === 'Group'">
          <FieldLabel>Groups</FieldLabel>
          <p v-if="groups.length === 0" class="text-sm text-muted-foreground">No groups available.</p>
          <div v-else class="grid gap-1.5 rounded-lg border p-2.5 sm:grid-cols-2">
            <label
              v-for="g in groups"
              :key="g.id"
              :for="`${uid}-group-${g.id}`"
              class="flex cursor-pointer items-center gap-2 rounded px-2 py-1 text-sm hover:bg-muted/60"
            >
              <Checkbox
                :id="`${uid}-group-${g.id}`"
                :model-value="groupIds.includes(g.id)"
                @update:model-value="() => toggleGroup(g.id)"
              />
              <span class="truncate">{{ g.name }}</span>
            </label>
          </div>
        </Field>

        <p v-if="error" class="text-sm text-destructive">{{ error }}</p>

        <DialogFooter>
          <Button type="button" variant="outline" @click="emit('update:open', false)">Cancel</Button>
          <Button type="submit" :disabled="saving || !name.trim()">
            {{ saving ? 'Saving…' : collection ? 'Save changes' : 'Create collection' }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
