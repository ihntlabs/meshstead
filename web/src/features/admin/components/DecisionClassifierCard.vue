<script setup lang="ts">
import { ChevronDown } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, useId, watch } from 'vue'
import { RouterLink } from 'vue-router'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Field, FieldDescription, FieldError, FieldGroup, FieldLabel, FieldLegend, FieldSet } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import RecentDecisionsPanel from './RecentDecisionsPanel.vue'
import {
  DECISION_KIND_LABELS as KIND_LABELS,
  DECISION_NOTICE as NOTICE,
  DEFAULT_DECISION_MODELS as DEFAULT_MODELS,
} from '../lib/decisionClassifier'
import {
  getDecisionClassifier,
  listProviderSettings,
  saveDecisionClassifier,
  testDecisionClassifier,
  type DecisionClassifierKind,
  type DecisionClassifierTestView,
} from '../api'

const queryClient = useQueryClient()
const setting = useQuery({ queryKey: keys.decisionClassifier.setting(), queryFn: getDecisionClassifier })
const providersQuery = useQuery({ queryKey: keys.providers.all(), queryFn: listProviderSettings })

const view = computed(() => setting.data.value)
const isEnabled = computed(() => Boolean(view.value && view.value.kind !== 'off'))
const geminiProviders = computed(() => (providersQuery.data.value ?? []).filter((p) => p.kind === 'gemini'))

const kindId = useId()
const providerId = useId()
const keyId = useId()
const triageId = useId()
const routeId = useId()
const effortId = useId()
const gateId = useId()
const modelId = useId()
const urlId = useId()
const timeoutId = useId()
const confidenceId = useId()

const expanded = ref(false)
const confirmTurnOffOpen = ref(false)
const kind = ref<DecisionClassifierKind>('off')
const provider = ref('')
const url = ref('')
const apiKey = ref('')
const model = ref('')
const timeoutMs = ref(1500)
const confidenceThreshold = ref(0.75)
const triageOptionalTurns = ref(true)
const routeModelComplexity = ref(true)
const autoAdjustReasoningEffort = ref(true)
const gateBackgroundLearners = ref(true)
const testing = ref(false)
const testResult = ref<DecisionClassifierTestView | null>(null)
const refusal = ref<string | null>(null)

function follow() {
  const v = view.value
  if (!v) return
  kind.value = v.kind
  provider.value = v.provider ?? ''
  url.value = v.url ?? ''
  model.value = v.model ?? (v.kind === 'off' ? '' : DEFAULT_MODELS[v.kind])
  timeoutMs.value = v.timeoutMs || 1500
  confidenceThreshold.value = v.confidenceThreshold || 0.75
  triageOptionalTurns.value = v.triageOptionalTurns
  routeModelComplexity.value = v.routeModelComplexity
  autoAdjustReasoningEffort.value = v.autoAdjustReasoningEffort !== false
  gateBackgroundLearners.value = v.gateBackgroundLearners
  apiKey.value = ''
}

let followed = false
watch(view, (v) => {
  if (!v || followed) return
  followed = true
  follow()
}, { immediate: true })

const summaryLine = computed(() => {
  const v = view.value
  if (!v || v.kind === 'off')
    return 'Fast classifier for shared-room listening triage, complexity routing, and background learner gating. Disabled until configured.'
  const source = v.kind === 'gemini-provider' && v.provider ? `Gemini (${v.provider})` : KIND_LABELS[v.kind]
  const sites = [
    v.triageOptionalTurns ? 'triage' : null,
    v.routeModelComplexity ? 'routing' : null,
    v.autoAdjustReasoningEffort ? 'effort' : null,
    v.gateBackgroundLearners ? 'learners' : null,
  ].filter(Boolean)
  return [source, v.model || DEFAULT_MODELS[v.kind], sites.length ? sites.join(', ') : 'no sites active'].filter(Boolean).join(' · ')
})

let testSeq = 0

function clearFeedback() {
  testSeq++
  testing.value = false
  refusal.value = null
  testResult.value = null
}

function onKindChange(next: DecisionClassifierKind) {
  const prevKind = kind.value
  const prevDefault = prevKind === 'off' ? '' : DEFAULT_MODELS[prevKind]
  kind.value = next
  clearFeedback()
  if (next !== prevKind) {
    apiKey.value = ''
    url.value = view.value?.kind === next ? (view.value.url ?? '') : ''
    provider.value = view.value?.kind === next ? (view.value.provider ?? '') : ''
  }
  if (next === 'off') return
  const trimmed = model.value.trim()
  if (!trimmed || trimmed === prevDefault || Object.values(DEFAULT_MODELS).includes(trimmed)) {
    model.value = DEFAULT_MODELS[next]
  }
}

function cancelEdit() {
  follow()
  clearFeedback()
  expanded.value = false
}

function toggleExpanded() {
  if (expanded.value) cancelEdit()
  else {
    follow()
    clearFeedback()
    if (kind.value === 'off') {
      const defaultKind: Exclude<DecisionClassifierKind, 'off'> = geminiProviders.value.length > 0 ? 'gemini-provider' : 'gemini'
      kind.value = defaultKind
      provider.value = defaultKind === 'gemini-provider' ? (geminiProviders.value[0]?.name ?? '') : ''
      model.value = DEFAULT_MODELS[defaultKind]
    }
    expanded.value = true
  }
}

const keySaved = computed(() => view.value?.kind === kind.value && view.value.keySet)
const keyPlaceholder = computed(() => (keySaved.value ? (view.value?.keyLast4 ? `•••• ${view.value.keyLast4}` : '••••') : ''))
const apiKeyHelp = computed(() => {
  const base = kind.value === 'gemini' ? 'From Google AI Studio.' : 'From TypeSafe AI.'
  return keySaved.value ? `${base} Leave empty to keep the current key.` : base
})

const save = useMutation({
  mutationFn: (k: DecisionClassifierKind) =>
    saveDecisionClassifier({
      kind: k,
      provider: k === 'gemini-provider' ? provider.value || null : null,
      url: k === 'gemini' || k === 'jev' ? url.value.trim() || null : null,
      apiKey: k === 'gemini' || k === 'jev' ? apiKey.value.trim() || null : null,
      model: k === 'off' ? null : model.value.trim() || DEFAULT_MODELS[k],
      timeoutMs: Number(timeoutMs.value) || 1500,
      confidenceThreshold: Number(confidenceThreshold.value) || 0.75,
      triageOptionalTurns: triageOptionalTurns.value,
      routeModelComplexity: routeModelComplexity.value,
      autoAdjustReasoningEffort: autoAdjustReasoningEffort.value,
      gateBackgroundLearners: gateBackgroundLearners.value,
    }),
  onMutate: clearFeedback,
  onSuccess: async (_result, k) => {
    toast.success(k === 'off' ? 'Decision classifier turned off.' : 'Decision classifier saved.')
    confirmTurnOffOpen.value = false
    await queryClient.refetchQueries({ queryKey: keys.decisionClassifier.root() })
    follow()
    expanded.value = false
  },
  onError: (e) => {
    confirmTurnOffOpen.value = false
    if (e instanceof ApiError && e.status === 400) refusal.value = e.message
    else toast.error(e.message)
  },
})

const saving = save.isPending
const busy = computed(() => saving.value || testing.value)
const missingProvider = computed(() => kind.value === 'gemini-provider' && !provider.value)
const loadError = computed(() =>
  setting.error.value ? (setting.error.value instanceof ApiError ? setting.error.value.message : 'It could not be loaded.') : null,
)

function submit() {
  if (!busy.value && !missingProvider.value && kind.value !== 'off') save.mutate(kind.value)
}

function requestTurnOff() { if (!busy.value) confirmTurnOffOpen.value = true }
function confirmTurnOff() { if (!busy.value) save.mutate('off') }

const turnOffDescription = computed(() =>
  view.value?.keySet
    ? 'Turns off listening triage, complexity routing, and background learner gating across the organization. This also deletes the stored API key, so you will need to enter it again if you re-enable the classifier.'
    : 'Turns off listening triage, complexity routing, and background learner gating across the organization. Agents and learners will continue using their normal model paths.',
)

async function runTest() {
  if (busy.value || missingProvider.value || kind.value === 'off') return
  clearFeedback()
  const seq = ++testSeq
  testing.value = true
  try {
    const result = await testDecisionClassifier({
      kind: kind.value,
      provider: kind.value === 'gemini-provider' ? provider.value || null : null,
      url: kind.value === 'gemini' || kind.value === 'jev' ? url.value.trim() || null : null,
      apiKey: kind.value === 'gemini' || kind.value === 'jev' ? apiKey.value.trim() || null : null,
      model: model.value.trim() || DEFAULT_MODELS[kind.value],
      timeoutMs: Number(timeoutMs.value) || 1500,
    })
    if (seq !== testSeq) return
    testResult.value = result
  } catch (e) {
    if (seq !== testSeq) return
    if (e instanceof ApiError && e.status === 400) refusal.value = e.message
    else toast.error(e instanceof ApiError ? e.message : 'Decision classifier test failed.')
  } finally {
    if (seq === testSeq) testing.value = false
  }
}
</script>

<template>
  <Card data-capability-card="decision-classifier">
    <CardHeader class="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
      <div class="min-w-0 space-y-1">
        <div class="flex flex-wrap items-center gap-2">
          <CardTitle>Decision classifier</CardTitle>
          <Badge v-if="view" data-capability-status :variant="isEnabled ? 'default' : 'secondary'">
            {{ isEnabled ? 'Enabled' : 'Off' }}
          </Badge>
        </div>
        <CardDescription data-capability-summary>{{ summaryLine }}</CardDescription>
      </div>
      <div v-if="view && !loadError" class="flex shrink-0 flex-wrap items-center gap-2">
        <Button v-if="isEnabled" type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" :disabled="busy" @click="requestTurnOff">Turn off</Button>
        <Button type="button" :variant="expanded ? 'secondary' : 'outline'" size="sm" data-capability-configure class="pointer-coarse:min-h-11" :aria-expanded="expanded" :disabled="busy" @click="toggleExpanded">
          {{ expanded ? 'Close' : isEnabled ? 'Edit' : 'Configure' }}
        </Button>
      </div>
    </CardHeader>

    <CardContent v-if="loadError || setting.isPending.value || expanded || view" :class="expanded && !loadError && !setting.isPending.value ? 'space-y-5 border-t pt-5' : 'space-y-4 pt-0'">
      <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ loadError }}</p>
      <div v-else-if="setting.isPending.value" class="flex flex-col gap-3" aria-busy="true">
        <Skeleton class="h-10 w-full rounded-lg" />
      </div>
      <form v-else-if="expanded" novalidate @submit.prevent="submit">
        <FieldGroup>
          <Field>
            <FieldLabel :for="kindId">Service</FieldLabel>
            <Select :model-value="kind" @update:model-value="(v) => onKindChange(String(v) as DecisionClassifierKind)">
              <SelectTrigger :id="kindId" class="w-full"><SelectValue /></SelectTrigger>
              <SelectContent>
                <SelectGroup>
                  <SelectItem value="gemini-provider">Reuse configured Gemini provider</SelectItem>
                  <SelectItem value="gemini">Google Gemini Decisions API (standalone key)</SelectItem>
                  <SelectItem value="jev">TypeSafe AI Jev</SelectItem>
                </SelectGroup>
              </SelectContent>
            </Select>
          </Field>

          <Field v-if="kind === 'gemini-provider'">
            <FieldLabel :for="providerId">Gemini provider</FieldLabel>
            <Select :model-value="provider" @update:model-value="(v) => { provider = String(v); clearFeedback() }">
              <SelectTrigger :id="providerId" class="w-full"><SelectValue placeholder="Choose a configured Gemini provider" /></SelectTrigger>
              <SelectContent>
                <SelectGroup>
                  <SelectItem v-for="p in geminiProviders" :key="p.name" :value="p.name">{{ p.name }}</SelectItem>
                </SelectGroup>
              </SelectContent>
            </Select>
            <FieldDescription v-if="geminiProviders.length === 0">
              Add a Google Gemini provider in <RouterLink to="/admin/agents?tab=providers" data-classifier-providers-link class="font-medium text-foreground underline underline-offset-4 hover:text-primary">Providers</RouterLink>, or choose standalone key above.
            </FieldDescription>
          </Field>

          <Field v-if="kind === 'gemini' || kind === 'jev'">
            <FieldLabel :for="keyId">API key</FieldLabel>
            <SecretInput :id="keyId" v-model="apiKey" autocomplete="off" :placeholder="keyPlaceholder" @input="clearFeedback" />
            <FieldDescription>{{ apiKeyHelp }}</FieldDescription>
          </Field>

          <FieldSet v-if="kind !== 'off'" class="gap-2">
            <FieldLegend variant="label">Use for</FieldLegend>
            <div class="divide-y divide-border/60 border-y border-border/60">
              <label class="flex min-h-12 cursor-pointer items-start gap-3 py-3">
                <Checkbox :id="triageId" v-model="triageOptionalTurns" data-classifier-triage class="mt-0.5" />
                <span class="flex min-w-0 flex-col gap-0.5">
                  <span class="text-sm font-medium text-foreground">Shared-room listening triage</span>
                  <span class="text-xs leading-normal text-muted-foreground">Skip unnecessary replies when an agent is not directly addressed in a shared room.</span>
                </span>
              </label>
              <label class="flex min-h-12 cursor-pointer items-start gap-3 py-3">
                <Checkbox :id="routeId" v-model="routeModelComplexity" data-classifier-routing class="mt-0.5" />
                <span class="flex min-w-0 flex-col gap-0.5">
                  <span class="text-sm font-medium text-foreground">Complexity escalation</span>
                  <span class="text-xs leading-normal text-muted-foreground">Escalate complex tasks to each agent's configured escalation model.</span>
                </span>
              </label>
              <label class="flex min-h-12 cursor-pointer items-start gap-3 py-3">
                <Checkbox :id="effortId" v-model="autoAdjustReasoningEffort" data-classifier-effort class="mt-0.5" />
                <span class="flex min-w-0 flex-col gap-0.5">
                  <span class="text-sm font-medium text-foreground">Auto-adjust reasoning effort</span>
                  <span class="text-xs leading-normal text-muted-foreground">Pick reasoning depth automatically; keeps Anthropic warm prompt caches pinned.</span>
                </span>
              </label>
              <label class="flex min-h-12 cursor-pointer items-start gap-3 py-3">
                <Checkbox :id="gateId" v-model="gateBackgroundLearners" data-classifier-learners class="mt-0.5" />
                <span class="flex min-w-0 flex-col gap-0.5">
                  <span class="text-sm font-medium text-foreground">Memory and skill review gating</span>
                  <span class="text-xs leading-normal text-muted-foreground">Skip background memory and skill review runs on quiet or low-signal threads.</span>
                </span>
              </label>
            </div>
          </FieldSet>

          <details v-if="kind !== 'off'" data-classifier-advanced class="group">
            <summary class="flex min-h-10 cursor-pointer list-none items-center justify-between py-1 text-sm font-medium text-muted-foreground transition-colors hover:text-foreground pointer-coarse:min-h-11 [&::-webkit-details-marker]:hidden">
              <span>Advanced options</span>
              <ChevronDown class="size-4 shrink-0 transition-transform group-open:rotate-180" aria-hidden="true" />
            </summary>
            <div class="mt-3 grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel :for="modelId">Model</FieldLabel>
                <Input :id="modelId" v-model="model" type="text" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :placeholder="DEFAULT_MODELS[kind]" @input="clearFeedback" />
              </Field>
              <Field v-if="kind === 'gemini' || kind === 'jev'">
                <FieldLabel :for="urlId">Custom base URL (optional)</FieldLabel>
                <Input :id="urlId" v-model="url" type="url" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :placeholder="kind === 'jev' ? 'https://api.typesafe.ai/v1' : 'https://generativelanguage.googleapis.com/v1beta'" @input="clearFeedback" />
              </Field>
              <Field>
                <FieldLabel :for="timeoutId">Timeout (ms)</FieldLabel>
                <Input :id="timeoutId" v-model.number="timeoutMs" type="number" min="250" max="10000" step="50" @input="clearFeedback" />
                <FieldDescription>250 to 10000 ms (default 1500).</FieldDescription>
              </Field>
              <Field>
                <FieldLabel :for="confidenceId">Confidence threshold</FieldLabel>
                <Input :id="confidenceId" v-model.number="confidenceThreshold" type="number" min="0.5" max="0.99" step="0.01" @input="clearFeedback" />
                <FieldDescription>0.50 to 0.99 (default 0.75). Lower confidence falls back to normal behavior.</FieldDescription>
              </Field>
            </div>
          </details>

          <FieldError v-if="refusal">{{ refusal }}</FieldError>

          <p v-if="kind !== 'off'" data-notice class="text-xs leading-relaxed text-muted-foreground">
            {{ NOTICE[kind] }}
          </p>

          <p
            v-if="testResult"
            data-decision-classifier-test-result
            role="status"
            :class="testResult.ok ? 'rounded-xl border border-status-success/30 bg-status-success/10 px-3.5 py-2.5 text-sm text-status-success' : 'rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm text-destructive'"
          >
            <template v-if="testResult.ok">
              Connected ({{ testResult.model }}) in {{ testResult.latencyMs }} ms.
            </template>
            <template v-else>{{ testResult.error || 'Decision classifier test failed.' }}</template>
          </p>

          <div class="flex flex-wrap items-center gap-2">
            <Button type="submit" class="pointer-coarse:min-h-11" :disabled="busy || missingProvider">Save</Button>
            <Button v-if="kind !== 'off'" type="button" variant="secondary" class="pointer-coarse:min-h-11" :disabled="busy || missingProvider" @click="runTest">{{ testing ? 'Testing…' : 'Test' }}</Button>
            <Button variant="ghost" type="button" class="pointer-coarse:min-h-11" :disabled="busy" @click="cancelEdit">Cancel</Button>
          </div>
        </FieldGroup>
      </form>
      <RecentDecisionsPanel v-if="view && !loadError && !setting.isPending.value" />
    </CardContent>
  </Card>

  <ConfirmDialog
    v-model:open="confirmTurnOffOpen"
    title="Turn off decision classifier?"
    :description="turnOffDescription"
    confirm-label="Turn off"
    variant="destructive"
    :busy="saving"
    @confirm="confirmTurnOff"
  />
</template>
