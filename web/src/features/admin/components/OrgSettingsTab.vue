<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, shallowRef, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { nouns } from '@/shared/nouns'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Field, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import {
  getAdminOrg,
  listProviderModels,
  listProviders,
  renameAdminOrg,
  setAdminSkillReviewModel,
  type SkillReviewModel,
} from '../api'
import AuditRetentionCard from './AuditRetentionCard.vue'
import ToolOutputRetentionCard from './ToolOutputRetentionCard.vue'
import WorkspaceGovernanceCard from './WorkspaceGovernanceCard.vue'

const queryClient = useQueryClient()
const session = useSession()

const query = useQuery({ queryKey: keys.adminOrg.detail(), queryFn: getAdminOrg })
const providersQuery = useQuery({ queryKey: keys.providers.names(), queryFn: listProviders })

const name = shallowRef('')
const saveError = shallowRef<string | null>(null)
const reviewModelError = shallowRef<string | null>(null)
const hydrated = shallowRef(false)
const reviewProvider = shallowRef('')
const reviewModel = shallowRef('')

const reviewProviderId = useId()
const reviewModelId = useId()

const modelsQuery = useQuery({
  queryKey: computed(() => ['admin', 'provider-models', reviewProvider.value] as const),
  queryFn: () => listProviderModels(reviewProvider.value),
  enabled: computed(() => reviewProvider.value !== ''),
})

const availableModels = computed(() => modelsQuery.data.value?.models ?? [])

watch(
  () => query.data.value,
  (v) => {
    if (!v || hydrated.value) return
    hydrated.value = true
    name.value = v.name
    reviewProvider.value = v.skillReviewModel?.provider ?? ''
    reviewModel.value = v.skillReviewModel?.model ?? ''
  },
  { immediate: true },
)

const renameMutation = useMutation({
  mutationFn: (nextName: string) => renameAdminOrg(nextName),
  onMutate: () => {
    saveError.value = null
  },
  onSuccess: (updated) => {
    name.value = updated.name
    if (session.me) {
      session.me = { ...session.me, orgName: updated.name }
    }
    toast.success(`Saved ${nouns.org} name.`)
    void queryClient.invalidateQueries({ queryKey: keys.adminOrg.root() })
  },
  onError: (e) => {
    const message = e instanceof ApiError ? e.message : `Could not rename ${nouns.org}.`
    saveError.value = message
    toast.error(message)
  },
})

const reviewModelMutation = useMutation({
  mutationFn: (choice: SkillReviewModel | null) => setAdminSkillReviewModel(choice),
  onMutate: () => {
    reviewModelError.value = null
  },
  onSuccess: (updated) => {
    reviewProvider.value = updated.skillReviewModel?.provider ?? ''
    reviewModel.value = updated.skillReviewModel?.model ?? ''
    toast.success(
      updated.skillReviewModel
        ? `Skill review model set to ${updated.skillReviewModel.provider} · ${updated.skillReviewModel.model}.`
        : 'Skill review model reset to each agent’s own model.',
    )
    void queryClient.invalidateQueries({ queryKey: keys.adminOrg.root() })
  },
  onError: (e) => {
    const message = e instanceof ApiError ? e.message : 'Could not update skill review model.'
    reviewModelError.value = message
    toast.error(message)
  },
})

const DEFAULT_PROVIDER = '__default__'

const canSaveReviewModel = computed(() => {
  if (reviewModelMutation.isPending.value) return false
  if (!reviewProvider.value) return true
  return reviewModel.value.trim().length > 0
})

const reviewProviderSelect = computed({
  get: () => reviewProvider.value || DEFAULT_PROVIDER,
  set: (value: string) => {
    const next = value === DEFAULT_PROVIDER ? '' : value
    reviewProvider.value = next
    reviewModel.value = ''
  },
})

function submitReviewModel() {
  const provider = reviewProvider.value.trim()
  const model = reviewModel.value.trim()
  reviewModelMutation.mutate(provider ? { provider, model } : null)
}

const loadError = computed(() =>
  query.error.value ? (query.error.value instanceof ApiError ? query.error.value.message : `Could not load ${nouns.org} settings.`) : null,
)

const canSave = computed(() => {
  const trimmed = name.value.trim()
  return trimmed.length > 0 && !renameMutation.isPending.value
})

function submit() {
  const trimmed = name.value.trim()
  if (!trimmed) return
  renameMutation.mutate(trimmed)
}
</script>

<template>
  <div class="flex flex-col gap-6">
    <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ loadError }}
    </p>

    <Card>
      <CardHeader>
        <CardTitle>Organization settings</CardTitle>
        <CardDescription>Update the display name for your {{ nouns.org }}.</CardDescription>
      </CardHeader>
      <CardContent>
        <div v-if="query.isPending.value" class="flex flex-col gap-3" aria-busy="true" aria-label="Loading organization settings">
          <Skeleton class="h-10 w-full rounded-xl" />
          <Skeleton class="h-10 w-32 rounded-xl" />
        </div>
        <form v-else @submit.prevent="submit">
          <FieldGroup>
            <p v-if="saveError" data-save-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
              {{ saveError }}
            </p>
            <Field>
              <FieldLabel for="org-name">Organization name</FieldLabel>
              <Input id="org-name" v-model="name" maxlength="100" required />
            </Field>
            <Button type="submit" size="lg" class="self-start pointer-coarse:min-h-11" :disabled="!canSave">
              {{ renameMutation.isPending.value ? 'Saving…' : 'Save name' }}
            </Button>
          </FieldGroup>
        </form>
      </CardContent>
    </Card>

    <WorkspaceGovernanceCard :org="query.data.value" :loading="query.isPending.value" />

    <ToolOutputRetentionCard :org="query.data.value" :loading="query.isPending.value" />

    <AuditRetentionCard :org="query.data.value" :loading="query.isPending.value" />

    <Card data-skill-review-model-card>
      <CardHeader>
        <CardTitle>Skill review model</CardTitle>
        <CardDescription>
          Optionally pick a stronger model for background quiet-thread skill reviews while keeping daily chats on each agent’s own model.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <div v-if="query.isPending.value" class="flex flex-col gap-3" aria-busy="true" aria-label="Loading skill review model setting">
          <Skeleton class="h-10 w-full rounded-xl" />
        </div>
        <form v-else @submit.prevent="submitReviewModel">
          <FieldGroup>
            <p v-if="reviewModelError" data-skill-review-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
              {{ reviewModelError }}
            </p>
            <Field>
              <FieldLabel :for="reviewProviderId">Provider</FieldLabel>
              <Select v-model="reviewProviderSelect">
                <SelectTrigger :id="reviewProviderId" data-skill-review-provider class="w-full pointer-coarse:min-h-11">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem :value="DEFAULT_PROVIDER">Same as each agent (default)</SelectItem>
                  <SelectItem v-for="p in providersQuery.data.value ?? []" :key="p" :value="p">{{ p }}</SelectItem>
                </SelectContent>
              </Select>
            </Field>
            <Field v-if="reviewProvider">
              <FieldLabel :for="reviewModelId">Model</FieldLabel>
              <Select v-if="availableModels.length > 0" v-model="reviewModel" required>
                <SelectTrigger :id="reviewModelId" data-skill-review-model class="w-full pointer-coarse:min-h-11">
                  <SelectValue placeholder="Select a model…" />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem v-for="m in availableModels" :key="m" :value="m">{{ m }}</SelectItem>
                </SelectContent>
              </Select>
              <Input
                v-else
                :id="reviewModelId"
                v-model="reviewModel"
                data-skill-review-model
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                placeholder="Enter model name"
                required
              />
            </Field>
            <Button type="submit" size="lg" data-skill-review-save class="self-start pointer-coarse:min-h-11" :disabled="!canSaveReviewModel">
              {{ reviewModelMutation.isPending.value ? 'Saving…' : 'Save review model' }}
            </Button>
          </FieldGroup>
        </form>
      </CardContent>
    </Card>
  </div>
</template>
