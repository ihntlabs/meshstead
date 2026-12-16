<script setup lang="ts">
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { isBrowserSpeechRecognitionSupported } from '@/features/voice/browserStt'
import {
  getAdminVoice,
  saveAdminVoice,
  testAdminVoice,
  type VoiceProviderKind,
  type VoiceSttKind,
  type VoiceTestView,
} from '@/features/voice/voiceApi'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Field, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import { listProviderSettings } from '../api'
import VoiceSttSection from './VoiceSttSection.vue'
import VoiceTtsSection from './VoiceTtsSection.vue'

const EDGE_VOICE_PRESETS = [
  { id: 'en-US-AriaNeural', label: 'Aria (US Female)' },
  { id: 'en-US-AvaNeural', label: 'Ava (US Female)' },
  { id: 'en-US-JennyNeural', label: 'Jenny (US Female)' },
  { id: 'en-US-AndrewNeural', label: 'Andrew (US Male)' },
  { id: 'en-US-GuyNeural', label: 'Guy (US Male)' },
  { id: 'en-US-BrianNeural', label: 'Brian (US Male)' },
  { id: 'en-GB-SoniaNeural', label: 'Sonia (UK Female)' },
  { id: 'en-GB-RyanNeural', label: 'Ryan (UK Male)' },
] as const

const DEFAULT_MAX_MB = 25
const STT_DEFAULT_MODELS: Record<VoiceSttKind, string> = { browser: '', provider: 'whisper-1', 'openai-custom': 'whisper-1', elevenlabs: 'scribe_v1' }
const TTS_DEFAULT_MODELS: Record<VoiceProviderKind, string> = { browser: '', provider: 'tts-1', 'openai-custom': 'tts-1', elevenlabs: 'eleven_turbo_v2_5', edge: '' }
const TTS_DEFAULT_VOICES: Record<VoiceProviderKind, string> = { browser: '', provider: 'alloy', 'openai-custom': 'alloy', elevenlabs: '21m00Tcm4TlvDq8ikWAM', edge: 'en-US-AriaNeural' }
const STT_LABELS: Record<VoiceSttKind, string> = { browser: 'Browser', provider: 'Provider', 'openai-custom': 'Custom', elevenlabs: 'ElevenLabs' }
const TTS_LABELS: Record<VoiceProviderKind, string> = { browser: 'Browser', edge: 'Edge TTS', provider: 'Provider', 'openai-custom': 'Custom', elevenlabs: 'ElevenLabs' }

const queryClient = useQueryClient()
const voiceQuery = useQuery({ queryKey: keys.voice.admin(), queryFn: getAdminVoice })
const providersQuery = useQuery({ queryKey: keys.providers.all(), queryFn: listProviderSettings })

const view = computed(() => voiceQuery.data.value)
const isEnabled = computed(() => Boolean(view.value?.sttEnabled || view.value?.ttsEnabled))
const openAiProviders = computed(() => (providersQuery.data.value ?? []).filter((p) => p.kind === 'openai-compatible'))

const expanded = ref(false)
const sttEnabled = ref(false)
const sttKind = ref<VoiceSttKind>('browser')
const sttProvider = ref('')
const sttBaseUrl = ref('')
const sttApiKey = ref('')
const sttKeySet = ref(false)
const sttKeyLast4 = ref<string | null>(null)
const sttModel = ref('')

const ttsEnabled = ref(false)
const ttsKind = ref<VoiceProviderKind>('edge')
const ttsProvider = ref('')
const ttsBaseUrl = ref('')
const ttsApiKey = ref('')
const ttsKeySet = ref(false)
const ttsKeyLast4 = ref<string | null>(null)
const ttsModel = ref('')
const ttsVoice = ref('en-US-AriaNeural')

const maxAudioMb = ref(DEFAULT_MAX_MB)
const usingEnvDefaults = ref(false)
const saving = ref(false)
const testingStt = ref(false)
const testingTts = ref(false)
const sttTestResult = ref<VoiceTestView | null>(null)
const ttsTestResult = ref<VoiceTestView | null>(null)

const sttDefaultModel = computed(() => STT_DEFAULT_MODELS[sttKind.value])
const ttsDefaultModel = computed(() => TTS_DEFAULT_MODELS[ttsKind.value])
const ttsDefaultVoice = computed(() => TTS_DEFAULT_VOICES[ttsKind.value])

function follow() {
  const data = view.value
  if (!data) return
  sttEnabled.value = data.sttEnabled
  sttKind.value = data.sttKind ?? 'browser'
  sttProvider.value = data.sttProvider ?? ''
  sttBaseUrl.value = data.sttBaseUrl ?? ''
  sttApiKey.value = ''
  sttKeySet.value = data.sttKeySet
  sttKeyLast4.value = data.sttKeyLast4
  sttModel.value = data.sttModel ?? STT_DEFAULT_MODELS[sttKind.value]
  ttsEnabled.value = data.ttsEnabled
  ttsKind.value = data.ttsKind ?? 'edge'
  ttsProvider.value = data.ttsProvider ?? ''
  ttsBaseUrl.value = data.ttsBaseUrl ?? ''
  ttsApiKey.value = ''
  ttsKeySet.value = data.ttsKeySet
  ttsKeyLast4.value = data.ttsKeyLast4
  ttsModel.value = data.ttsModel ?? TTS_DEFAULT_MODELS[ttsKind.value]
  ttsVoice.value = data.ttsVoice || TTS_DEFAULT_VOICES[ttsKind.value]
  maxAudioMb.value = Math.max(1, Math.round((data.maxAudioBytes || DEFAULT_MAX_MB * 1024 * 1024) / (1024 * 1024)))
  usingEnvDefaults.value = data.usingEnvDefaults
}
watch(view, () => follow(), { immediate: true })

const summaryLine = computed(() => {
  const v = view.value
  if (!v || (!v.sttEnabled && !v.ttsEnabled)) return 'Speech recognition and text-to-speech. Disabled until configured.'
  const sttPart = v.sttEnabled
    ? `STT: ${v.sttKind === 'provider' && v.sttProvider ? v.sttProvider : STT_LABELS[v.sttKind ?? 'browser']}${v.sttModel ? ` (${v.sttModel})` : ''}`
    : 'STT: Off'
  const ttsKindResolved = v.ttsKind ?? 'edge'
  const voiceHint = (ttsKindResolved === 'edge' ? EDGE_VOICE_PRESETS.find((p) => p.id === v.ttsVoice)?.label : null) ?? v.ttsVoice
  const ttsPart = v.ttsEnabled
    ? `TTS: ${ttsKindResolved === 'provider' && v.ttsProvider ? v.ttsProvider : TTS_LABELS[ttsKindResolved]}${voiceHint ? ` (${voiceHint})` : ''}`
    : 'TTS: Off'
  return `${sttPart} · ${ttsPart}`
})

const loadError = computed(() =>
  voiceQuery.error.value ? (voiceQuery.error.value instanceof ApiError ? voiceQuery.error.value.message : 'Could not load voice settings.') : null,
)

function cancelEdit() {
  follow()
  sttTestResult.value = null
  ttsTestResult.value = null
  expanded.value = false
}

function toggleExpanded() {
  if (expanded.value) cancelEdit()
  else {
    follow()
    sttTestResult.value = null
    ttsTestResult.value = null
    expanded.value = true
  }
}

function onSttKindChange(next: VoiceSttKind) {
  const prevDefault = STT_DEFAULT_MODELS[sttKind.value]
  sttKind.value = next
  sttTestResult.value = null
  if (!sttModel.value.trim() || sttModel.value.trim() === prevDefault || Object.values(STT_DEFAULT_MODELS).includes(sttModel.value.trim())) {
    sttModel.value = STT_DEFAULT_MODELS[next]
  }
}

function onTtsKindChange(next: VoiceProviderKind) {
  const prevDefaultModel = TTS_DEFAULT_MODELS[ttsKind.value]
  const prevDefaultVoice = TTS_DEFAULT_VOICES[ttsKind.value]
  ttsKind.value = next
  ttsTestResult.value = null
  if (!ttsModel.value.trim() || ttsModel.value.trim() === prevDefaultModel || Object.values(TTS_DEFAULT_MODELS).includes(ttsModel.value.trim())) {
    ttsModel.value = TTS_DEFAULT_MODELS[next]
  }
  if (!ttsVoice.value.trim() || ttsVoice.value.trim() === prevDefaultVoice || Object.values(TTS_DEFAULT_VOICES).includes(ttsVoice.value.trim())) {
    ttsVoice.value = TTS_DEFAULT_VOICES[next]
  }
}

async function persistVoice(overrideDisable = false) {
  saving.value = true
  try {
    await saveAdminVoice({
      sttEnabled: overrideDisable ? false : sttEnabled.value,
      sttKind: sttKind.value,
      sttProvider: sttKind.value === 'provider' ? sttProvider.value || null : null,
      sttBaseUrl: sttKind.value === 'openai-custom' || sttKind.value === 'elevenlabs' ? sttBaseUrl.value.trim() || null : null,
      sttApiKey: overrideDisable ? null : sttApiKey.value.trim() || null,
      sttModel: sttModel.value.trim() || STT_DEFAULT_MODELS[sttKind.value],
      ttsEnabled: overrideDisable ? false : ttsEnabled.value,
      ttsKind: ttsKind.value,
      ttsProvider: ttsKind.value === 'provider' ? ttsProvider.value || null : null,
      ttsBaseUrl: ttsKind.value === 'openai-custom' || ttsKind.value === 'elevenlabs' ? ttsBaseUrl.value.trim() || null : null,
      ttsApiKey: overrideDisable ? null : ttsApiKey.value.trim() || null,
      ttsModel: ttsModel.value.trim() || TTS_DEFAULT_MODELS[ttsKind.value],
      ttsVoice: ttsVoice.value.trim() || TTS_DEFAULT_VOICES[ttsKind.value],
      maxAudioBytes: Math.max(1, Math.round(maxAudioMb.value || DEFAULT_MAX_MB)) * 1024 * 1024,
    })
    sttApiKey.value = ''
    ttsApiKey.value = ''
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: keys.voice.admin() }),
      queryClient.invalidateQueries({ queryKey: keys.voice.status() }),
    ])
    expanded.value = false
    toast.success(overrideDisable ? 'Voice turned off.' : 'Voice settings saved.')
  } catch (err) {
    toast.error(err instanceof ApiError ? err.message : 'Could not save voice settings.')
  } finally {
    saving.value = false
  }
}

async function runTest(mode: 'stt' | 'tts') {
  if (mode === 'stt' && sttKind.value === 'browser') {
    sttTestResult.value = isBrowserSpeechRecognitionSupported()
      ? { ok: true, statusCode: 200, latencyMs: 0, audioBytes: null, error: null }
      : { ok: false, statusCode: null, latencyMs: 0, audioBytes: null, error: 'This browser does not support Web Speech API. Use Chrome, Edge, or Safari, or choose a server STT provider.' }
    return
  }
  if (mode === 'stt') { testingStt.value = true; sttTestResult.value = null }
  else { testingTts.value = true; ttsTestResult.value = null }
  try {
    const res = await testAdminVoice(
      mode === 'stt'
        ? { mode: 'stt', kind: sttKind.value, provider: sttKind.value === 'provider' ? sttProvider.value || null : null, baseUrl: sttKind.value === 'openai-custom' || sttKind.value === 'elevenlabs' ? sttBaseUrl.value.trim() || null : null, apiKey: sttApiKey.value.trim() || null, model: sttModel.value.trim() || null }
        : { mode: 'tts', kind: ttsKind.value, provider: ttsKind.value === 'provider' ? ttsProvider.value || null : null, baseUrl: ttsKind.value === 'openai-custom' || ttsKind.value === 'elevenlabs' ? ttsBaseUrl.value.trim() || null : null, apiKey: ttsApiKey.value.trim() || null, model: ttsModel.value.trim() || null, voice: ttsVoice.value.trim() || null },
    )
    if (mode === 'stt') sttTestResult.value = res
    else ttsTestResult.value = res
  } catch (err) {
    const failed: VoiceTestView = { ok: false, statusCode: err instanceof ApiError ? err.status : null, latencyMs: 0, audioBytes: null, error: err instanceof ApiError ? err.message : 'Test request failed.' }
    if (mode === 'stt') sttTestResult.value = failed
    else ttsTestResult.value = failed
  } finally {
    if (mode === 'stt') testingStt.value = false
    else testingTts.value = false
  }
}
</script>

<template>
  <Card data-capability-card="voice">
    <CardHeader class="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
      <div class="min-w-0 space-y-1">
        <div class="flex flex-wrap items-center gap-2">
          <CardTitle>Voice (speech-to-text &amp; text-to-speech)</CardTitle>
          <Badge v-if="view" data-capability-status :variant="isEnabled ? 'default' : 'secondary'">
            {{ isEnabled ? 'Enabled' : 'Off' }}
          </Badge>
        </div>
        <CardDescription data-capability-summary>{{ summaryLine }}</CardDescription>
      </div>
      <div v-if="view && !loadError" class="flex shrink-0 flex-wrap items-center gap-2">
        <Button v-if="isEnabled" type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" :disabled="saving" @click="persistVoice(true)">Turn off</Button>
        <Button type="button" :variant="expanded ? 'secondary' : 'outline'" size="sm" data-capability-configure class="pointer-coarse:min-h-11" :aria-expanded="expanded" :disabled="saving" @click="toggleExpanded">
          {{ expanded ? 'Close' : isEnabled ? 'Edit' : 'Configure' }}
        </Button>
      </div>
    </CardHeader>

    <CardContent v-if="voiceQuery.isPending.value || loadError || expanded" :class="expanded && !voiceQuery.isPending.value && !loadError ? 'border-t pt-5' : undefined">
      <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ loadError }}</p>
      <div v-else-if="voiceQuery.isPending.value" class="space-y-3" aria-busy="true">
        <Skeleton class="h-10 w-full rounded-lg" />
      </div>
      <form v-else class="space-y-5" @submit.prevent="persistVoice(false)">
        <p v-if="usingEnvDefaults" class="text-xs text-muted-foreground">
          Currently using server environment defaults (<code class="font-mono">Meshstead:Voice</code>). Saving here overrides them for this organization.
        </p>

        <FieldGroup>
          <VoiceSttSection
            v-model:enabled="sttEnabled"
            v-model:kind="sttKind"
            v-model:provider="sttProvider"
            v-model:base-url="sttBaseUrl"
            v-model:api-key="sttApiKey"
            v-model:model="sttModel"
            :open-ai-providers="openAiProviders"
            :stt-default-model="sttDefaultModel"
            :stt-key-set="sttKeySet"
            :stt-key-last4="sttKeyLast4"
            :testing="testingStt"
            :test-result="sttTestResult"
            @kind-change="onSttKindChange"
            @test="runTest('stt')"
          />

          <VoiceTtsSection
            v-model:enabled="ttsEnabled"
            v-model:kind="ttsKind"
            v-model:provider="ttsProvider"
            v-model:base-url="ttsBaseUrl"
            v-model:api-key="ttsApiKey"
            v-model:model="ttsModel"
            v-model:voice="ttsVoice"
            :open-ai-providers="openAiProviders"
            :edge-voice-presets="EDGE_VOICE_PRESETS"
            :tts-default-model="ttsDefaultModel"
            :tts-default-voice="ttsDefaultVoice"
            :tts-key-set="ttsKeySet"
            :tts-key-last4="ttsKeyLast4"
            :testing="testingTts"
            :test-result="ttsTestResult"
            @kind-change="onTtsKindChange"
            @test="runTest('tts')"
          />

          <details data-voice-advanced class="rounded-xl border border-border/80 bg-muted/20 px-4 py-3">
            <summary class="cursor-pointer select-none text-sm font-medium text-foreground">Advanced voice options</summary>
            <div class="mt-3">
              <Field class="max-w-xs">
                <FieldLabel for="voice-max-mb">Max Audio Upload Size (MB)</FieldLabel>
                <Input id="voice-max-mb" v-model.number="maxAudioMb" type="number" min="1" max="100" />
              </Field>
            </div>
          </details>

          <div class="flex flex-wrap items-center gap-2">
            <Button type="submit" class="pointer-coarse:min-h-11" :disabled="saving">{{ saving ? 'Saving…' : 'Save voice settings' }}</Button>
            <Button v-if="isEnabled" type="button" variant="outline" class="pointer-coarse:min-h-11" :disabled="saving" @click="persistVoice(true)">Turn off</Button>
            <Button type="button" variant="ghost" class="pointer-coarse:min-h-11" :disabled="saving" @click="cancelEdit">Cancel</Button>
          </div>
        </FieldGroup>
      </form>
    </CardContent>
  </Card>
</template>
