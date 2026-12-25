<script setup lang="ts">
import { ArrowRight, Globe, Lock, Sparkles, Users } from '@lucide/vue'
import { computed, ref, shallowRef, useId, watch } from 'vue'
import type { OrgGroup } from '@/features/admin/groupsApi'
import type { AgentSummary } from '@/features/chat/types'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Label } from '@/shared/ui/label'
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from '@/shared/ui/select'
import { Textarea } from '@/shared/ui/textarea'
import { resolveAppIcon } from '../lib/appIcons'
import {
  APP_STARTER_TEMPLATES,
  type AppStarterTemplate,
  formatAppBuilderScopeHint,
} from '../lib/builderPrompt'
import type { AppScopeKind, AppStorageLimitsView } from '../types'

const props = withDefaults(defineProps<{
  agents: AgentSummary[]
  groups: OrgGroup[]
  limits?: AppStorageLimitsView
  busy?: boolean
  error?: string | null
  compact?: boolean
}>(), {
  limits: undefined,
  busy: false,
  error: null,
  compact: false,
})

const emit = defineEmits<{
  launch: [payload: { idea: string; agentId: string; scopeKind: AppScopeKind; groupIds: string[] }]
}>()

const ideaId = useId()
const agentIdField = useId()
const hintId = useId()
const scopeLabelId = useId()

const idea = ref('')
const selectedAgentId = ref('')
const scopeKind = ref<AppScopeKind>('Personal')
const selectedGroupIds = shallowRef<string[]>([])
const activeTemplateId = ref<string | null>(null)

watch(
  () => props.agents,
  (list) => {
    if (!selectedAgentId.value && list.length > 0) {
      selectedAgentId.value = list[0]!.id
    } else if (selectedAgentId.value && list.length > 0 && !list.some((a) => a.id === selectedAgentId.value)) {
      selectedAgentId.value = list[0]!.id
    }
  },
  { immediate: true },
)

const scopeOptions = [
  { value: 'Personal' as const, label: 'Just me', icon: Lock },
  { value: 'Group' as const, label: 'Group', icon: Users },
  { value: 'Org' as const, label: 'Everyone', icon: Globe },
]

const scopeHint = computed(() => formatAppBuilderScopeHint(props.limits))

const singleAgent = computed(() => (props.agents.length === 1 ? props.agents[0]! : null))

const canSubmit = computed(() => {
  if (props.busy) return false
  if (!idea.value.trim()) return false
  if (!selectedAgentId.value) return false
  if (scopeKind.value === 'Group' && selectedGroupIds.value.length === 0) return false
  return true
})

function applyTemplate(template: AppStarterTemplate) {
  activeTemplateId.value = template.id
  idea.value = template.prompt
}

function toggleGroup(groupId: string, checked: boolean | 'indeterminate') {
  const isChecked = checked === true
  const current = selectedGroupIds.value
  if (isChecked && !current.includes(groupId)) {
    selectedGroupIds.value = [...current, groupId]
  } else if (!isChecked && current.includes(groupId)) {
    selectedGroupIds.value = current.filter((id) => id !== groupId)
  }
}

function handleSubmit() {
  if (!canSubmit.value) return
  emit('launch', {
    idea: idea.value.trim(),
    agentId: selectedAgentId.value,
    scopeKind: scopeKind.value,
    groupIds: scopeKind.value === 'Group' ? [...selectedGroupIds.value] : [],
  })
}
</script>

<template>
  <section
    :class="compact
      ? 'flex flex-col gap-5'
      : 'mx-auto flex w-full max-w-3xl flex-col gap-6 rounded-2xl border border-border bg-card p-5 shadow-soft sm:p-8'"
    data-app-builder-hero
  >
    <div v-if="!compact" class="flex flex-col gap-2">
      <div class="flex items-center gap-2 text-primary">
        <Sparkles class="size-5 shrink-0" aria-hidden="true" />
        <span class="text-xs font-semibold tracking-wide uppercase">Meshstead Apps</span>
      </div>
      <h2 class="font-serif text-2xl font-semibold tracking-tight sm:text-3xl">
        Build a Meshstead App with an agent
      </h2>
      <p class="max-w-2xl text-sm text-muted-foreground">
        Describe a tool you want to keep around. Your agent builds an offline app with SQLite, file storage, and Shared Lists access, saved inside Meshstead so you can reopen or share it later.
      </p>
    </div>

    <div class="flex flex-col gap-2">
      <span class="text-xs font-semibold tracking-wide text-muted-foreground uppercase">Start from an idea</span>
      <div class="flex flex-wrap gap-2">
        <button
          v-for="template in APP_STARTER_TEMPLATES"
          :key="template.id"
          type="button"
          class="inline-flex min-h-9 items-center gap-2 rounded-full border px-3 py-1.5 text-sm transition-colors pointer-coarse:min-h-11"
          :class="activeTemplateId === template.id
            ? 'border-primary/50 bg-primary/10 font-medium text-primary'
            : 'border-border bg-background text-foreground hover:bg-muted'"
          :data-starter-chip="template.id"
          @click="applyTemplate(template)"
        >
          <component :is="resolveAppIcon(template.icon)" class="size-3.5 shrink-0" aria-hidden="true" />
          <span>{{ template.label }}</span>
        </button>
      </div>
    </div>

    <form class="flex flex-col gap-5" @submit.prevent="handleSubmit">
      <div class="flex flex-col gap-2">
        <Label :for="ideaId" class="text-sm font-medium">What should it do?</Label>
        <Textarea
          :id="ideaId"
          v-model="idea"
          rows="4"
          :aria-describedby="hintId"
          placeholder="Example: A weekly chore chart for the house with rotating owners and a completion streak."
          class="min-h-28 resize-y"
          data-builder-idea
        />
        <p :id="hintId" class="text-xs leading-relaxed text-muted-foreground" data-builder-scope-hint>
          {{ scopeHint }}
        </p>
      </div>

      <div class="grid gap-4 sm:grid-cols-2">
        <div class="flex flex-col gap-2">
          <Label :for="singleAgent ? undefined : agentIdField" class="text-sm font-medium">Build with</Label>
          <div v-if="singleAgent" class="flex min-h-10 items-center">
            <Badge variant="secondary" class="px-3 py-1.5 text-sm font-medium">{{ singleAgent.displayName }}</Badge>
          </div>
          <p v-else-if="agents.length === 0" class="text-sm text-muted-foreground">
            No agents are available yet. Ask an admin to configure one first.
          </p>
          <Select v-else v-model="selectedAgentId">
            <SelectTrigger :id="agentIdField" class="min-h-10 w-full pointer-coarse:min-h-11" data-builder-agent-select>
              <SelectValue placeholder="Choose an agent" />
            </SelectTrigger>
            <SelectContent>
              <SelectItem v-for="agent in agents" :key="agent.id" :value="agent.id">
                {{ agent.displayName }}
              </SelectItem>
            </SelectContent>
          </Select>
        </div>

        <div class="flex flex-col gap-2">
          <span :id="scopeLabelId" class="text-sm font-medium">Who can see it</span>
          <div
            role="radiogroup"
            :aria-labelledby="scopeLabelId"
            class="grid grid-cols-3 gap-1.5 rounded-xl border border-border bg-muted/50 p-1"
          >
            <button
              v-for="opt in scopeOptions"
              :key="opt.value"
              type="button"
              role="radio"
              :aria-checked="scopeKind === opt.value"
              class="inline-flex min-h-9 items-center justify-center gap-1.5 rounded-lg px-2 py-1.5 text-xs font-medium transition-colors pointer-coarse:min-h-11 sm:text-sm"
              :class="scopeKind === opt.value
                ? 'bg-card text-foreground shadow-soft'
                : 'text-muted-foreground hover:text-foreground'"
              :data-builder-scope="opt.value"
              @click="scopeKind = opt.value"
            >
              <component :is="opt.icon" class="size-3.5 shrink-0" aria-hidden="true" />
              <span class="truncate">{{ opt.label }}</span>
            </button>
          </div>
        </div>
      </div>

      <div v-if="scopeKind === 'Group'" class="flex flex-col gap-2 rounded-xl border border-border bg-muted/30 p-3">
        <span class="text-xs font-semibold tracking-wide text-muted-foreground uppercase">Select groups</span>
        <p v-if="groups.length === 0" class="text-sm text-muted-foreground">
          You are not in any groups yet. Pick "Just me" or "Everyone", or ask an admin to create a group.
        </p>
        <div v-else class="grid gap-2 sm:grid-cols-2">
          <label
            v-for="group in groups"
            :key="group.id"
            class="flex min-h-10 cursor-pointer items-center gap-2.5 rounded-lg border border-border bg-card px-3 py-2 text-sm transition-colors hover:bg-muted/60 pointer-coarse:min-h-11"
          >
            <Checkbox
              :model-value="selectedGroupIds.includes(group.id)"
              @update:model-value="(val) => toggleGroup(group.id, val)"
            />
            <span class="min-w-0 truncate font-medium">{{ group.name }}</span>
          </label>
        </div>
      </div>

      <p v-if="error" role="alert" class="rounded-lg border border-destructive/30 bg-destructive/10 px-3 py-2 text-sm text-destructive">
        {{ error }}
      </p>

      <div class="flex flex-wrap items-center justify-end gap-3">
        <Button
          type="submit"
          class="min-h-10 px-5 pointer-coarse:min-h-11"
          :disabled="!canSubmit"
          data-builder-submit
        >
          <span>{{ busy ? 'Opening chat…' : 'Open in chat' }}</span>
          <ArrowRight class="ml-1.5 size-4" aria-hidden="true" />
        </Button>
      </div>
    </form>
  </section>
</template>
