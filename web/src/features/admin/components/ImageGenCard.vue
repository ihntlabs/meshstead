<script setup lang="ts">
import { Info } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Field, FieldDescription, FieldError, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import {
  getImageGen,
  listProviderSettings,
  saveImageGen,
  testImageGen,
  type ImageGenKind,
  type ImageGenQuality,
  type ImageGenSize,
  type ImageGenTestView,
} from '../api'

const DEFAULT_MODELS: Record<Exclude<ImageGenKind, 'off'>, string> = {
  'chatgpt-account': 'gpt-image-2.5',
  provider: 'gpt-image-1',
  openai: 'gpt-image-1',
  gemini: 'gemini-2.5-flash-image',
  'openai-custom': 'gpt-image-1',
}
const KIND_LABELS: Record<Exclude<ImageGenKind, 'off'>, string> = {
  'chatgpt-account': 'ChatGPT account',
  provider: 'Model provider',
  openai: 'OpenAI',
  gemini: 'Google Gemini',
  'openai-custom': 'Custom endpoint',
}
const NOTICE: Record<Exclude<ImageGenKind, 'off'>, string> = {
  'chatgpt-account': "Image prompts are sent to OpenAI using your linked ChatGPT account. An agent writes the prompt from the conversation. OpenAI's terms apply.",
  provider: 'Image prompts are sent to the selected model provider. An agent writes the prompt from the conversation. That provider’s terms apply.',
  openai: "Image prompts are sent to OpenAI's image generation API. An agent writes the prompt from the conversation. OpenAI's terms apply.",
  gemini: "Image prompts are sent to Google's Gemini / Imagen API. An agent writes the prompt from the conversation. Google's terms apply.",
  'openai-custom': 'Image prompts are sent to the custom OpenAI-compatible endpoint configured here. An agent writes the prompt from the conversation.',
}

const queryClient = useQueryClient()
const setting = useQuery({ queryKey: keys.imageGen.setting(), queryFn: getImageGen })
const providersQuery = useQuery({ queryKey: keys.providers.all(), queryFn: listProviderSettings })

const view = computed(() => setting.data.value)
const isEnabled = computed(() => Boolean(view.value && view.value.kind !== 'off'))
const openAiProviders = computed(() => (providersQuery.data.value ?? []).filter((p) => p.kind === 'openai-compatible'))

const expanded = ref(false)
const kind = ref<ImageGenKind>('off')
const provider = ref('')
const url = ref('')
const apiKey = ref('') // never populated from server; cleared after save
const model = ref('')
const defaultSize = ref<ImageGenSize>('1024x1024')
const defaultQuality = ref<ImageGenQuality>('auto')
const testing = ref(false)
const testResult = ref<ImageGenTestView | null>(null)
const refusal = ref<string | null>(null)

function follow() {
  const v = view.value
  if (!v) return
  kind.value = v.kind
  provider.value = v.provider ?? ''
  url.value = v.url ?? ''
  model.value = v.model ?? (v.kind === 'off' ? '' : DEFAULT_MODELS[v.kind])
  defaultSize.value = v.defaultSize ?? '1024x1024'
  defaultQuality.value = v.defaultQuality ?? 'auto'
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
  if (!v || v.kind === 'off') return 'Enables inline image generation in threads. Disabled until a service is configured.'
  const source = v.kind === 'provider' && v.provider ? `Provider (${v.provider})` : KIND_LABELS[v.kind]
  return [source, v.model || DEFAULT_MODELS[v.kind], v.defaultSize].filter(Boolean).join(' · ')
})

function clearFeedback() {
  refusal.value = null
  testResult.value = null
}

function onKindChange(next: ImageGenKind) {
  const prevDefault = kind.value === 'off' ? '' : DEFAULT_MODELS[kind.value]
  kind.value = next
  clearFeedback()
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
  mutationFn: (k: ImageGenKind) =>
    saveImageGen({
      kind: k,
      provider: k === 'provider' ? provider.value || null : null,
      url: k === 'openai-custom' ? url.value.trim() || null : null,
      apiKey: k === 'openai' || k === 'gemini' || k === 'openai-custom' ? apiKey.value.trim() || null : null,
      model: k === 'off' ? null : model.value.trim() || DEFAULT_MODELS[k],
      defaultSize: defaultSize.value,
      defaultQuality: defaultQuality.value,
    }),
  onMutate: clearFeedback,
  onSuccess: async (_result, k) => {
    toast.success(k === 'off' ? 'Image generation turned off.' : 'Image generation saved.')
    await queryClient.refetchQueries({ queryKey: keys.imageGen.root() })
    follow()
    expanded.value = false
    await queryClient.invalidateQueries({ queryKey: keys.tools.root() })
  },
  onError: (e) => {
    if (e instanceof ApiError && e.status === 400) refusal.value = e.message
    else toast.error(e.message)
  },
})

const busy = computed(() => save.isPending.value || testing.value)
const loadError = computed(() =>
  setting.error.value ? (setting.error.value instanceof ApiError ? setting.error.value.message : 'It could not be loaded.') : null,
)

function submit() {
  if (!busy.value) save.mutate(kind.value)
}

function turnOff() {
  if (!busy.value) save.mutate('off')
}

async function runTest() {
  if (busy.value || kind.value === 'off') return
  clearFeedback()
  testing.value = true
  try {
    testResult.value = await testImageGen({
      kind: kind.value,
      provider: kind.value === 'provider' ? provider.value || null : null,
      url: kind.value === 'openai-custom' ? url.value.trim() || null : null,
      apiKey: kind.value === 'openai' || kind.value === 'gemini' || kind.value === 'openai-custom' ? apiKey.value.trim() || null : null,
      model: model.value.trim() || DEFAULT_MODELS[kind.value],
      defaultSize: defaultSize.value,
      defaultQuality: defaultQuality.value,
    })
  } catch (e) {
    if (e instanceof ApiError && e.status === 400) refusal.value = e.message
    else toast.error(e instanceof ApiError ? e.message : 'Image generation test failed.')
  } finally {
    testing.value = false
  }
}

function formatBytes(bytes: number | null): string {
  if (!bytes) return ''
  if (bytes < 1024) return `${bytes} bytes`
  if (bytes < 1048576) return `${Math.round(bytes / 1024)} KB`
  return `${(bytes / 1048576).toFixed(1)} MB`
}
</script>

<template>
  <Card data-capability-card="image-gen">
    <CardHeader class="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
      <div class="min-w-0 space-y-1">
        <div class="flex flex-wrap items-center gap-2">
          <CardTitle>Image generation</CardTitle>
          <Badge v-if="view" data-capability-status :variant="isEnabled ? 'default' : 'secondary'">
            {{ isEnabled ? 'Enabled' : 'Off' }}
          </Badge>
        </div>
        <CardDescription data-capability-summary>{{ summaryLine }}</CardDescription>
      </div>
      <div v-if="view && !loadError" class="flex shrink-0 flex-wrap items-center gap-2">
        <Button v-if="isEnabled" type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" :disabled="busy" @click="turnOff">Turn off</Button>
        <Button type="button" :variant="expanded ? 'secondary' : 'outline'" size="sm" data-capability-configure class="pointer-coarse:min-h-11" :aria-expanded="expanded" :disabled="busy" @click="toggleExpanded">
          {{ expanded ? 'Close' : isEnabled ? 'Edit' : 'Configure' }}
        </Button>
      </div>
    </CardHeader>

    <CardContent v-if="loadError || setting.isPending.value || expanded || view?.usingChatGptDefault" :class="expanded && !loadError && !setting.isPending.value ? 'border-t pt-5' : 'pt-0'">
      <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ loadError }}</p>
      <div v-else-if="setting.isPending.value" class="flex flex-col gap-3" aria-busy="true">
        <Skeleton class="h-10 w-full rounded-lg" />
      </div>
      <div v-else-if="!expanded && view?.usingChatGptDefault" data-chatgpt-default-note class="flex items-start gap-3 rounded-2xl border border-notice-border bg-notice px-4 py-3 text-sm leading-snug text-notice-foreground">
        <Info class="mt-0.5 size-4 shrink-0 text-notice-strong" aria-hidden="true" />
        <p class="min-w-0">Automatically enabled via your linked ChatGPT account. Click Turn off to disable.</p>
      </div>
      <form v-else-if="expanded" novalidate @submit.prevent="submit">
        <FieldGroup>
          <Field>
            <FieldLabel for="image-gen-kind">Service</FieldLabel>
            <Select :model-value="kind" @update:model-value="(v) => onKindChange(String(v) as ImageGenKind)">
              <SelectTrigger id="image-gen-kind" class="w-full"><SelectValue /></SelectTrigger>
              <SelectContent>
                <SelectGroup>
                  <SelectItem value="off">Off</SelectItem>
                  <SelectItem value="chatgpt-account" :disabled="!view?.chatGptAvailable">ChatGPT account (linked)</SelectItem>
                  <SelectItem value="provider">Model provider (OpenAI-compatible)</SelectItem>
                  <SelectItem value="openai">OpenAI (GPT Image / DALL·E)</SelectItem>
                  <SelectItem value="gemini">Google Gemini (Gemini Image / Imagen)</SelectItem>
                  <SelectItem value="openai-custom">Custom OpenAI-compatible endpoint</SelectItem>
                </SelectGroup>
              </SelectContent>
            </Select>
            <FieldDescription v-if="view && !view.chatGptAvailable">Link and sign in to a ChatGPT account under Providers to enable ChatGPT account image generation.</FieldDescription>
          </Field>

          <div v-if="view?.usingChatGptDefault && kind === 'chatgpt-account'" data-chatgpt-default-note class="flex items-start gap-3 rounded-2xl border border-notice-border bg-notice px-4 py-3 text-sm leading-snug text-notice-foreground">
            <Info class="mt-0.5 size-4 shrink-0 text-notice-strong" aria-hidden="true" />
            <p class="min-w-0">Automatically enabled via your linked ChatGPT account. Click Turn off to disable.</p>
          </div>

          <Field v-if="kind === 'provider'">
            <FieldLabel for="image-gen-provider">Model provider</FieldLabel>
            <Select :model-value="provider" @update:model-value="(v) => { provider = String(v); clearFeedback() }">
              <SelectTrigger id="image-gen-provider" class="w-full"><SelectValue placeholder="Choose an OpenAI-compatible provider" /></SelectTrigger>
              <SelectContent>
                <SelectGroup>
                  <SelectItem v-for="p in openAiProviders" :key="p.name" :value="p.name">{{ p.name }}</SelectItem>
                </SelectGroup>
              </SelectContent>
            </Select>
            <FieldDescription v-if="openAiProviders.length === 0">Add an OpenAI-compatible provider under Providers first (such as OpenAI).</FieldDescription>
          </Field>

          <Field v-if="kind === 'openai-custom'">
            <FieldLabel for="image-gen-url">Endpoint base URL</FieldLabel>
            <Input id="image-gen-url" v-model="url" type="url" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" placeholder="http://192.168.1.20:7860/v1" @input="clearFeedback" />
            <FieldDescription>Base URL of an OpenAI-compatible /images/generations endpoint.</FieldDescription>
          </Field>

          <Field v-if="kind === 'openai' || kind === 'gemini' || kind === 'openai-custom'">
            <FieldLabel for="image-gen-key">API key</FieldLabel>
            <SecretInput id="image-gen-key" v-model="apiKey" autocomplete="off" :placeholder="keyPlaceholder" @input="clearFeedback" />
            <FieldDescription v-if="kind === 'openai-custom'">Optional if your local image server requires no key.</FieldDescription>
            <FieldDescription v-else-if="kind === 'gemini'">From Google AI Studio (sent via x-goog-api-key).</FieldDescription>
            <FieldDescription v-else>From your OpenAI API dashboard.</FieldDescription>
            <FieldDescription v-if="keySaved">Leave empty to keep the current key.</FieldDescription>
          </Field>

          <div v-if="kind !== 'off'" class="grid gap-4 sm:grid-cols-3">
            <Field>
              <FieldLabel for="image-gen-model">Model</FieldLabel>
              <Input id="image-gen-model" v-model="model" type="text" autocomplete="off" autocorrect="off" autocapitalize="none" spellcheck="false" :placeholder="DEFAULT_MODELS[kind]" @input="clearFeedback" />
              <FieldDescription v-if="kind === 'gemini'">e.g. gemini-2.5-flash-image or imagen-3.0-generate-002</FieldDescription>
              <FieldDescription v-else-if="kind === 'chatgpt-account'">e.g. gpt-image-2.5</FieldDescription>
              <FieldDescription v-else>e.g. gpt-image-1 or dall-e-3</FieldDescription>
            </Field>
            <Field>
              <FieldLabel for="image-gen-size">Default size</FieldLabel>
              <Select :model-value="defaultSize" @update:model-value="(v) => { defaultSize = String(v) as ImageGenSize; clearFeedback() }">
                <SelectTrigger id="image-gen-size" class="w-full"><SelectValue /></SelectTrigger>
                <SelectContent>
                  <SelectGroup>
                    <SelectItem value="auto">Auto</SelectItem>
                    <SelectItem value="1024x1024">Square (1024×1024)</SelectItem>
                    <SelectItem value="1536x1024">Landscape (1536×1024)</SelectItem>
                    <SelectItem value="1024x1536">Portrait (1024×1536)</SelectItem>
                  </SelectGroup>
                </SelectContent>
              </Select>
            </Field>
            <Field>
              <FieldLabel for="image-gen-quality">Default quality</FieldLabel>
              <Select :model-value="defaultQuality" @update:model-value="(v) => { defaultQuality = String(v) as ImageGenQuality; clearFeedback() }">
                <SelectTrigger id="image-gen-quality" class="w-full"><SelectValue /></SelectTrigger>
                <SelectContent>
                  <SelectGroup>
                    <SelectItem value="auto">Auto</SelectItem>
                    <SelectItem value="low">Low</SelectItem>
                    <SelectItem value="medium">Medium</SelectItem>
                    <SelectItem value="high">High</SelectItem>
                  </SelectGroup>
                </SelectContent>
              </Select>
            </Field>
          </div>

          <FieldError v-if="refusal">{{ refusal }}</FieldError>

          <div v-if="kind !== 'off'" data-notice class="flex items-start gap-3 rounded-2xl border border-notice-border bg-notice px-4 py-3 text-sm leading-snug text-notice-foreground">
            <Info class="mt-0.5 size-4 shrink-0 text-notice-strong" aria-hidden="true" />
            <p class="min-w-0">{{ NOTICE[kind] }}</p>
          </div>

          <p
            v-if="testResult"
            data-image-gen-test-result
            role="status"
            :class="testResult.ok ? 'rounded-xl border border-status-success/30 bg-status-success/10 px-3.5 py-2.5 text-sm text-status-success' : 'rounded-xl border border-destructive/40 bg-destructive/10 px-3.5 py-2.5 text-sm text-destructive'"
          >
            <template v-if="testResult.ok">Connected — generated {{ formatBytes(testResult.imageBytes) }} {{ testResult.mediaType }} in {{ testResult.latencyMs }} ms.</template>
            <template v-else>{{ testResult.error || 'Image generation test failed.' }}</template>
          </p>

          <div class="flex flex-wrap items-center gap-2">
            <Button type="submit" class="pointer-coarse:min-h-11" :disabled="busy">Save</Button>
            <Button v-if="kind !== 'off'" type="button" variant="secondary" class="pointer-coarse:min-h-11" :disabled="busy" @click="runTest">{{ testing ? 'Testing…' : 'Test' }}</Button>
            <Button v-if="isEnabled" variant="outline" type="button" class="pointer-coarse:min-h-11" :disabled="busy" @click="turnOff">Turn off</Button>
            <Button variant="ghost" type="button" class="pointer-coarse:min-h-11" :disabled="busy" @click="cancelEdit">Cancel</Button>
          </div>
        </FieldGroup>
      </form>
    </CardContent>
  </Card>
</template>
