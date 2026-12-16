<script setup lang="ts">
import type { VoiceSttKind, VoiceTestView } from '@/features/voice/voiceApi'
import { Button } from '@/shared/ui/button'
import { Checkbox } from '@/shared/ui/checkbox'
import { Field, FieldDescription, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import type { ProviderSetting } from '../api'

defineProps<{
  openAiProviders: ProviderSetting[]
  sttDefaultModel: string
  sttKeySet: boolean
  sttKeyLast4: string | null
  testing: boolean
  testResult: VoiceTestView | null
}>()

const emit = defineEmits<{
  kindChange: [kind: VoiceSttKind]
  test: []
}>()

const enabled = defineModel<boolean>('enabled', { required: true })
const kind = defineModel<VoiceSttKind>('kind', { required: true })
const provider = defineModel<string>('provider', { required: true })
const baseUrl = defineModel<string>('baseUrl', { required: true })
const apiKey = defineModel<string>('apiKey', { required: true })
const model = defineModel<string>('model', { required: true })
</script>

<template>
  <div class="space-y-3">
    <div class="flex items-center justify-between gap-4 rounded-lg border p-3">
      <div>
        <FieldLabel for="voice-stt-enabled">Speech-to-Text (STT)</FieldLabel>
        <FieldDescription>Enable microphone dictation, voice conversation mode, and channel voice-note transcription.</FieldDescription>
      </div>
      <Checkbox id="voice-stt-enabled" v-model="enabled" />
    </div>

    <div v-if="enabled" class="space-y-4 rounded-lg border p-4">
      <div class="grid gap-4 sm:grid-cols-2">
        <Field>
          <FieldLabel for="voice-stt-kind">STT service</FieldLabel>
          <Select :model-value="kind" @update:model-value="(v) => emit('kindChange', String(v) as VoiceSttKind)">
            <SelectTrigger id="voice-stt-kind" class="w-full">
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

        <Field v-if="kind === 'provider'">
          <FieldLabel for="voice-stt-provider">Model provider</FieldLabel>
          <Select v-model="provider">
            <SelectTrigger id="voice-stt-provider" class="w-full">
              <SelectValue placeholder="Select an OpenAI-compatible provider" />
            </SelectTrigger>
            <SelectContent>
              <SelectItem v-for="p in openAiProviders" :key="p.name" :value="p.name">
                {{ p.name }}
              </SelectItem>
            </SelectContent>
          </Select>
        </Field>

        <Field v-if="kind === 'openai-custom' || kind === 'elevenlabs'">
          <FieldLabel for="voice-stt-model">STT model</FieldLabel>
          <Input
            id="voice-stt-model"
            v-model="model"
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            :placeholder="sttDefaultModel"
          />
        </Field>
      </div>

      <p v-if="kind === 'browser'" class="text-xs text-muted-foreground">
        Uses your browser's built-in speech recognition (Chrome, Edge, Safari) with no API key. Choose a server STT provider if you also need Firefox or Telegram/Discord voice-note transcription.
      </p>

      <div v-if="kind !== 'browser'" class="grid gap-4 sm:grid-cols-2">
        <Field v-if="kind === 'provider'">
          <FieldLabel for="voice-stt-model">STT model</FieldLabel>
          <Input
            id="voice-stt-model"
            v-model="model"
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            placeholder="whisper-1"
          />
        </Field>

        <Field v-if="kind === 'openai-custom'">
          <FieldLabel for="voice-stt-baseurl">Base URL</FieldLabel>
          <Input
            id="voice-stt-baseurl"
            v-model="baseUrl"
            type="url"
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            placeholder="http://10.0.0.10:8000/v1"
          />
        </Field>

        <Field v-if="kind === 'elevenlabs'">
          <FieldLabel for="voice-stt-baseurl">Base URL (optional)</FieldLabel>
          <Input
            id="voice-stt-baseurl"
            v-model="baseUrl"
            type="url"
            autocorrect="off"
            autocapitalize="none"
            spellcheck="false"
            placeholder="https://api.elevenlabs.io/v1"
          />
        </Field>

        <Field v-if="kind === 'elevenlabs' || kind === 'openai-custom'">
          <FieldLabel for="voice-stt-apikey">
            API Key {{ kind === 'openai-custom' ? '(optional)' : '' }}
          </FieldLabel>
          <SecretInput
            id="voice-stt-apikey"
            v-model="apiKey"
            autocomplete="off"
            :placeholder="sttKeySet ? `Key set${sttKeyLast4 ? ` (…${sttKeyLast4})` : ''} — leave blank to keep` : 'Enter API key'"
          />
        </Field>
      </div>

      <div class="flex flex-wrap items-center gap-3">
        <Button id="voice-test-stt" type="button" variant="outline" size="sm" class="pointer-coarse:min-h-11" :disabled="testing" @click="emit('test')">
          {{ testing ? 'Testing STT…' : 'Test STT' }}
        </Button>
        <span v-if="testResult" data-test-stt-result class="text-xs" :class="testResult.ok ? 'text-status-success' : 'text-destructive'">
          <template v-if="testResult.ok">
            {{ kind === 'browser' ? 'Browser Speech Recognition supported' : `STT reachable (${testResult.latencyMs} ms)` }}
          </template>
          <template v-else>
            {{ testResult.error || `HTTP ${testResult.statusCode ?? 'error'}` }}
          </template>
        </span>
      </div>
    </div>
  </div>
</template>
