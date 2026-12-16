<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import type { VoiceProviderKind, VoiceTestView } from '@/features/voice/voiceApi'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Field, FieldDescription, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import type { ProviderSetting } from '../api'

const props = defineProps<{
  openAiProviders: ProviderSetting[]
  edgeVoicePresets: readonly { readonly id: string; readonly label: string }[]
  ttsDefaultModel: string
  ttsDefaultVoice: string
  ttsKeySet: boolean
  ttsKeyLast4: string | null
  testing: boolean
  testResult: VoiceTestView | null
}>()

const emit = defineEmits<{
  kindChange: [kind: VoiceProviderKind]
  test: []
}>()

const enabled = defineModel<boolean>('enabled', { required: true })
const kind = defineModel<VoiceProviderKind>('kind', { required: true })
const provider = defineModel<string>('provider', { required: true })
const baseUrl = defineModel<string>('baseUrl', { required: true })
const apiKey = defineModel<string>('apiKey', { required: true })
const model = defineModel<string>('model', { required: true })
const voice = defineModel<string>('voice', { required: true })

const CUSTOM_EDGE_VOICE = '__custom__'

const customEdgeMode = ref(false)
const matchesEdgePreset = computed(() => props.edgeVoicePresets.some((p) => p.id === voice.value.trim()))
const showCustomEdgeInput = computed(() => kind.value === 'edge' && (customEdgeMode.value || !matchesEdgePreset.value))
const edgeSelectValue = computed(() => (showCustomEdgeInput.value ? CUSTOM_EDGE_VOICE : voice.value.trim()))

watch(kind, (next) => {
  if (next !== 'edge') customEdgeMode.value = false
})

function onEdgePresetChange(next: string) {
  if (next === CUSTOM_EDGE_VOICE) {
    customEdgeMode.value = true
    return
  }
  customEdgeMode.value = false
  voice.value = next
}
</script>

<template>
  <div class="space-y-3">
    <div class="flex items-center justify-between gap-4 rounded-lg border p-3">
      <div>
        <FieldLabel for="voice-tts-enabled">Text-to-Speech (TTS)</FieldLabel>
        <FieldDescription>Enable Listen playback on assistant messages, Voice Conversation Mode, and /v1/audio/speech.</FieldDescription>
      </div>
      <Checkbox id="voice-tts-enabled" v-model="enabled" />
    </div>

    <div v-if="enabled" class="space-y-4 rounded-lg border p-4">
      <div class="grid gap-4 sm:grid-cols-2">
        <Field>
          <FieldLabel for="voice-tts-kind">TTS service</FieldLabel>
          <Select :model-value="kind" @update:model-value="(v) => emit('kindChange', String(v) as VoiceProviderKind)">
            <SelectTrigger id="voice-tts-kind" class="w-full">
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

        <Field v-if="kind === 'provider'">
          <FieldLabel for="voice-tts-provider">Model provider</FieldLabel>
          <Select v-model="provider">
            <SelectTrigger id="voice-tts-provider" class="w-full">
              <SelectValue placeholder="Select provider" />
            </SelectTrigger>
            <SelectContent>
              <SelectItem v-for="p in openAiProviders" :key="p.name" :value="p.name">
                {{ p.name }}
              </SelectItem>
            </SelectContent>
          </Select>
        </Field>

        <Field v-if="kind === 'edge'">
          <FieldLabel for="voice-edge-preset">Voice</FieldLabel>
          <Select :model-value="edgeSelectValue" @update:model-value="(v) => onEdgePresetChange(String(v))">
            <SelectTrigger id="voice-edge-preset" class="w-full">
              <SelectValue placeholder="Choose a neural voice" />
            </SelectTrigger>
            <SelectContent>
              <SelectItem v-for="preset in edgeVoicePresets" :key="preset.id" :value="preset.id">
                {{ preset.label }}
              </SelectItem>
              <SelectItem :value="CUSTOM_EDGE_VOICE">Custom voice ID</SelectItem>
            </SelectContent>
          </Select>
          <FieldDescription v-if="!showCustomEdgeInput">
            No API key required. Agents can override this under Agents &amp; Models → Agents.
          </FieldDescription>
        </Field>
      </div>

      <Field v-if="showCustomEdgeInput" data-edge-custom-voice>
        <FieldLabel for="voice-tts-voice">Custom Edge voice ID</FieldLabel>
        <Input
          id="voice-tts-voice"
          v-model="voice"
          autocorrect="off"
          autocapitalize="none"
          spellcheck="false"
          placeholder="en-US-AriaNeural"
        />
        <FieldDescription>Enter any Microsoft Edge neural voice ID (for example <code class="font-mono">fr-FR-DeniseNeural</code>).</FieldDescription>
      </Field>

      <div v-if="kind !== 'edge'" class="grid gap-4 sm:grid-cols-2">
        <Field>
          <FieldLabel for="voice-tts-model">TTS model</FieldLabel>
          <Input
            id="voice-tts-model"
            v-model="model"
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            :placeholder="ttsDefaultModel"
          />
        </Field>
        <Field>
          <FieldLabel for="voice-tts-voice">{{ kind === 'elevenlabs' ? 'Voice ID' : 'TTS voice' }}</FieldLabel>
          <Input
            id="voice-tts-voice"
            v-model="voice"
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            :placeholder="ttsDefaultVoice"
          />
        </Field>
      </div>

      <div v-if="kind === 'openai-custom' || kind === 'elevenlabs'" class="grid gap-4 sm:grid-cols-2">
        <Field v-if="kind === 'openai-custom'">
          <FieldLabel for="voice-tts-baseurl">Base URL</FieldLabel>
          <Input
            id="voice-tts-baseurl"
            v-model="baseUrl"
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
            v-model="baseUrl"
            type="url"
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            placeholder="https://api.elevenlabs.io/v1"
          />
        </Field>

        <Field>
          <FieldLabel for="voice-tts-apikey">
            API Key {{ kind === 'openai-custom' ? '(optional)' : '' }}
          </FieldLabel>
          <SecretInput
            id="voice-tts-apikey"
            v-model="apiKey"
            autocomplete="off"
            :placeholder="ttsKeySet ? `Key set${ttsKeyLast4 ? ` (…${ttsKeyLast4})` : ''} — leave blank to keep` : 'Enter API key'"
          />
        </Field>
      </div>

      <div class="flex flex-wrap items-center gap-3">
        <Button id="voice-test-tts" type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" :disabled="testing" @click="emit('test')">
          {{ testing ? 'Testing TTS…' : 'Test TTS' }}
        </Button>
        <span v-if="testResult" data-test-tts-result class="text-xs" :class="testResult.ok ? 'text-status-success' : 'text-destructive'">
          <template v-if="testResult.ok">
            TTS succeeded ({{ testResult.audioBytes ?? 0 }} bytes, {{ testResult.latencyMs }} ms)
          </template>
          <template v-else>
            {{ testResult.error || `HTTP ${testResult.statusCode ?? 'error'}` }}
          </template>
        </span>
      </div>
    </div>
  </div>
</template>
