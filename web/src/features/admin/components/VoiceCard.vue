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
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { listProviderSettings } from '../api'

const DEFAULT_MAX_MB = 25
const STT_DEFAULT_MODELS: Record<VoiceSttKind, string> = {
  browser: '',
  provider: 'whisper-1',
  'openai-custom': 'whisper-1',
  elevenlabs: 'scribe_v1',
}
const TTS_DEFAULT_MODELS: Record<VoiceProviderKind, string> = {
  browser: '',
  provider: 'tts-1',
  'openai-custom': 'tts-1',
  elevenlabs: 'eleven_turbo_v2_5',
  edge: '',
}
const TTS_DEFAULT_VOICES: Record<VoiceProviderKind, string> = {
  browser: '',
  provider: 'alloy',
  'openai-custom': 'alloy',
  elevenlabs: '21m00Tcm4TlvDq8ikWAM',
  edge: 'en-US-AriaNeural',
}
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

const queryClient = useQueryClient()

const voiceQuery = useQuery({ queryKey: keys.voice.admin(), queryFn: getAdminVoice })
const providersQuery = useQuery({ queryKey: keys.providers.all(), queryFn: listProviderSettings })

const openAiProviders = computed(() =>
  (providersQuery.data.value ?? []).filter((p) => p.kind === 'openai-compatible'),
)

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

const sttDefaultModel = computed(() => STT_DEFAULT_MODELS[sttKind.value])
const ttsDefaultModel = computed(() => TTS_DEFAULT_MODELS[ttsKind.value])
const ttsDefaultVoice = computed(() => TTS_DEFAULT_VOICES[ttsKind.value])
const matchedEdgePreset = computed(() =>
  EDGE_VOICE_PRESETS.some((p) => p.id === ttsVoice.value.trim()) ? ttsVoice.value.trim() : '',
)

const maxAudioMb = ref(DEFAULT_MAX_MB)
const usingEnvDefaults = ref(false)

const saving = ref(false)
const testingStt = ref(false)
const testingTts = ref(false)
const sttTestResult = ref<VoiceTestView | null>(null)
const ttsTestResult = ref<VoiceTestView | null>(null)

watch(
  () => voiceQuery.data.value,
  (data) => {
    if (!data) return
    sttEnabled.value = data.sttEnabled
    sttKind.value = data.sttKind ?? 'browser'
    sttProvider.value = data.sttProvider ?? ''
    sttBaseUrl.value = data.sttBaseUrl ?? ''
    sttKeySet.value = data.sttKeySet
    sttKeyLast4.value = data.sttKeyLast4
    sttModel.value = data.sttModel ?? STT_DEFAULT_MODELS[sttKind.value]

    ttsEnabled.value = data.ttsEnabled
    ttsKind.value = data.ttsKind ?? 'edge'
    ttsProvider.value = data.ttsProvider ?? ''
    ttsBaseUrl.value = data.ttsBaseUrl ?? ''
    ttsKeySet.value = data.ttsKeySet
    ttsKeyLast4.value = data.ttsKeyLast4
    ttsModel.value = data.ttsModel ?? TTS_DEFAULT_MODELS[ttsKind.value]
    ttsVoice.value = data.ttsVoice || TTS_DEFAULT_VOICES[ttsKind.value]

    maxAudioMb.value = Math.max(1, Math.round((data.maxAudioBytes || DEFAULT_MAX_MB * 1024 * 1024) / (1024 * 1024)))
    usingEnvDefaults.value = data.usingEnvDefaults
  },
  { immediate: true },
)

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

async function submit() {
  saving.value = true
  try {
    await saveAdminVoice({
      sttEnabled: sttEnabled.value,
      sttKind: sttKind.value,
      sttProvider: sttKind.value === 'provider' ? sttProvider.value || null : null,
      sttBaseUrl: sttKind.value === 'openai-custom' || sttKind.value === 'elevenlabs' ? sttBaseUrl.value.trim() || null : null,
      sttApiKey: sttApiKey.value.trim() || null,
      sttModel: sttModel.value.trim() || STT_DEFAULT_MODELS[sttKind.value],
      ttsEnabled: ttsEnabled.value,
      ttsKind: ttsKind.value,
      ttsProvider: ttsKind.value === 'provider' ? ttsProvider.value || null : null,
      ttsBaseUrl: ttsKind.value === 'openai-custom' || ttsKind.value === 'elevenlabs' ? ttsBaseUrl.value.trim() || null : null,
      ttsApiKey: ttsApiKey.value.trim() || null,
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
    toast.success('Voice settings saved.')
  } catch (err) {
    toast.error(err instanceof ApiError ? err.message : 'Could not save voice settings.')
  } finally {
    saving.value = false
  }
}

async function runTest(mode: 'stt' | 'tts') {
  if (mode === 'stt' && sttKind.value === 'browser') {
    const supported = isBrowserSpeechRecognitionSupported()
    sttTestResult.value = supported
      ? { ok: true, statusCode: 200, latencyMs: 0, audioBytes: null, error: null }
      : {
          ok: false,
          statusCode: null,
          latencyMs: 0,
          audioBytes: null,
          error: 'This browser does not support Web Speech API. Use Chrome, Edge, or Safari, or choose a server STT provider.',
        }
    return
  }

  if (mode === 'stt') {
    testingStt.value = true
    sttTestResult.value = null
  } else {
    testingTts.value = true
    ttsTestResult.value = null
  }

  try {
    const res = await testAdminVoice(
      mode === 'stt'
        ? {
            mode: 'stt',
            kind: sttKind.value,
            provider: sttKind.value === 'provider' ? sttProvider.value || null : null,
            baseUrl: sttKind.value === 'openai-custom' || sttKind.value === 'elevenlabs' ? sttBaseUrl.value.trim() || null : null,
            apiKey: sttApiKey.value.trim() || null,
            model: sttModel.value.trim() || null,
          }
        : {
            mode: 'tts',
            kind: ttsKind.value,
            provider: ttsKind.value === 'provider' ? ttsProvider.value || null : null,
            baseUrl: ttsKind.value === 'openai-custom' || ttsKind.value === 'elevenlabs' ? ttsBaseUrl.value.trim() || null : null,
            apiKey: ttsApiKey.value.trim() || null,
            model: ttsModel.value.trim() || null,
            voice: ttsVoice.value.trim() || null,
          },
    )
    if (mode === 'stt') sttTestResult.value = res
    else ttsTestResult.value = res
  } catch (err) {
    const failed: VoiceTestView = {
      ok: false,
      statusCode: err instanceof ApiError ? err.status : null,
      latencyMs: 0,
      audioBytes: null,
      error: err instanceof ApiError ? err.message : 'Test request failed.',
    }
    if (mode === 'stt') sttTestResult.value = failed
    else ttsTestResult.value = failed
  } finally {
    if (mode === 'stt') testingStt.value = false
    else testingTts.value = false
  }
}
</script>

<template>
  <Card>
    <CardHeader>
      <CardTitle>Voice (speech-to-text &amp; text-to-speech)</CardTitle>
      <CardDescription>
        Configure speech recognition and text-to-speech using browser speech, Edge TTS, local Whisper/Kokoro servers, ElevenLabs, or OpenAI-compatible endpoints.
      </CardDescription>
    </CardHeader>
    <CardContent>
      <div v-if="voiceQuery.isPending.value" class="space-y-3">
        <Skeleton class="h-10 w-full" />
        <Skeleton class="h-10 w-full" />
      </div>
      <form v-else class="space-y-6" @submit.prevent="submit">
        <p v-if="usingEnvDefaults" class="text-xs text-muted-foreground">
          Currently using server environment defaults (<code class="font-mono">Meshstead:Voice</code>). Saving here overrides them for this organization.
        </p>

        <FieldGroup>
          <div class="flex items-center justify-between gap-4 rounded-lg border p-3">
            <div>
              <FieldLabel for="voice-stt-enabled">Speech-to-Text (STT)</FieldLabel>
              <FieldDescription>Enable microphone dictation, voice conversation mode, and channel voice-note transcription.</FieldDescription>
            </div>
            <Checkbox id="voice-stt-enabled" v-model="sttEnabled" />
          </div>

          <div v-if="sttEnabled" class="space-y-4 rounded-lg border p-4">
            <div class="grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel for="voice-stt-kind">STT service</FieldLabel>
                <Select :model-value="sttKind" @update:model-value="(v) => onSttKindChange(v as VoiceSttKind)">
                  <SelectTrigger id="voice-stt-kind">
                    <SelectValue placeholder="Select STT service" />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem value="browser">Browser (built-in, no key)</SelectItem>
                    <SelectItem value="openai-custom">Custom OpenAI-compatible URL</SelectItem>
                    <SelectItem value="elevenlabs">ElevenLabs (Scribe)</SelectItem>
                    <SelectItem value="provider">Model provider</SelectItem>
                  </SelectContent>
                </Select>
              </Field>

              <Field v-if="sttKind === 'provider'">
                <FieldLabel for="voice-stt-provider">Model provider</FieldLabel>
                <Select v-model="sttProvider">
                  <SelectTrigger id="voice-stt-provider">
                    <SelectValue placeholder="Select an OpenAI-compatible provider" />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem v-for="p in openAiProviders" :key="p.name" :value="p.name">
                      {{ p.name }}
                    </SelectItem>
                  </SelectContent>
                </Select>
              </Field>

              <Field v-if="sttKind === 'openai-custom' || sttKind === 'elevenlabs'">
                <FieldLabel for="voice-stt-model">STT model</FieldLabel>
                <Input
                  id="voice-stt-model"
                  v-model="sttModel"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  :placeholder="sttDefaultModel"
                />
              </Field>
            </div>

            <p v-if="sttKind === 'browser'" class="text-xs text-muted-foreground">
              Uses your browser's built-in speech recognition (Chrome, Edge, Safari) with no API key. Choose a server STT provider if you also need Firefox or Telegram/Discord voice-note transcription.
            </p>

            <div v-if="sttKind !== 'browser'" class="grid gap-4 sm:grid-cols-2">
              <Field v-if="sttKind === 'provider'">
                <FieldLabel for="voice-stt-model">STT model</FieldLabel>
                <Input
                  id="voice-stt-model"
                  v-model="sttModel"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  placeholder="whisper-1"
                />
              </Field>

              <Field v-if="sttKind === 'openai-custom'">
                <FieldLabel for="voice-stt-baseurl">Base URL</FieldLabel>
                <Input
                  id="voice-stt-baseurl"
                  v-model="sttBaseUrl"
                  type="url"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  placeholder="http://10.0.0.10:8000/v1"
                />
              </Field>

              <Field v-if="sttKind === 'elevenlabs'">
                <FieldLabel for="voice-stt-baseurl">Base URL (optional)</FieldLabel>
                <Input
                  id="voice-stt-baseurl"
                  v-model="sttBaseUrl"
                  type="url"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  placeholder="https://api.elevenlabs.io/v1"
                />
              </Field>

              <Field v-if="sttKind === 'elevenlabs' || sttKind === 'openai-custom'">
                <FieldLabel for="voice-stt-apikey">
                  API Key {{ sttKind === 'openai-custom' ? '(optional)' : '' }}
                </FieldLabel>
                <SecretInput
                  id="voice-stt-apikey"
                  v-model="sttApiKey"
                  autocomplete="off"
                  :placeholder="sttKeySet ? `Key set${sttKeyLast4 ? ` (…${sttKeyLast4})` : ''} — leave blank to keep` : 'Enter API key'"
                />
              </Field>
            </div>

            <div class="flex flex-wrap items-center gap-3">
              <Button id="voice-test-stt" type="button" variant="outline" size="sm" :disabled="testingStt" @click="runTest('stt')">
                {{ testingStt ? 'Testing STT…' : 'Test STT' }}
              </Button>
              <span v-if="sttTestResult" data-test-stt-result class="text-xs" :class="sttTestResult.ok ? 'text-status-success' : 'text-destructive'">
                <template v-if="sttTestResult.ok">
                  {{ sttKind === 'browser' ? 'Browser Speech Recognition supported' : `STT reachable (${sttTestResult.latencyMs} ms)` }}
                </template>
                <template v-else>
                  {{ sttTestResult.error || `HTTP ${sttTestResult.statusCode ?? 'error'}` }}
                </template>
              </span>
            </div>
          </div>

          <div class="flex items-center justify-between gap-4 rounded-lg border p-3">
            <div>
              <FieldLabel for="voice-tts-enabled">Text-to-Speech (TTS)</FieldLabel>
              <FieldDescription>Enable Listen playback on assistant messages, Voice Conversation Mode, and /v1/audio/speech.</FieldDescription>
            </div>
            <Checkbox id="voice-tts-enabled" v-model="ttsEnabled" />
          </div>

          <div v-if="ttsEnabled" class="space-y-4 rounded-lg border p-4">
            <div class="grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel for="voice-tts-kind">TTS service</FieldLabel>
                <Select :model-value="ttsKind" @update:model-value="(v) => onTtsKindChange(v as VoiceProviderKind)">
                  <SelectTrigger id="voice-tts-kind">
                    <SelectValue placeholder="Select TTS service" />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem value="edge">Edge TTS (built-in, no key)</SelectItem>
                    <SelectItem value="openai-custom">Custom OpenAI-compatible URL</SelectItem>
                    <SelectItem value="elevenlabs">ElevenLabs</SelectItem>
                    <SelectItem value="provider">Model provider</SelectItem>
                  </SelectContent>
                </Select>
              </Field>

              <Field v-if="ttsKind === 'provider'">
                <FieldLabel for="voice-tts-provider">Model provider</FieldLabel>
                <Select v-model="ttsProvider">
                  <SelectTrigger id="voice-tts-provider">
                    <SelectValue placeholder="Select provider" />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem v-for="p in openAiProviders" :key="p.name" :value="p.name">
                      {{ p.name }}
                    </SelectItem>
                  </SelectContent>
                </Select>
              </Field>

              <Field v-if="ttsKind === 'edge'">
                <FieldLabel for="voice-edge-preset">Voice preset</FieldLabel>
                <Select :model-value="matchedEdgePreset" @update:model-value="(v) => { if (v) ttsVoice = String(v) }">
                  <SelectTrigger id="voice-edge-preset">
                    <SelectValue placeholder="Choose a neural voice preset" />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem v-for="preset in EDGE_VOICE_PRESETS" :key="preset.id" :value="preset.id">
                      {{ preset.label }}
                    </SelectItem>
                  </SelectContent>
                </Select>
              </Field>
            </div>

            <Field v-if="ttsKind === 'edge'">
              <FieldLabel for="voice-tts-voice">Edge voice</FieldLabel>
              <Input
                id="voice-tts-voice"
                v-model="ttsVoice"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                placeholder="en-US-AriaNeural"
              />
              <FieldDescription>No API key required. Agents can also set a voice override under Agents, Models &amp; Usage → Agents.</FieldDescription>
            </Field>

            <div v-if="ttsKind !== 'edge'" class="grid gap-4 sm:grid-cols-2">
              <Field>
                <FieldLabel for="voice-tts-model">TTS model</FieldLabel>
                <Input
                  id="voice-tts-model"
                  v-model="ttsModel"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  :placeholder="ttsDefaultModel"
                />
              </Field>
              <Field>
                <FieldLabel for="voice-tts-voice">{{ ttsKind === 'elevenlabs' ? 'Voice ID' : 'TTS voice' }}</FieldLabel>
                <Input
                  id="voice-tts-voice"
                  v-model="ttsVoice"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  :placeholder="ttsDefaultVoice"
                />
              </Field>
            </div>

            <div v-if="ttsKind === 'openai-custom' || ttsKind === 'elevenlabs'" class="grid gap-4 sm:grid-cols-2">
              <Field v-if="ttsKind === 'openai-custom'">
                <FieldLabel for="voice-tts-baseurl">Base URL</FieldLabel>
                <Input
                  id="voice-tts-baseurl"
                  v-model="ttsBaseUrl"
                  type="url"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  placeholder="http://10.0.0.10:8880/v1"
                />
              </Field>
              <Field v-else>
                <FieldLabel for="voice-tts-baseurl">Base URL (optional)</FieldLabel>
                <Input
                  id="voice-tts-baseurl"
                  v-model="ttsBaseUrl"
                  type="url"
                  autocorrect="off"
                  autocapitalize="none"
                  spellcheck="false"
                  placeholder="https://api.elevenlabs.io/v1"
                />
              </Field>

              <Field>
                <FieldLabel for="voice-tts-apikey">
                  API Key {{ ttsKind === 'openai-custom' ? '(optional)' : '' }}
                </FieldLabel>
                <SecretInput
                  id="voice-tts-apikey"
                  v-model="ttsApiKey"
                  autocomplete="off"
                  :placeholder="ttsKeySet ? `Key set${ttsKeyLast4 ? ` (…${ttsKeyLast4})` : ''} — leave blank to keep` : 'Enter API key'"
                />
              </Field>
            </div>

            <div class="flex flex-wrap items-center gap-3">
              <Button id="voice-test-tts" type="button" variant="outline" size="sm" :disabled="testingTts" @click="runTest('tts')">
                {{ testingTts ? 'Testing TTS…' : 'Test TTS' }}
              </Button>
              <span v-if="ttsTestResult" data-test-tts-result class="text-xs" :class="ttsTestResult.ok ? 'text-status-success' : 'text-destructive'">
                <template v-if="ttsTestResult.ok">
                  TTS succeeded ({{ ttsTestResult.audioBytes ?? 0 }} bytes, {{ ttsTestResult.latencyMs }} ms)
                </template>
                <template v-else>
                  {{ ttsTestResult.error || `HTTP ${ttsTestResult.statusCode ?? 'error'}` }}
                </template>
              </span>
            </div>
          </div>

          <Field class="max-w-xs">
            <FieldLabel for="voice-max-mb">Max Audio Upload Size (MB)</FieldLabel>
            <Input id="voice-max-mb" v-model.number="maxAudioMb" type="number" min="1" max="100" />
          </Field>

          <div>
            <Button type="submit" size="lg" :disabled="saving">
              {{ saving ? 'Saving…' : 'Save voice settings' }}
            </Button>
          </div>
        </FieldGroup>
      </form>
    </CardContent>
  </Card>
</template>
