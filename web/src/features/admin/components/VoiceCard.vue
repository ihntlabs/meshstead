<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import { useChat } from '@/features/chat/store'
import { getAdminVoice, saveAdminVoice, type PutVoicePayload } from '@/features/voice/voiceApi'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Checkbox } from '@/shared/ui/checkbox'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { Skeleton } from '@/shared/ui/skeleton'
import { listProviderSettings } from '../api'

const DEFAULT_MAX_MB = 25
const queryClient = useQueryClient()

const voiceQuery = useQuery({ queryKey: keys.voice.admin(), queryFn: getAdminVoice })
const providersQuery = useQuery({ queryKey: keys.providers.all(), queryFn: listProviderSettings })

const openAiProviders = computed(() =>
  (providersQuery.data.value ?? []).filter((p) => p.kind === 'openai-compatible'),
)

const sttEnabled = ref(false)
const sttProvider = ref('')
const sttModel = ref('whisper-1')
const ttsEnabled = ref(false)
const ttsProvider = ref('')
const ttsModel = ref('tts-1')
const ttsVoice = ref('alloy')
const maxAudioMb = ref(DEFAULT_MAX_MB)

watch(
  () => voiceQuery.data.value,
  (data) => {
    if (!data) return
    sttEnabled.value = data.sttEnabled
    sttProvider.value = data.sttProvider ?? ''
    sttModel.value = data.sttModel || 'whisper-1'
    ttsEnabled.value = data.ttsEnabled
    ttsProvider.value = data.ttsProvider ?? ''
    ttsModel.value = data.ttsModel || 'tts-1'
    ttsVoice.value = data.ttsVoice || 'alloy'
    maxAudioMb.value = Math.max(1, Math.round((data.maxAudioBytes || DEFAULT_MAX_MB * 1024 * 1024) / (1024 * 1024)))
  },
  { immediate: true },
)

const save = useMutation({
  mutationFn: (payload: PutVoicePayload) => saveAdminVoice(payload),
  onSuccess: async () => {
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: keys.voice.admin() }),
      queryClient.invalidateQueries({ queryKey: keys.voice.status() }),
    ])
    try {
      void useChat().loadVoiceStatus(true)
    } catch {
      // Pinia may not be installed in isolated component tests.
    }
    toast.success('Voice settings saved')
  },
  onError: (err) => {
    toast.error(err instanceof ApiError ? err.message : 'Could not save voice settings')
  },
})

function submit() {
  save.mutate({
    sttEnabled: sttEnabled.value,
    sttProvider: sttProvider.value || null,
    sttModel: sttModel.value.trim() || 'whisper-1',
    ttsEnabled: ttsEnabled.value,
    ttsProvider: ttsProvider.value || null,
    ttsModel: ttsModel.value.trim() || 'tts-1',
    ttsVoice: ttsVoice.value.trim() || 'alloy',
    maxAudioBytes: Math.max(1, Math.round(maxAudioMb.value || DEFAULT_MAX_MB)) * 1024 * 1024,
  })
}
</script>

<template>
  <Card>
    <CardHeader>
      <CardTitle>Voice (Speech-to-Text &amp; Text-to-Speech)</CardTitle>
      <CardDescription>
        Configure OpenAI-compatible providers for microphone dictation, message playback, and Telegram/Discord voice notes.
      </CardDescription>
    </CardHeader>
    <CardContent>
      <div v-if="voiceQuery.isPending.value" class="space-y-3">
        <Skeleton class="h-10 w-full" />
        <Skeleton class="h-10 w-full" />
      </div>
      <form v-else class="space-y-6" @submit.prevent="submit">
        <FieldGroup>
          <div class="flex items-center justify-between gap-4 rounded-lg border p-3">
            <div>
              <FieldLabel for="voice-stt-enabled">Speech-to-Text (STT)</FieldLabel>
              <FieldDescription>Enable microphone dictation in chat and voice note transcription on channels.</FieldDescription>
            </div>
            <Checkbox id="voice-stt-enabled" v-model="sttEnabled" />
          </div>

          <div v-if="sttEnabled" class="grid gap-4 sm:grid-cols-2">
            <Field>
              <FieldLabel for="voice-stt-provider">STT Provider</FieldLabel>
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
            <Field>
              <FieldLabel for="voice-stt-model">STT Model</FieldLabel>
              <Input id="voice-stt-model" v-model="sttModel" placeholder="whisper-1" />
            </Field>
          </div>

          <div class="flex items-center justify-between gap-4 rounded-lg border p-3">
            <div>
              <FieldLabel for="voice-tts-enabled">Text-to-Speech (TTS)</FieldLabel>
              <FieldDescription>Enable Listen playback on assistant messages and /v1/audio/speech.</FieldDescription>
            </div>
            <Checkbox id="voice-tts-enabled" v-model="ttsEnabled" />
          </div>

          <div v-if="ttsEnabled" class="grid gap-4 sm:grid-cols-3">
            <Field>
              <FieldLabel for="voice-tts-provider">TTS Provider</FieldLabel>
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
            <Field>
              <FieldLabel for="voice-tts-model">TTS Model</FieldLabel>
              <Input id="voice-tts-model" v-model="ttsModel" placeholder="tts-1" />
            </Field>
            <Field>
              <FieldLabel for="voice-tts-voice">TTS Voice</FieldLabel>
              <Input id="voice-tts-voice" v-model="ttsVoice" placeholder="alloy" />
            </Field>
          </div>

          <Field class="max-w-xs">
            <FieldLabel for="voice-max-mb">Max Audio Upload Size (MB)</FieldLabel>
            <Input id="voice-max-mb" v-model.number="maxAudioMb" type="number" min="1" max="100" />
          </Field>

          <div>
            <Button type="submit" size="lg" :disabled="save.isPending.value">
              {{ save.isPending.value ? 'Saving…' : 'Save voice settings' }}
            </Button>
          </div>
        </FieldGroup>
      </form>
    </CardContent>
  </Card>
</template>
