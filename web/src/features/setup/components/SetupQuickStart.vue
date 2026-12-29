<script setup lang="ts">
import { Check, Copy, ExternalLink, KeyRound, Lock, Radar, RefreshCw, Sparkles } from '@lucide/vue'
import { useClipboard, useIntervalFn } from '@vueuse/core'
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, useId, useTemplateRef } from 'vue'
import {
  cancelChatGptSignIn,
  discoverLocalProviders,
  pollChatGptSignIn,
  runOnboardingQuickstart,
  startChatGptSignIn,
  type DiscoveredLocalRuntime,
  type WorkspaceNetworkMode,
} from '@/features/admin/api'
import { openPrivateRoom } from '@/features/chat/api'
import { ApiError } from '@/shared/api/client'
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Spinner } from '@/shared/ui/spinner'
import QuickstartNetworkPolicy from './QuickstartNetworkPolicy.vue'

const emit = defineEmits<{
  done: [roomId: string]
  skip: []
}>()

type QuickstartPresetId = 'anthropic' | 'openai' | 'openrouter' | 'gemini' | 'chatgpt'

type QuickstartPreset = {
  id: QuickstartPresetId
  label: string
  defaultModel: string
  suggestedModels: string[]
  placeholder: string
  isAccount?: boolean
}

const PRESETS: QuickstartPreset[] = [
  {
    id: 'anthropic',
    label: 'Anthropic',
    defaultModel: 'claude-sonnet-4-6',
    suggestedModels: ['claude-sonnet-4-6', 'claude-opus-4-6', 'claude-haiku-4-5'],
    placeholder: 'sk-ant-…',
  },
  {
    id: 'openai',
    label: 'OpenAI',
    defaultModel: 'gpt-5.2',
    suggestedModels: ['gpt-5.2', 'gpt-5-mini', 'gpt-4.1'],
    placeholder: 'sk-…',
  },
  {
    id: 'openrouter',
    label: 'OpenRouter',
    defaultModel: 'anthropic/claude-sonnet-4-6',
    suggestedModels: ['anthropic/claude-sonnet-4-6', 'openai/gpt-5.2', 'google/gemini-2.5-pro'],
    placeholder: 'sk-or-…',
  },
  {
    id: 'gemini',
    label: 'Google Gemini',
    defaultModel: 'gemini-2.5-pro',
    suggestedModels: ['gemini-2.5-pro', 'gemini-2.5-flash'],
    placeholder: 'AIza…',
  },
  {
    id: 'chatgpt',
    label: 'ChatGPT Sign-In',
    defaultModel: 'gpt-5.2',
    suggestedModels: ['gpt-5.2'],
    placeholder: '',
    isAccount: true,
  },
]

const DEFAULT_AGENT_NAME = 'Jules'
const DEFAULT_AGENT_ID = 'jules'

function slugifyAgentId(displayName: string): string {
  let slug = displayName
    .trim()
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '')
  if (!slug) return DEFAULT_AGENT_ID
  if (/^[0-9]/.test(slug)) slug = `a-${slug}`
  slug = slug.slice(0, 32).replace(/-+$/, '')
  return slug.length >= 2 && /^[a-z][a-z0-9-]{1,31}$/.test(slug) ? slug : DEFAULT_AGENT_ID
}

const uid = useId()
const agentNameInputId = `${uid}-agent-name`
const apiKeyInputId = `${uid}-apikey`
const modelInputId = `${uid}-model`

const agentDisplayName = ref(DEFAULT_AGENT_NAME)
const effectiveAgentName = computed(() => agentDisplayName.value.trim() || DEFAULT_AGENT_NAME)
const derivedAgentId = computed(() => slugifyAgentId(effectiveAgentName.value))

const workspaceNetworkMode = ref<WorkspaceNetworkMode>('allowlist')
const workspaceNetworkPresets = ref<string[]>(['packages', 'github'])

const probingLocal = ref(false)
const discoveredRuntimes = shallowRef<DiscoveredLocalRuntime[]>([])
const selectedLocalModels = ref<Record<string, string>>({})

const selectedPresetId = ref<QuickstartPresetId>('anthropic')
const apiKey = ref('')
const model = ref(PRESETS[0]!.defaultModel)
const presetButtonRefs = useTemplateRef<HTMLButtonElement[]>('presetButtonRefs')
const busy = ref(false)
const busyLocalUrl = ref<string | null>(null)
const error = ref('')

// ChatGPT device-code sign-in state
const pendingSignIn = shallowRef<{ signInId: string; userCode: string; verificationUrl: string } | null>(null)
const startingSignIn = ref(false)
const { copy, copied } = useClipboard()

const selectedPreset = computed(() => PRESETS.find((p) => p.id === selectedPresetId.value) ?? PRESETS[0]!)
const isChatGpt = computed(() => selectedPresetId.value === 'chatgpt')
const anyBusy = computed(() => busy.value || busyLocalUrl.value !== null || startingSignIn.value)

function runtimeLabel(kind: DiscoveredLocalRuntime['kind']): string {
  if (kind === 'ollama') return 'Ollama'
  if (kind === 'lmstudio') return 'LM Studio'
  return 'Local runtime'
}

async function probeLocal() {
  if (probingLocal.value) return
  probingLocal.value = true
  try {
    const res = await discoverLocalProviders(null)
    discoveredRuntimes.value = res.runtimes
    const nextModels: Record<string, string> = { ...selectedLocalModels.value }
    for (const rt of res.runtimes) {
      if (!nextModels[rt.baseUrl] && rt.models.length > 0) {
        nextModels[rt.baseUrl] = rt.models[0]!
      }
    }
    selectedLocalModels.value = nextModels
  } catch {
    // Local discovery is best-effort during setup; cloud setup remains immediately usable.
    discoveredRuntimes.value = []
  } finally {
    probingLocal.value = false
  }
}

onMounted(() => {
  void probeLocal()
})

const { pause: stopPolling, resume: startPolling } = useIntervalFn(
  () => {
    void checkChatGptSignIn()
  },
  5000,
  { immediate: false },
)

async function cancelPendingSignIn() {
  stopPolling()
  const p = pendingSignIn.value
  pendingSignIn.value = null
  if (p) {
    await cancelChatGptSignIn('chatgpt', p.signInId).catch(() => undefined)
  }
}

onBeforeUnmount(() => {
  apiKey.value = ''
  void cancelPendingSignIn()
})

function choosePreset(preset: QuickstartPreset) {
  if (preset.id === selectedPresetId.value) return
  if (pendingSignIn.value) void cancelPendingSignIn()
  selectedPresetId.value = preset.id
  apiKey.value = ''
  model.value = preset.defaultModel
  error.value = ''
}

function onPresetKeydown(e: KeyboardEvent, index: number) {
  if (anyBusy.value) return
  let nextIndex: number | null = null
  if (e.key === 'ArrowRight' || e.key === 'ArrowDown') nextIndex = (index + 1) % PRESETS.length
  else if (e.key === 'ArrowLeft' || e.key === 'ArrowUp') nextIndex = (index - 1 + PRESETS.length) % PRESETS.length
  else if (e.key === 'Home') nextIndex = 0
  else if (e.key === 'End') nextIndex = PRESETS.length - 1
  if (nextIndex === null) return
  e.preventDefault()
  const nextPreset = PRESETS[nextIndex]
  if (!nextPreset) return
  choosePreset(nextPreset)
  presetButtonRefs.value?.[nextIndex]?.focus()
}

function setLocalModel(baseUrl: string, value: string) {
  selectedLocalModels.value = { ...selectedLocalModels.value, [baseUrl]: value }
}

async function openStarterChat(agentId: string) {
  const { roomId } = await openPrivateRoom(agentId)
  emit('done', roomId)
}

async function useLocalRuntime(rt: DiscoveredLocalRuntime) {
  if (anyBusy.value) return
  const chosenModel = (selectedLocalModels.value[rt.baseUrl] ?? rt.models[0] ?? '').trim()
  if (!chosenModel) {
    error.value = 'Enter or select a model name for this local runtime.'
    return
  }
  error.value = ''
  busyLocalUrl.value = rt.baseUrl
  try {
    const outcome = await runOnboardingQuickstart({
      presetId: rt.kind,
      providerName: rt.suggestedSlug,
      baseUrl: rt.baseUrl,
      model: chosenModel,
      agentId: derivedAgentId.value,
      agentDisplayName: effectiveAgentName.value,
      workspaceNetworkMode: workspaceNetworkMode.value,
      workspaceNetworkPresets: workspaceNetworkMode.value === 'allowlist' ? [...workspaceNetworkPresets.value] : undefined,
    })
    await openStarterChat(outcome.agentId)
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : 'Could not connect to the local runtime.'
  } finally {
    busyLocalUrl.value = null
  }
}

async function submitCloudPreset() {
  if (anyBusy.value || isChatGpt.value) return
  const key = apiKey.value.trim()
  if (!key) {
    error.value = `Paste your ${selectedPreset.value.label} API key to continue.`
    return
  }
  error.value = ''
  busy.value = true
  try {
    const outcome = await runOnboardingQuickstart({
      presetId: selectedPreset.value.id,
      apiKey: key,
      model: model.value.trim() || selectedPreset.value.defaultModel,
      agentId: derivedAgentId.value,
      agentDisplayName: effectiveAgentName.value,
      workspaceNetworkMode: workspaceNetworkMode.value,
      workspaceNetworkPresets: workspaceNetworkMode.value === 'allowlist' ? [...workspaceNetworkPresets.value] : undefined,
    })
    apiKey.value = ''
    await openStarterChat(outcome.agentId)
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : 'Could not verify and connect this provider.'
  } finally {
    busy.value = false
  }
}

async function beginChatGptSignIn() {
  if (anyBusy.value) return
  error.value = ''
  startingSignIn.value = true
  try {
    const started = await startChatGptSignIn('chatgpt', true)
    pendingSignIn.value = {
      signInId: started.signInId,
      userCode: started.userCode,
      verificationUrl: started.verificationUrl,
    }
    startPolling()
  } catch (e) {
    error.value = e instanceof ApiError ? e.message : 'Could not start ChatGPT sign-in.'
  } finally {
    startingSignIn.value = false
  }
}

async function checkChatGptSignIn() {
  const p = pendingSignIn.value
  if (!p || busy.value) return
  try {
    const state = await pollChatGptSignIn('chatgpt', p.signInId)
    if (pendingSignIn.value !== p) return
    if (state.state === 'waiting') return
    stopPolling()
    pendingSignIn.value = null
    if (state.state === 'expired') {
      error.value = 'The sign-in code expired. Start again to get a fresh code.'
      return
    }
    if (state.state === 'refused') {
      error.value = state.title ?? 'The ChatGPT sign-in was refused.'
      return
    }
    busy.value = true
    try {
      const outcome = await runOnboardingQuickstart({
        presetId: 'chatgpt',
        providerName: 'chatgpt',
        agentId: derivedAgentId.value,
        agentDisplayName: effectiveAgentName.value,
        workspaceNetworkMode: workspaceNetworkMode.value,
        workspaceNetworkPresets: workspaceNetworkMode.value === 'allowlist' ? [...workspaceNetworkPresets.value] : undefined,
      })
      await openStarterChat(outcome.agentId)
    } finally {
      busy.value = false
    }
  } catch (e) {
    if (pendingSignIn.value !== p) return
    stopPolling()
    pendingSignIn.value = null
    error.value = e instanceof ApiError ? e.message : 'ChatGPT sign-in failed.'
  }
}

async function onSkip() {
  if (pendingSignIn.value) await cancelPendingSignIn()
  emit('skip')
}
</script>

<template>
  <div data-setup-quickstart class="flex flex-col gap-5">
    <div class="flex flex-col gap-2">
      <div class="flex items-center gap-2 text-xs font-semibold uppercase tracking-wide text-primary">
        <Sparkles class="size-3.5" aria-hidden="true" />
        <span>60-second quick start</span>
      </div>
      <h1 class="font-serif text-[2rem] leading-tight font-semibold tracking-[-0.015em]">
        Connect your first AI
      </h1>
      <p class="text-sm leading-relaxed text-muted-foreground">
        Pick a local runtime or paste one API key. Meshstead will verify it, wire up
        <strong class="font-semibold text-foreground">{{ effectiveAgentName }}</strong>, and drop you straight into chat.
      </p>
    </div>

    <!-- Custom starter agent name -->
    <div class="rounded-2xl border border-border bg-muted/25 p-3.5">
      <Field>
        <div class="flex items-center justify-between gap-2">
          <FieldLabel :for="agentNameInputId">Name your first agent</FieldLabel>
          <Badge
            variant="secondary"
            data-quickstart-agent-slug
            class="shrink-0 font-mono text-xs font-normal text-muted-foreground"
          >
            @{{ derivedAgentId }}
          </Badge>
        </div>
        <Input
          :id="agentNameInputId"
          v-model="agentDisplayName"
          data-quickstart-agent-name
          type="text"
          maxlength="100"
          :placeholder="DEFAULT_AGENT_NAME"
          autocomplete="off"
          class="min-h-11"
          :disabled="anyBusy"
        />
        <FieldDescription class="text-xs">
          Your everyday assistant and workspace setup guide. You can rename or add more agents anytime.
        </FieldDescription>
      </Field>
    </div>

    <QuickstartNetworkPolicy
      v-model:mode="workspaceNetworkMode"
      v-model:presets="workspaceNetworkPresets"
      :disabled="anyBusy"
    />

    <Alert v-if="error" variant="destructive" data-quickstart-error>
      <AlertDescription>{{ error }}</AlertDescription>
    </Alert>

    <!-- Local runtime auto-discovery -->
    <div
      v-if="probingLocal"
      data-quickstart-probing
      class="flex items-center gap-2.5 rounded-2xl border border-border/70 bg-muted/35 px-3.5 py-2.5 text-xs text-muted-foreground"
    >
      <Spinner class="size-3.5 shrink-0" />
      <span>Checking for local Ollama or LM Studio…</span>
    </div>

    <section
      v-else-if="discoveredRuntimes.length > 0"
      data-quickstart-local-section
      aria-label="Detected local AI runtimes"
      class="flex flex-col gap-2.5 rounded-2xl border border-status-success/35 bg-status-success/5 p-3.5"
    >
      <div class="flex items-center justify-between gap-2">
        <div class="flex items-center gap-2 text-xs font-semibold text-status-success">
          <Radar class="size-4 shrink-0" aria-hidden="true" />
          <span>Local AI detected · API key optional</span>
        </div>
        <button
          type="button"
          class="inline-flex min-h-8 items-center gap-1 rounded-lg px-2 text-xs text-muted-foreground transition-colors hover:bg-muted hover:text-foreground"
          :disabled="probingLocal || anyBusy"
          @click="probeLocal"
        >
          <RefreshCw class="size-3" aria-hidden="true" />
          <span>Rescan</span>
        </button>
      </div>

      <ul class="flex flex-col gap-2">
        <li
          v-for="rt in discoveredRuntimes"
          :key="rt.baseUrl"
          :data-quickstart-local-runtime="rt.kind"
          class="flex flex-col gap-2.5 rounded-xl border border-border bg-card p-3"
        >
          <div class="flex flex-wrap items-center justify-between gap-1.5">
            <span class="text-sm font-semibold text-foreground">{{ runtimeLabel(rt.kind) }}</span>
            <Badge variant="outline" class="font-mono text-[11px] font-normal text-muted-foreground">
              {{ rt.baseUrl }}
            </Badge>
          </div>

          <div v-if="rt.models.length > 1" class="flex flex-col gap-1">
            <label :for="`${uid}-local-model-${rt.suggestedSlug}`" class="text-xs font-medium text-muted-foreground">
              Model
            </label>
            <Select
              :model-value="selectedLocalModels[rt.baseUrl] ?? rt.models[0]"
              @update:model-value="(v) => setLocalModel(rt.baseUrl, String(v))"
            >
              <SelectTrigger
                :id="`${uid}-local-model-${rt.suggestedSlug}`"
                data-quickstart-local-model
                class="min-h-10 w-full font-mono text-xs"
              >
                <SelectValue />
              </SelectTrigger>
              <SelectContent>
                <SelectItem v-for="m in rt.models" :key="m" :value="m" class="font-mono text-xs">
                  {{ m }}
                </SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div v-else-if="rt.models.length === 1" class="text-xs text-muted-foreground">
            Model: <code class="rounded bg-muted px-1.5 py-0.5 font-mono text-foreground">{{ rt.models[0] }}</code>
          </div>
          <Input
            v-else
            :model-value="selectedLocalModels[rt.baseUrl] ?? ''"
            :aria-label="`${runtimeLabel(rt.kind)} model name`"
            data-quickstart-local-model
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            placeholder="Model name (e.g. qwen2.5:14b)"
            class="font-mono text-xs"
            @update:model-value="setLocalModel(rt.baseUrl, String($event))"
          />

          <Button
            type="button"
            size="default"
            data-quickstart-local-use
            class="min-h-11 w-full"
            :disabled="anyBusy"
            @click="useLocalRuntime(rt)"
          >
            <Spinner v-if="busyLocalUrl === rt.baseUrl" data-icon="inline-start" />
            {{ busyLocalUrl === rt.baseUrl ? 'Connecting…' : `Start with ${runtimeLabel(rt.kind)}` }}
          </Button>
        </li>
      </ul>
    </section>

    <!-- Cloud API key / ChatGPT Sign-In -->
    <div class="flex flex-col gap-3.5">
      <div class="grid grid-cols-2 gap-2" role="radiogroup" aria-label="Choose a cloud provider">
        <button
          v-for="(preset, idx) in PRESETS"
          :key="preset.id"
          ref="presetButtonRefs"
          type="button"
          role="radio"
          :aria-checked="selectedPresetId === preset.id"
          :tabindex="selectedPresetId === preset.id ? 0 : -1"
          :data-quickstart-preset="preset.id"
          :class="[
            'flex min-h-11 items-center justify-center gap-1.5 rounded-xl border px-3 py-2 text-sm font-medium transition-colors',
            preset.isAccount ? 'col-span-2' : '',
            selectedPresetId === preset.id
              ? 'border-primary bg-primary/10 text-primary'
              : 'border-border bg-background text-foreground hover:bg-muted/50',
          ]"
          :disabled="anyBusy"
          @click="choosePreset(preset)"
          @keydown="onPresetKeydown($event, idx)"
        >
          <KeyRound v-if="!preset.isAccount" class="size-3.5 shrink-0 opacity-75" aria-hidden="true" />
          <span>{{ preset.label }}</span>
        </button>
      </div>

      <!-- ChatGPT Device Code Sign-In -->
      <div v-if="isChatGpt" data-quickstart-chatgpt class="flex flex-col gap-3 rounded-2xl border border-border bg-muted/25 p-4">
        <template v-if="pendingSignIn">
          <p class="text-xs text-muted-foreground">
            Enter this one-time code on OpenAI to link your ChatGPT account:
          </p>
          <div class="flex items-center justify-between gap-2 rounded-xl border border-border bg-card px-3.5 py-2.5">
            <code data-quickstart-chatgpt-code class="font-mono text-lg font-semibold tracking-widest text-foreground">
              {{ pendingSignIn.userCode }}
            </code>
            <Button
              type="button"
              variant="outline"
              size="sm"
              class="min-h-9 gap-1.5"
              @click="copy(pendingSignIn.userCode)"
            >
              <Check v-if="copied" class="size-3.5 text-status-success" />
              <Copy v-else class="size-3.5" />
              <span>{{ copied ? 'Copied' : 'Copy' }}</span>
            </Button>
          </div>
          <div class="flex flex-wrap items-center justify-between gap-2">
            <a
              :href="pendingSignIn.verificationUrl"
              target="_blank"
              rel="noopener noreferrer"
              class="inline-flex min-h-10 items-center gap-1.5 text-sm font-medium text-primary underline underline-offset-2"
            >
              <span>Open verification page</span>
              <ExternalLink class="size-3.5" aria-hidden="true" />
            </a>
            <Button type="button" variant="ghost" size="sm" class="min-h-10" @click="cancelPendingSignIn">
              Cancel
            </Button>
          </div>
          <p class="flex items-center gap-2 text-xs text-muted-foreground">
            <Spinner class="size-3 shrink-0" />
            <span>Waiting for approval… Meshstead will continue automatically once approved.</span>
          </p>
        </template>
        <template v-else>
          <p class="text-xs leading-relaxed text-muted-foreground">
            Use your existing ChatGPT Plus or Pro subscription without an API key.
          </p>
          <Button
            type="button"
            size="lg"
            data-quickstart-chatgpt-start
            class="min-h-11 w-full"
            :disabled="anyBusy"
            @click="beginChatGptSignIn"
          >
            <Spinner v-if="startingSignIn || busy" data-icon="inline-start" />
            {{ busy ? `Wiring ${effectiveAgentName}…` : startingSignIn ? 'Starting sign-in…' : 'Sign in with ChatGPT' }}
          </Button>
        </template>
      </div>

      <!-- Cloud API Key form -->
      <form v-else data-quickstart-cloud-form class="flex flex-col gap-3.5" @submit.prevent="submitCloudPreset">
        <FieldGroup class="gap-3">
          <Field>
            <FieldLabel :for="apiKeyInputId">{{ selectedPreset.label }} API key</FieldLabel>
            <SecretInput
              :id="apiKeyInputId"
              v-model="apiKey"
              data-quickstart-apikey
              :placeholder="selectedPreset.placeholder"
              autocomplete="off"
              show-label="Show API key"
              hide-label="Hide API key"
              class="font-mono text-sm"
              required
            />
            <FieldDescription class="flex items-center gap-1.5 text-xs">
              <Lock class="size-3 shrink-0" aria-hidden="true" />
              <span>Verified directly on your server and encrypted at rest.</span>
            </FieldDescription>
          </Field>

          <Field>
            <FieldLabel :for="modelInputId">Starter model</FieldLabel>
            <Input
              :id="modelInputId"
              v-model="model"
              :list="`${modelInputId}-suggestions`"
              data-quickstart-model
              autocorrect="off"
              autocapitalize="none"
              spellcheck="false"
              class="font-mono text-xs"
              :placeholder="selectedPreset.defaultModel"
            />
            <datalist :id="`${modelInputId}-suggestions`">
              <option v-for="suggested in selectedPreset.suggestedModels" :key="suggested" :value="suggested" />
            </datalist>
            <div v-if="selectedPreset.suggestedModels.length > 1" class="flex flex-wrap gap-1.5 pt-0.5">
              <button
                v-for="suggested in selectedPreset.suggestedModels"
                :key="suggested"
                type="button"
                data-quickstart-model-suggestion
                :class="[
                  'inline-flex min-h-7 items-center rounded-md border px-2 py-0.5 font-mono text-[11px] transition-colors pointer-coarse:min-h-11',
                  model === suggested
                    ? 'border-primary bg-primary/10 text-primary'
                    : 'border-border bg-background text-muted-foreground hover:bg-muted/60 hover:text-foreground',
                ]"
                @click="model = suggested"
              >
                {{ suggested }}
              </button>
            </div>
          </Field>
        </FieldGroup>

        <Button type="submit" size="lg" data-quickstart-submit class="min-h-11 w-full" :disabled="anyBusy">
          <Spinner v-if="busy" data-icon="inline-start" />
          {{ busy ? 'Testing & connecting…' : `Connect & start chatting with ${effectiveAgentName}` }}
        </Button>
      </form>
    </div>

    <div class="flex justify-center pt-1">
      <Button
        type="button"
        variant="ghost"
        size="sm"
        data-quickstart-skip
        class="min-h-11 text-muted-foreground"
        :disabled="busy || busyLocalUrl !== null"
        @click="onSkip"
      >
        Skip for now
      </Button>
    </div>
  </div>
</template>
