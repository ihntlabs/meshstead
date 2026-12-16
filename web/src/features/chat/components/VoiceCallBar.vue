<script setup lang="ts">
import { Mic, MicOff, PhoneOff, Send, Square } from '@lucide/vue'
import { computed } from 'vue'
import type { VoiceCallPhase } from '@/features/voice/useVoiceConversation'
import { Button } from '@/shared/ui/button'

const props = defineProps<{
  phase: VoiceCallPhase
  handsFree: boolean
  muted: boolean
  speechDetected: boolean
  manualRecording: boolean
  micLevel: number
}>()

const emit = defineEmits<{
  sendNow: []
  startManualTurn: []
  interrupt: []
  toggleMute: []
  toggleHandsFree: []
  end: []
}>()

const statusLabel = computed(() => {
  if (props.phase === 'transcribing') return 'Transcribing…'
  if (props.phase === 'thinking') return 'Thinking…'
  if (props.phase === 'speaking') return 'Speaking…'
  if (props.muted) return 'Voice call muted'
  if (!props.handsFree) return props.manualRecording ? 'Recording… click Send when done' : 'Click Talk to speak'
  if (props.speechDetected) return 'Speech detected…'
  return 'Listening…'
})

const dotClass = computed(() => {
  if (props.muted) return 'bg-muted-foreground/50'
  if (props.phase === 'speaking') return 'bg-status-success animate-pulse'
  if (props.phase === 'thinking' || props.phase === 'transcribing') return 'bg-status-warning animate-pulse'
  if (props.speechDetected || props.manualRecording) return 'bg-destructive animate-pulse'
  return 'bg-status-success'
})

const levelPct = computed(() => `${Math.round(Math.min(1, Math.max(0.06, props.micLevel)) * 100)}%`)
</script>

<template>
  <div
    data-voice-call-bar
    role="status"
    class="mb-2 flex flex-wrap items-center justify-between gap-2 rounded-2xl border bg-muted/60 px-3 py-2 text-xs"
  >
    <div class="flex min-w-0 items-center gap-2.5">
      <span class="size-2.5 shrink-0 rounded-full" :class="dotClass" />
      <span class="truncate font-medium text-foreground">{{ statusLabel }}</span>
      <div
        v-if="phase === 'listening' && !muted"
        class="hidden h-1.5 w-14 overflow-hidden rounded-full bg-border sm:block"
        aria-hidden="true"
      >
        <div class="h-full rounded-full bg-status-success transition-all duration-75" :style="{ width: levelPct }" />
      </div>
    </div>

    <div class="flex flex-wrap items-center gap-1.5">
      <Button
        v-if="phase === 'listening' && !handsFree && !manualRecording && !muted"
        type="button"
        variant="default"
        size="sm"
        data-voice-manual-talk
        class="h-7 px-2.5 text-xs pointer-coarse:min-h-11 pointer-coarse:px-3"
        @click="emit('startManualTurn')"
      >
        <Mic class="size-3.5" />
        Talk
      </Button>

      <Button
        v-if="phase === 'listening' && (speechDetected || manualRecording)"
        type="button"
        variant="default"
        size="sm"
        data-voice-send-now
        class="h-7 px-2.5 text-xs pointer-coarse:min-h-11 pointer-coarse:px-3"
        @click="emit('sendNow')"
      >
        <Send class="size-3.5" />
        Send
      </Button>

      <Button
        v-if="phase === 'speaking' || phase === 'thinking'"
        type="button"
        variant="secondary"
        size="sm"
        data-voice-interrupt
        class="h-7 px-2.5 text-xs pointer-coarse:min-h-11 pointer-coarse:px-3"
        @click="emit('interrupt')"
      >
        <Square class="size-3 fill-current" />
        Interrupt
      </Button>

      <Button
        type="button"
        variant="ghost"
        size="sm"
        data-voice-mode-toggle
        class="h-7 px-2 text-xs text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:px-3"
        @click="emit('toggleHandsFree')"
      >
        {{ handsFree ? 'Hands-free' : 'Tap-to-talk' }}
      </Button>

      <Button
        type="button"
        variant="ghost"
        size="sm"
        data-voice-mute
        class="h-7 px-2 text-xs text-muted-foreground pointer-coarse:min-h-11 pointer-coarse:px-3"
        :aria-label="muted ? 'Unmute microphone' : 'Mute microphone'"
        @click="emit('toggleMute')"
      >
        <MicOff v-if="muted" class="size-3.5" />
        <Mic v-else class="size-3.5" />
        {{ muted ? 'Unmute' : 'Mute' }}
      </Button>

      <Button
        type="button"
        variant="ghost"
        size="sm"
        data-voice-call-end
        class="h-7 px-2.5 text-xs text-destructive hover:text-destructive pointer-coarse:min-h-11 pointer-coarse:px-3"
        @click="emit('end')"
      >
        <PhoneOff class="size-3.5" />
        End
      </Button>
    </div>
  </div>
</template>
