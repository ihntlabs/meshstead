<script setup lang="ts">
import { ChevronDownIcon, ChevronRightIcon, CopyIcon, PlusIcon, Trash2Icon } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef, watch } from 'vue'
import { toast } from 'vue-sonner'
import type { AgentSummary } from '@/features/chat/types'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Field, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import type {
  ExternalMemoryBankMapping,
  ExternalMemoryBanksView,
} from '../api'

const props = defineProps<{
  mappings: ExternalMemoryBankMapping[]
  computedBanks: ExternalMemoryBanksView['computedBanks']
  banksPending: boolean
  people: { id: string; displayName: string }[]
  rooms: { id: string; name: string }[]
  groups: { id: string; name: string }[]
  agents: AgentSummary[]
  orgId?: string
}>()

const emit = defineEmits<{
  add: [mapping: Omit<ExternalMemoryBankMapping, 'id'>]
  remove: [id: string]
  change: []
}>()

const newTargetKind = shallowRef<'private' | 'room' | 'org' | 'group'>('private')
const newTargetId = shallowRef('')
const newAgentId = shallowRef('__all__')
const newBankId = shallowRef('')
const newReadOnly = shallowRef(true)
const newExcludePrivateWrites = shallowRef(false)
const showComputedBanks = shallowRef(false)

const { copy, copied, text: copiedText } = useClipboard({ copiedDuring: 2000, legacy: true })

const availableTargets = computed(() => {
  if (newTargetKind.value === 'private')
    return props.people.map((p) => ({ id: p.id, name: p.displayName }))
  if (newTargetKind.value === 'room')
    return props.rooms.map((r) => ({ id: r.id, name: r.name }))
  if (newTargetKind.value === 'group')
    return props.groups.map((g) => ({ id: g.id, name: g.name }))
  const orgId = props.orgId ?? ''
  return orgId ? [{ id: orgId, name: 'Entire organization' }] : []
})

watch(
  [newTargetKind, availableTargets],
  ([, targets]) => {
    if (!targets.some((t) => t.id === newTargetId.value)) {
      newTargetId.value = targets[0]?.id ?? ''
    }
  },
  { immediate: true },
)

function targetName(mapping: ExternalMemoryBankMapping): string {
  if (mapping.targetKind === 'private') {
    return props.people.find((p) => p.id === mapping.targetId)?.displayName ?? mapping.targetId
  }
  if (mapping.targetKind === 'room') {
    return props.rooms.find((r) => r.id === mapping.targetId)?.name ?? mapping.targetId
  }
  if (mapping.targetKind === 'group') {
    return props.groups.find((g) => g.id === mapping.targetId)?.name ?? mapping.targetId
  }
  return 'Entire organization'
}

function targetKindLabel(kind: ExternalMemoryBankMapping['targetKind']): string {
  if (kind === 'private') return 'Private'
  if (kind === 'room') return 'Room'
  if (kind === 'group') return 'Group'
  return 'Org'
}

function agentName(agentId: string | null): string {
  if (!agentId) return 'All agents'
  return props.agents.find((a) => a.id === agentId)?.displayName ?? agentId
}

function addMapping() {
  const bankId = newBankId.value.trim()
  if (!newTargetId.value || !bankId) return
  emit('add', {
    targetKind: newTargetKind.value,
    targetId: newTargetId.value,
    agentId: newAgentId.value === '__all__' ? null : newAgentId.value,
    bankId,
    readOnly: newReadOnly.value,
    excludePrivateWrites: !newReadOnly.value && newExcludePrivateWrites.value,
  })
  newBankId.value = ''
  newReadOnly.value = true
  newExcludePrivateWrites.value = false
}

async function copyBankId(bankId: string) {
  try {
    await copy(bankId)
    toast.success('Bank ID copied.')
  } catch {
    toast.error('Could not copy bank ID.')
  }
}
</script>

<template>
  <div class="space-y-4 rounded-lg border bg-card p-4">
    <div>
      <h3 class="text-sm font-medium">Bank mappings</h3>
      <p class="text-xs text-muted-foreground">
        Map a person or shared room to an existing external bank as a read-only legacy source or a primary bank override.
      </p>
    </div>

    <div v-if="mappings.length > 0" class="overflow-x-auto">
      <table class="w-full text-sm">
        <thead>
          <tr class="border-b text-left text-xs text-muted-foreground">
            <th class="pb-2 pr-3 font-medium">Scope</th>
            <th class="pb-2 pr-3 font-medium">Target</th>
            <th class="pb-2 pr-3 font-medium">Agent</th>
            <th class="pb-2 pr-3 font-medium">Bank ID</th>
            <th class="pb-2 pr-3 font-medium">Mode</th>
            <th class="pb-2 text-right font-medium">Action</th>
          </tr>
        </thead>
        <tbody>
          <tr v-for="m in mappings" :key="m.id" class="border-b last:border-b-0">
            <td class="py-2 pr-3">{{ targetKindLabel(m.targetKind) }}</td>
            <td class="py-2 pr-3">{{ targetName(m) }}</td>
            <td class="py-2 pr-3">{{ agentName(m.agentId) }}</td>
            <td class="py-2 pr-3 font-mono text-xs">{{ m.bankId }}</td>
            <td class="py-2 pr-3">
              <div class="flex flex-wrap items-center gap-1">
                <Badge :variant="m.readOnly ? 'secondary' : 'default'">
                  {{ m.readOnly ? 'Read-only' : 'Primary' }}
                </Badge>
                <Badge v-if="!m.readOnly && m.excludePrivateWrites" variant="outline">
                  No private writes
                </Badge>
              </div>
            </td>
            <td class="py-2 text-right">
              <Button
                type="button"
                variant="ghost"
                size="sm"
                class="pointer-coarse:min-h-11 pointer-coarse:min-w-11 text-destructive hover:bg-destructive/10"
                aria-label="Remove bank mapping"
                @click="emit('remove', m.id)"
              >
                <Trash2Icon class="size-4" />
              </Button>
            </td>
          </tr>
        </tbody>
      </table>
    </div>
    <p v-else class="text-xs text-muted-foreground">No custom bank mappings configured.</p>

    <div class="space-y-3 border-t pt-3">
      <p class="text-xs font-medium text-muted-foreground">Add bank mapping</p>
      <div class="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
        <Field>
          <FieldLabel for="ext-mapping-scope">Scope</FieldLabel>
          <Select v-model="newTargetKind" @update:model-value="emit('change')">
            <SelectTrigger id="ext-mapping-scope" class="w-full">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectGroup>
                <SelectItem value="private">Private person</SelectItem>
                <SelectItem value="room">Shared room</SelectItem>
                <SelectItem value="group">Group</SelectItem>
                <SelectItem value="org">Organization-wide</SelectItem>
              </SelectGroup>
            </SelectContent>
          </Select>
        </Field>

        <Field>
          <FieldLabel for="ext-mapping-target">{{ newTargetKind === 'private' ? 'Person' : newTargetKind === 'room' ? 'Room' : newTargetKind === 'group' ? 'Group' : 'Organization' }}</FieldLabel>
          <Select v-model="newTargetId" :disabled="availableTargets.length === 0" @update:model-value="emit('change')">
            <SelectTrigger id="ext-mapping-target" class="w-full">
              <SelectValue :placeholder="availableTargets.length === 0 ? 'None available' : 'Select target'" />
            </SelectTrigger>
            <SelectContent>
              <SelectGroup>
                <SelectItem v-for="t in availableTargets" :key="t.id" :value="t.id">
                  {{ t.name }}
                </SelectItem>
              </SelectGroup>
            </SelectContent>
          </Select>
        </Field>

        <Field>
          <FieldLabel for="ext-mapping-agent">Agent</FieldLabel>
          <Select v-model="newAgentId" @update:model-value="emit('change')">
            <SelectTrigger id="ext-mapping-agent" class="w-full">
              <SelectValue />
            </SelectTrigger>
            <SelectContent>
              <SelectGroup>
                <SelectItem value="__all__">All agents</SelectItem>
                <SelectItem v-for="a in agents" :key="a.id" :value="a.id">
                  {{ a.displayName }}
                </SelectItem>
              </SelectGroup>
            </SelectContent>
          </Select>
        </Field>

        <Field>
          <FieldLabel for="ext-mapping-bank-id">Bank ID</FieldLabel>
          <Input
            id="ext-mapping-bank-id"
            v-model="newBankId"
            type="text"
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            placeholder="legacy-bank-id"
            @input="emit('change')"
          />
        </Field>
      </div>

      <div class="flex flex-wrap items-center justify-between gap-3">
        <div class="flex flex-wrap items-center gap-4">
          <label class="flex cursor-pointer items-center gap-2 text-sm">
            <Checkbox
              id="ext-mapping-readonly"
              :model-value="newReadOnly"
              @update:model-value="(v) => { newReadOnly = v === true }"
            />
            <span>Read-only legacy bank</span>
          </label>
          <label v-if="!newReadOnly" class="flex cursor-pointer items-center gap-2 text-sm">
            <Checkbox
              id="ext-mapping-exclude-private"
              :model-value="newExcludePrivateWrites"
              @update:model-value="(v) => { newExcludePrivateWrites = v === true }"
            />
            <span>Exclude private chat writes</span>
          </label>
        </div>

        <Button
          type="button"
          variant="outline"
          size="sm"
          class="pointer-coarse:min-h-11"
          :disabled="!newTargetId || !newBankId.trim()"
          @click="addMapping"
        >
          <PlusIcon class="mr-1.5 size-4" />
          Add mapping
        </Button>
      </div>
    </div>
  </div>

  <div class="space-y-3 rounded-lg border bg-card p-4">
    <button
      type="button"
      class="flex min-h-9 w-full items-center justify-between text-left text-sm font-medium pointer-coarse:min-h-11"
      :aria-expanded="showComputedBanks"
      @click="showComputedBanks = !showComputedBanks"
    >
      <span>Computed bank IDs</span>
      <ChevronDownIcon v-if="showComputedBanks" class="size-4 text-muted-foreground" />
      <ChevronRightIcon v-else class="size-4 text-muted-foreground" />
    </button>

    <div v-if="showComputedBanks" class="space-y-2 border-t pt-3">
      <p v-if="banksPending" class="text-xs text-muted-foreground">Loading computed bank IDs…</p>
      <p v-else-if="computedBanks.length === 0" class="text-xs text-muted-foreground">No people or shared rooms found.</p>
      <div
        v-for="b in computedBanks"
        :key="b.bankId"
        class="flex items-center justify-between gap-2 rounded-md bg-muted/40 px-3 py-2 text-xs"
      >
        <div class="min-w-0 space-y-0.5">
          <div class="font-medium">
            {{ b.targetKind === 'private' ? 'Private' : b.targetKind === 'agent' ? 'Agent' : 'Room' }}: {{ b.targetName }}
            <span v-if="b.agentName && b.targetKind !== 'agent'" class="text-muted-foreground"> · {{ b.agentName }}</span>
          </div>
          <div class="truncate font-mono text-muted-foreground">{{ b.bankId }}</div>
        </div>
        <Button
          type="button"
          variant="ghost"
          size="sm"
          class="pointer-coarse:min-h-11"
          :aria-label="`Copy bank ID ${b.bankId}`"
          @click="copyBankId(b.bankId)"
        >
          <CopyIcon class="mr-1 size-3.5" />
          {{ copied && copiedText === b.bankId ? 'Copied' : 'Copy' }}
        </Button>
      </div>
    </div>
  </div>
</template>
