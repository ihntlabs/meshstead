import { onScopeDispose, ref, type Ref } from 'vue'
import { toast } from 'vue-sonner'
import { BrowserSpeechSession, isBrowserSpeechRecognitionSupported } from '@/features/voice/browserStt'
import { transcribeAudio, type VoiceSttKind } from '@/features/voice/voiceApi'
import { ApiError } from '@/shared/api/client'

export interface UseComposerVoiceOptions {
  text: Ref<string>
  disabled: Ref<boolean | undefined>
  sttKind: Ref<VoiceSttKind>
}

function extensionForMime(mimeType: string): string {
  const lower = mimeType.toLowerCase()
  if (lower.includes('mp4') || lower.includes('m4a')) return 'm4a'
  if (lower.includes('ogg')) return 'ogg'
  if (lower.includes('wav')) return 'wav'
  return 'webm'
}

export function useComposerVoice(options: UseComposerVoiceOptions) {
  const { text, disabled, sttKind } = options

  const recording = ref(false)
  const startingRecording = ref(false)
  const transcribing = ref(false)
  let mediaRecorder: MediaRecorder | null = null
  let mediaStream: MediaStream | null = null
  let recordedChunks: BlobPart[] = []
  const browserSpeech = new BrowserSpeechSession()

  function stopMediaStream() {
    browserSpeech.abort()
    if (mediaRecorder) {
      mediaRecorder.ondataavailable = null
      mediaRecorder.onstop = null
      if (mediaRecorder.state !== 'inactive') {
        try {
          mediaRecorder.stop()
        } catch {
          // already stopped
        }
      }
    }
    mediaRecorder = null
    recordedChunks = []
    if (mediaStream) {
      for (const track of mediaStream.getTracks()) track.stop()
      mediaStream = null
    }
  }

  onScopeDispose(stopMediaStream)

  async function toggleRecording() {
    if (disabled.value || transcribing.value || startingRecording.value) return

    if (sttKind.value === 'browser') {
      if (recording.value) {
        recording.value = false
        browserSpeech.stop()
        return
      }
      if (!isBrowserSpeechRecognitionSupported()) {
        toast.error('Speech recognition is not supported in this browser. Try Chrome, Edge, or Safari.')
        return
      }
      const started = browserSpeech.start({
        continuous: true,
        interimResults: false,
        onFinal: (spoken) => {
          if (!spoken) return
          text.value = text.value.trim() ? `${text.value.trimEnd()} ${spoken}` : spoken
        },
        onEnd: () => {
          recording.value = false
        },
        onError: (msg) => {
          toast.error(msg)
          recording.value = false
        },
      })
      recording.value = started
      return
    }

    if (recording.value) {
      recording.value = false
      if (mediaRecorder && mediaRecorder.state !== 'inactive') {
        mediaRecorder.stop()
      }
      return
    }

    if (typeof navigator === 'undefined' || !navigator.mediaDevices?.getUserMedia || typeof MediaRecorder === 'undefined') {
      toast.error('Voice recording is not supported in this browser.')
      return
    }

    startingRecording.value = true
    try {
      mediaStream = await navigator.mediaDevices.getUserMedia({ audio: true })
      recordedChunks = []
      mediaRecorder = new MediaRecorder(mediaStream)
      mediaRecorder.ondataavailable = (e) => {
        if (e.data && e.data.size > 0) recordedChunks.push(e.data)
      }
      mediaRecorder.onstop = async () => {
        const mimeType = mediaRecorder?.mimeType || 'audio/webm'
        const blob = new Blob(recordedChunks, { type: mimeType })
        recordedChunks = []
        if (mediaStream) {
          for (const track of mediaStream.getTracks()) track.stop()
          mediaStream = null
        }
        mediaRecorder = null
        if (blob.size === 0) return

        transcribing.value = true
        try {
          const ext = extensionForMime(mimeType)
          const res = await transcribeAudio(blob, `recording.${ext}`)
          const spoken = res.text.trim()
          if (spoken) {
            text.value = text.value.trim() ? `${text.value.trimEnd()} ${spoken}` : spoken
          }
        } catch (err) {
          toast.error(err instanceof ApiError ? err.message : 'Could not transcribe recording.')
        } finally {
          transcribing.value = false
        }
      }
      mediaRecorder.start()
      recording.value = true
    } catch {
      stopMediaStream()
      recording.value = false
      toast.error('Microphone access was denied or unavailable.')
    } finally {
      startingRecording.value = false
    }
  }

  return {
    recording,
    startingRecording,
    transcribing,
    toggleRecording,
    stopMediaStream,
  }
}
