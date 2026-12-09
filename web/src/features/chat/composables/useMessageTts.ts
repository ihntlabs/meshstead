import { onScopeDispose, ref, toValue, type MaybeRefOrGetter } from 'vue'
import { toast } from 'vue-sonner'
import { prepareSpokenText } from '@/features/voice/spokenText'
import { synthesizeSpeech } from '@/features/voice/voiceApi'
import { ApiError } from '@/shared/api/client'

export function useMessageTts(
  text: MaybeRefOrGetter<string>,
  agentId: MaybeRefOrGetter<string | undefined>,
) {
  const loading = ref(false)
  const playing = ref(false)
  let activeAudio: HTMLAudioElement | null = null
  let activeAudioUrl: string | null = null
  let ttsAbort: AbortController | null = null
  let disposed = false

  function stopPlayback() {
    if (ttsAbort) {
      ttsAbort.abort()
      ttsAbort = null
    }
    if (activeAudio) {
      activeAudio.pause()
      activeAudio.src = ''
      activeAudio = null
    }
    if (activeAudioUrl && typeof URL.revokeObjectURL === 'function') {
      URL.revokeObjectURL(activeAudioUrl)
      activeAudioUrl = null
    }
    playing.value = false
  }

  onScopeDispose(() => {
    disposed = true
    stopPlayback()
  })

  async function toggleListen() {
    if (loading.value) return
    if (playing.value) {
      stopPlayback()
      return
    }

    loading.value = true
    const abort = new AbortController()
    ttsAbort = abort
    try {
      const rawText = toValue(text)
      const spokenText = prepareSpokenText(rawText) || rawText
      const blob = await synthesizeSpeech(spokenText, abort.signal, { agentId: toValue(agentId) })
      if (disposed || abort.signal.aborted) return
      const url = URL.createObjectURL(blob)
      activeAudioUrl = url
      const audio = new Audio(url)
      activeAudio = audio
      audio.onended = () => stopPlayback()
      audio.onerror = () => {
        stopPlayback()
        toast.error('Could not play audio.')
      }
      playing.value = true
      await audio.play()
    } catch (err) {
      if (err instanceof DOMException && err.name === 'AbortError') return
      stopPlayback()
      toast.error(err instanceof ApiError ? err.message : 'Could not generate speech.')
    } finally {
      if (ttsAbort === abort) ttsAbort = null
      loading.value = false
    }
  }

  return {
    loading,
    playing,
    toggleListen,
    stopPlayback,
  }
}
