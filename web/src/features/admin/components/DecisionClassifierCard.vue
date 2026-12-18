<script setup lang="ts">
import { Info } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, useId, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Field, FieldDescription, FieldError, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import {
  getDecisionClassifier,
  listProviderSettings,
  saveDecisionClassifier,
  testDecisionClassifier,
  type DecisionClassifierKind,
  type DecisionClassifierTestView,
} from '../api'

const DEFAULT_MODELS: Record<Exclude<DecisionClassifierKind, 'off'>, string> = {
  'gemini-provider': 'gemini-decision-2',
  gemini: 'gemini-decision-2',
  jev: 'jev-latest',
}

const KIND_LABELS: Record<Exclude<DecisionClassifierKind, 'off'>, string> = {
  'gemini-provider': 'Gemini provider (reuse key)',
  gemini: 'Google Gemini Decisions API',
  jev: 'TypeSafe AI Jev',
}

const NOTICE: Record<Exclude<DecisionClassifierKind, 'off'>, string> = {
  'gemini-provider': 'Short, secret-scrubbed message excerpts are sent to Google Gemini Decisions API using your selected Gemini provider key.',
  gemini: 'Short, secret-scrubbed message excerpts are sent to Google Gemini Decisions API. Security boundaries remain deterministic in code.',
  jev: 'Short, secret-scrubbed message excerpts are sent to TypeSafe AI Jev System One API. Security boundaries remain deterministic in code.',
}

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
    return 'Opt-in System-One classifier for shared-room listening triage, complexity routing, and quiet-thread learner gating.'
  const source = v.kind === 'gemini-provider' && v.provider ? `Gemini (${v.provider})` : KIND_LABELS[v.kind]
  const sites = [
    v.triageOptionalTurns ? 'triage' : null,
    v.routeModelComplexity ? 'routing' : null,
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
    expanded.value = true
  }
}

const keySaved = computed(() => view.value?.kind === kind.value && view.value.keySet)
const keyPlaceholder = computed(() => (keySaved.value ? (view.value?.keyLast4 ? `•••• ${view.value.keyLast4}` : '••••') : ''))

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
const loadError = computed(() =>
  setting.error.value ? (setting.error.value instanceof ApiError ? setting.error.value.message : 'It could not be loaded.') : null,
)

function submit() {
  if (busy.value) return
  if (kind.value === 'off' && isEnabled.value) {
    confirmTurnOffOpen.value = true
    return
  }
  save.mutate(kind.value)
}

function requestTurnOff() {
  if (!busy.value) confirmTurnOffOpen.value = true
}

function confirmTurnOff() {
  if (!busy.value) save.mutate('off')
}

const turnOffDescription = computed(() =>
  view.value?.keySet
    ? 'Disables System-One listening triage, upfront complexity routing, and quiet-thread learner gating across the organization. This also deletes the stored API key, so you will need to enter it again if you re-enable the classifier.'
    : 'Disables System-One listening triage, upfront complexity routing, and quiet-thread learner gating across the organization. Existing agent turns and learners will continue using their normal model paths.',
)

async function runTest() {
  if (busy.value || kind.value === 'off') return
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

    <CardContent v-if="loadError || setting.isPending.value || expanded" :class="expanded && !loadError && !setting.isPending.value ? 'border-t pt-5' : 'pt-0'">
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
                  <SelectItem value="off">Off</SelectItem>
                  <SelectItem value="gemini-provider">Reuse configured Gemini provider</SelectItem>
                  <SelectItem value="gemini">Google Gemini Decisions API (standalone key)</SelectItem>
                  <SelectItem value="jev">TypeSafe AI Jev (System One API)</SelectItem>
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
            <FieldDescription v-if="geminiProviders.length === 0">Add a Google Gemini provider under Providers first, or choose standalone key above.</FieldDescription>
          </Field>

          <Field v-if="kind === 'gemini' || kind === 'jev'">
            <FieldLabel :for="keyId">API key</FieldLabel>
            <SecretInput :id="keyId" v-model="apiKey" autocomplete="off" :placeholder="keyPlaceholder" @input="clearFeedback" />
            <FieldDescription v-if="kind === 'gemini'">From Google AI Studio (sent via x-goog-api-key).</FieldDescription>
            <FieldDescription v-else>From TypeSafe AI (sent via Bearer token).</FieldDescription>
            <FieldDescription v-if="keySaved">Leave empty to keep the current key.</FieldDescription>
          </Field>

          <div v-if="kind !== 'off'" class="grid gap-2 sm:grid-cols-3">
            <label class="flex min-h-12 cursor-pointer items-center gap-3 rounded-lg border border-border/60 bg-card px-3 py-2 text-sm">
              <Checkbox :id="triageId" v-model="triageOptionalTurns" data-classifier-triage />
              <span>Shared-room listening triage</span>
            </label>
            <label class="flex min-h-12 cursor-pointer items-center gap-3 rounded-lg border border-border/60 bg-card px-3 py-2 text-sm">
              <Checkbox :id="routeId" v-model="routeModelComplexity" data-classifier-routing />
              <span>Complexity &amp; auto-effort routing</span>
            </label>
            <label class="flex min-h-12 cursor-pointer items-center gap-3 rounded-lg border border-border/60 bg-card px-3 py-2 text-sm">
              <Checkbox :id="gateId" v-model="gateBackgroundLearners" data-classifier-learners />
              <span>Memory &amp; skill review gating</span>
            </label>
          </div>

          <details v-if="kind !== 'off'" data-classifier-advanced class="rounded-xl border border-border/60 bg-muted/20 px-4 py-3">
            <summary class="cursor-pointer text-sm font-medium">Advanced options</summary>
            <div class="mt-3 grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel :for="modelId">Model</FieldLabel>
                <Input :id="modelId" v-model="model" type="text" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :placeholder="DEFAULT_MODELS[kind]" @input="clearFeedback" />
                <FieldDescription v-if="kind === 'jev'">e.g. jev-latest</FieldDescription>
                <FieldDescription v-else>e.g. gemini-decision-2</FieldDescription>
              </Field>
              <Field v-if="kind === 'gemini' || kind === 'jev'">
                <FieldLabel :for="urlId">Custom base URL (optional)</FieldLabel>
                <Input :id="urlId" v-model="url" type="url" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :placeholder="kind === 'jev' ? 'https://api.typesafe.ai/v1' : 'https://generativelanguage.googleapis.com/v1beta'" @input="clearFeedback" />
              </Field>
              <Field>
                <FieldLabel :for="timeoutId">Timeout (ms)</FieldLabel>
                <Input :id="timeoutId" v-model.number="timeoutMs" type="number" min="250" max="10000" step="50" @input="clearFeedback" />
              </Field>
              <Field>
                <FieldLabel :for="confidenceId">Confidence threshold</FieldLabel>
                <Input :id="confidenceId" v-model.number="confidenceThreshold" type="number" min="0.5" max="0.99" step="0.01" @input="clearFeedback" />
              </Field>
            </div>
          </details>

          <FieldError v-if="refusal">{{ refusal }}</FieldError>

          <div v-if="kind !== 'off'" data-notice class="flex items-start gap-3 rounded-2xl border border-notice-border bg-notice px-4 py-3 text-sm leading-snug text-notice-foreground">
            <Info class="mt-0.5 size-4 shrink-0 text-notice-strong" aria-hidden="true" />
            <p class="min-w-0">{{ NOTICE[kind] }}</p>
          </div>

          <p
            v-if="testResult"
            data-decision-classifier-test-result
            role="status"
            :class="testResult.ok ? 'rounded-xl border border-status-success/30 bg-status-success/10 px-3.5 py-2.5 text-sm text-status-success' : 'rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm text-destructive'"
          >
            <template v-if="testResult.ok">
              Connected ({{ testResult.model }}) in {{ testResult.latencyMs }} ms — p={{ testResult.sampleProbability?.toFixed(2) ?? 'n/a' }}, confidence={{ testResult.sampleConfidence?.toFixed(2) ?? 'n/a' }}.
            </template>
            <template v-else>{{ testResult.error || 'Decision classifier test failed.' }}</template>
          </p>

          <div class="flex flex-wrap items-center gap-2">
            <Button type="submit" class="pointer-coarse:min-h-11" :disabled="busy">Save</Button>
            <Button v-if="kind !== 'off'" type="button" variant="secondary" class="pointer-coarse:min-h-11" :disabled="busy" @click="runTest">{{ testing ? 'Testing…' : 'Test' }}</Button>
            <Button v-if="isEnabled" variant="outline" type="button" class="pointer-coarse:min-h-11" :disabled="busy" @click="requestTurnOff">Turn off</Button>
            <Button variant="ghost" type="button" class="pointer-coarse:min-h-11" :disabled="busy" @click="cancelEdit">Cancel</Button>
          </div>
        </FieldGroup>
      </form>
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
