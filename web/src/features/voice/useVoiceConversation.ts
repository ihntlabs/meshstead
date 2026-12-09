import { computed, onBeforeUnmount, ref, toValue, watch, type MaybeRefOrGetter } from 'vue'
import type { ChatMessage } from '@/features/chat/types'
import { BrowserSpeechSession, isBrowserSpeechRecognitionSupported } from './browserStt'
import { SentenceChunker } from './sentenceChunker'
import { SpeechQueue } from './speechQueue'
import { isEmptyOrNoiseTranscript, isVoiceStopPhrase } from './spokenText'
import { transcribeAudio, type VoiceSttKind } from './voiceApi'

export type VoiceCallPhase = 'off' | 'listening' | 'transcribing' | 'thinking' | 'speaking'

export type TypingLike = {
  turnId: string
  agent?: string
  text: string
}

export type FailureLike = {
  turnId: string
}

export type UseVoiceConversationOptions = {
  typing: MaybeRefOrGetter<TypingLike[]>
  messages: MaybeRefOrGetter<ChatMessage[]>
  failures: MaybeRefOrGetter<FailureLike[]>
  currentThreadId: MaybeRefOrGetter<string | null>
  currentRoomId: MaybeRefOrGetter<string | null>
  disabled: MaybeRefOrGetter<boolean>
  sttKind?: MaybeRefOrGetter<VoiceSttKind | undefined>
  send: (text: string) => void | Promise<void>
  stopActiveTurns: () => void | Promise<void>
  vadSilenceMs?: number
  vadSpeechThreshold?: number
  vadMinSpeechMs?: number
  maxRecordMs?: number
  echoGuardMs?: number
  thinkingFallbackMs?: number
  onError?: (message: string) => void
}

type TurnTracker = {
  chunker: SentenceChunker
  seenLen: number
  streamedAny: boolean
  ignored: boolean
}

function extensionForMime(mimeType: string): string {
  const lower = mimeType.toLowerCase()
  if (lower.includes('mp4') || lower.includes('m4a')) return 'm4a'
  if (lower.includes('ogg')) return 'ogg'
  if (lower.includes('wav')) return 'wav'
  return 'webm'
}

export function useVoiceConversation(options: UseVoiceConversationOptions) {
  const vadSilenceMs = options.vadSilenceMs ?? 1400
  const vadSpeechThreshold = options.vadSpeechThreshold ?? 0.025
  const vadMinSpeechMs = options.vadMinSpeechMs ?? 150
  const maxRecordMs = options.maxRecordMs ?? 60_000
  const echoGuardMs = options.echoGuardMs ?? 400
  const thinkingFallbackMs = options.thinkingFallbackMs ?? 15_000

  const phase = ref<VoiceCallPhase>('off')
  const active = computed(() => phase.value !== 'off')
  const handsFree = ref(true)
  const muted = ref(false)
  const speechDetected = ref(false)
  const manualRecording = ref(false)
  const micLevel = ref(0)
  const lastError = ref<string | null>(null)

  let sessionGeneration = 0
  let mediaStream: MediaStream | null = null
  let audioCtx: AudioContext | null = null
  let analyser: AnalyserNode | null = null
  let analyserBuf: Float32Array<ArrayBuffer> | null = null
  let vadInterval: ReturnType<typeof setInterval> | null = null
  let echoGuardTimer: ReturnType<typeof setTimeout> | null = null
  let thinkingFallbackTimer: ReturnType<typeof setTimeout> | null = null

  let mediaRecorder: MediaRecorder | null = null
  let recordedChunks: BlobPart[] = []
  let discardNextRecording = false
  let recordStartedAt = 0
  let speechStartedAt = 0
  let lastSpeechAt = 0
  const browserSession = new BrowserSpeechSession()
  const isBrowserStt = () => toValue(options.sttKind) === 'browser'

  const seenMessageIds = new Set<string>()
  const turnTrackers = new Map<string, TurnTracker>()

  const speechQueue = new SpeechQueue({
    onStateChange: (speaking) => {
      if (!active.value) return
      if (speaking) {
        clearThinkingFallback()
        phase.value = 'speaking'
      } else {
        maybeReturnToListening()
      }
    },
    onError: (err) => {
      const msg = err instanceof Error ? err.message : 'Could not synthesize voice reply.'
      lastError.value = msg
      options.onError?.(msg)
    },
  })

  function clearEchoGuard() {
    if (echoGuardTimer !== null) {
      clearTimeout(echoGuardTimer)
      echoGuardTimer = null
    }
  }

  function clearThinkingFallback() {
    if (thinkingFallbackTimer !== null) {
      clearTimeout(thinkingFallbackTimer)
      thinkingFallbackTimer = null
    }
  }

  function scheduleThinkingFallback() {
    clearThinkingFallback()
    const gen = sessionGeneration
    thinkingFallbackTimer = setTimeout(() => {
      thinkingFallbackTimer = null
      if (gen !== sessionGeneration || !active.value) return
      if (phase.value === 'thinking' && toValue(options.typing).length === 0 && !speechQueue.isActive) {
        maybeReturnToListening()
      }
    }, thinkingFallbackMs)
  }

  function teardownRecorder(discard: boolean) {
    discardNextRecording = discard
    manualRecording.value = false
    speechDetected.value = false
    if (discard) {
      browserSession.abort()
    } else {
      browserSession.stop()
    }
    if (mediaRecorder) {
      if (discard) {
        mediaRecorder.ondataavailable = null
        mediaRecorder.onstop = null
      }
      if (mediaRecorder.state !== 'inactive') {
        try {
          mediaRecorder.stop()
        } catch {
          // ignore
        }
      }
      if (discard) {
        mediaRecorder = null
        recordedChunks = []
      }
    }
  }

  function teardownMic() {
    teardownRecorder(true)
    if (vadInterval !== null) {
      clearInterval(vadInterval)
      vadInterval = null
    }
    micLevel.value = 0
    analyser = null
    analyserBuf = null
    if (audioCtx) {
      void audioCtx.close().catch(() => {})
      audioCtx = null
    }
    if (mediaStream) {
      for (const track of mediaStream.getTracks()) track.stop()
      mediaStream = null
    }
  }

  function stop() {
    sessionGeneration += 1
    clearEchoGuard()
    clearThinkingFallback()
    speechQueue.interrupt()
    teardownMic()
    turnTrackers.clear()
    seenMessageIds.clear()
    phase.value = 'off'
  }

  function startBrowserCapture() {
    if (!active.value || muted.value || toValue(options.disabled)) return
    if (browserSession.active) return

    const gen = sessionGeneration
    speechDetected.value = false
    manualRecording.value = !handsFree.value

    const started = browserSession.start({
      continuous: false,
      interimResults: true,
      onInterim: () => {
        if (gen !== sessionGeneration || !active.value || phase.value !== 'listening') return
        speechDetected.value = true
        micLevel.value = 0.65
      },
      onFinal: async (spoken) => {
        if (gen !== sessionGeneration || !active.value || phase.value !== 'listening') return
        browserSession.abort()
        manualRecording.value = false
        speechDetected.value = false
        micLevel.value = 0

        if (!spoken || isEmptyOrNoiseTranscript(spoken)) {
          if (handsFree.value && !muted.value) startBrowserCapture()
          return
        }
        if (isVoiceStopPhrase(spoken)) {
          stop()
          return
        }

        phase.value = 'thinking'
        scheduleThinkingFallback()
        await options.send(spoken)
      },
      onEnd: () => {
        if (gen !== sessionGeneration || !active.value) return
        manualRecording.value = false
        speechDetected.value = false
        micLevel.value = 0
        if (phase.value === 'listening' && handsFree.value && !muted.value) {
          startBrowserCapture()
        }
      },
      onError: (msg) => {
        if (gen !== sessionGeneration || !active.value) return
        lastError.value = msg
        options.onError?.(msg)
        if (msg.toLowerCase().includes('denied') || msg.toLowerCase().includes('no microphone')) {
          stop()
        }
      },
    })

    if (!started) {
      stop()
    }
  }

  function startRecorderCapture() {
    if (!active.value || muted.value || toValue(options.disabled)) return
    if (isBrowserStt()) {
      startBrowserCapture()
      return
    }
    if (!mediaStream) return
    if (mediaRecorder && mediaRecorder.state !== 'inactive') return

    const gen = sessionGeneration
    recordedChunks = []
    discardNextRecording = false
    speechDetected.value = false
    recordStartedAt = Date.now()
    speechStartedAt = 0
    lastSpeechAt = 0

    const recorder = new MediaRecorder(mediaStream)
    mediaRecorder = recorder
    recorder.ondataavailable = (e) => {
      if (e.data && e.data.size > 0) recordedChunks.push(e.data)
    }
    recorder.onstop = async () => {
      const chunks = recordedChunks
      const mimeType = recorder.mimeType || 'audio/webm'
      const hadSpeech = speechDetected.value || !handsFree.value
      const speechMs = speechStartedAt > 0 ? Math.max(0, lastSpeechAt - speechStartedAt) : 0
      const shouldDiscard = discardNextRecording || gen !== sessionGeneration || !active.value
      mediaRecorder = null
      recordedChunks = []
      manualRecording.value = false
      speechDetected.value = false

      if (shouldDiscard || !hadSpeech || (handsFree.value && speechMs < vadMinSpeechMs)) {
        if (gen === sessionGeneration && active.value && phase.value === 'listening' && handsFree.value && !muted.value) {
          startRecorderCapture()
        }
        return
      }

      const blob = new Blob(chunks, { type: mimeType })
      if (blob.size === 0) {
        if (gen === sessionGeneration && active.value && phase.value === 'listening' && handsFree.value && !muted.value) {
          startRecorderCapture()
        }
        return
      }

      phase.value = 'transcribing'
      try {
        const ext = extensionForMime(mimeType)
        const res = await transcribeAudio(blob, `recording.${ext}`)
        if (gen !== sessionGeneration || !active.value) return

        const spoken = res.text.trim()
        if (!spoken || isEmptyOrNoiseTranscript(spoken)) {
          phase.value = 'listening'
          if (handsFree.value && !muted.value) startRecorderCapture()
          return
        }

        if (isVoiceStopPhrase(spoken)) {
          stop()
          return
        }

        phase.value = 'thinking'
        scheduleThinkingFallback()
        await options.send(spoken)
      } catch (err) {
        if (gen !== sessionGeneration || !active.value) return
        const msg = err instanceof Error ? err.message : 'Could not transcribe voice.'
        lastError.value = msg
        options.onError?.(msg)
        phase.value = 'listening'
        if (handsFree.value && !muted.value) startRecorderCapture()
      }
    }

    recorder.start()
    if (!handsFree.value) {
      manualRecording.value = true
    }
  }

  function pollVad() {
    if (!active.value || phase.value !== 'listening' || muted.value || !analyser || !analyserBuf) {
      micLevel.value = 0
      return
    }

    analyser.getFloatTimeDomainData(analyserBuf)
    let sum = 0
    for (let i = 0; i < analyserBuf.length; i++) {
      const sample = analyserBuf[i]!
      sum += sample * sample
    }
    const rms = Math.sqrt(sum / analyserBuf.length)
    micLevel.value = Math.min(1, rms * 6)

    if (!handsFree.value || !mediaRecorder || mediaRecorder.state !== 'recording') return

    const now = Date.now()
    if (rms >= vadSpeechThreshold) {
      if (!speechDetected.value) {
        speechDetected.value = true
        speechStartedAt = now
      }
      lastSpeechAt = now
    }

    if (speechDetected.value && now - lastSpeechAt >= vadSilenceMs) {
      mediaRecorder.stop()
      return
    }

    if (now - recordStartedAt >= maxRecordMs) {
      if (speechDetected.value) {
        mediaRecorder.stop()
      } else {
        teardownRecorder(true)
        startRecorderCapture()
      }
    }
  }

  function maybeReturnToListening() {
    if (!active.value) return
    if (phase.value !== 'thinking' && phase.value !== 'speaking') return
    if (toValue(options.typing).length > 0 || speechQueue.isActive) return

    clearEchoGuard()
    const gen = sessionGeneration
    echoGuardTimer = setTimeout(() => {
      echoGuardTimer = null
      if (gen !== sessionGeneration || !active.value) return
      if (toValue(options.typing).length > 0 || speechQueue.isActive) return
      phase.value = 'listening'
      if (handsFree.value && !muted.value) {
        startRecorderCapture()
      }
    }, echoGuardMs)
  }

  async function start() {
    if (active.value) return
    if (toValue(options.disabled)) return

    if (isBrowserStt()) {
      if (!isBrowserSpeechRecognitionSupported()) {
        const msg = 'Speech recognition is not supported in this browser. Try Chrome, Edge, or Safari.'
        lastError.value = msg
        options.onError?.(msg)
        return
      }

      speechQueue.unlock()
      lastError.value = null
      sessionGeneration += 1

      seenMessageIds.clear()
      for (const m of toValue(options.messages)) {
        seenMessageIds.add(m.messageId)
      }
      turnTrackers.clear()

      phase.value = 'listening'
      if (handsFree.value && !muted.value) {
        startBrowserCapture()
      }
      return
    }

    if (typeof navigator === 'undefined' || !navigator.mediaDevices?.getUserMedia || typeof MediaRecorder === 'undefined') {
      const msg = 'Voice calls are not supported in this browser.'
      lastError.value = msg
      options.onError?.(msg)
      return
    }

    // Unlock audio element synchronously inside the user click gesture.
    speechQueue.unlock()
    lastError.value = null
    const gen = ++sessionGeneration

    seenMessageIds.clear()
    for (const m of toValue(options.messages)) {
      seenMessageIds.add(m.messageId)
    }
    turnTrackers.clear()

    try {
      mediaStream = await navigator.mediaDevices.getUserMedia({
        audio: {
          echoCancellation: true,
          noiseSuppression: true,
          autoGainControl: true,
        },
      })
      if (gen !== sessionGeneration) {
        for (const track of mediaStream.getTracks()) track.stop()
        mediaStream = null
        return
      }

      if (typeof AudioContext !== 'undefined') {
        audioCtx = new AudioContext()
        const source = audioCtx.createMediaStreamSource(mediaStream)
        analyser = audioCtx.createAnalyser()
        analyser.fftSize = 1024
        source.connect(analyser)
        analyserBuf = new Float32Array(new ArrayBuffer(analyser.fftSize * Float32Array.BYTES_PER_ELEMENT))
        vadInterval = setInterval(pollVad, 50)
      }

      phase.value = 'listening'
      if (handsFree.value && !muted.value) {
        startRecorderCapture()
      }
    } catch (err) {
      stop()
      const msg = err instanceof Error ? err.message : 'Microphone access was denied.'
      lastError.value = msg
      options.onError?.(msg)
    }
  }

  function toggle() {
    if (active.value) stop()
    else void start()
  }

  function sendNow() {
    if (!active.value || phase.value !== 'listening') return
    if (isBrowserStt()) {
      browserSession.stop()
      return
    }
    if (mediaRecorder && mediaRecorder.state === 'recording') {
      speechDetected.value = true
      if (speechStartedAt === 0) speechStartedAt = Date.now() - vadMinSpeechMs - 10
      lastSpeechAt = Date.now()
      mediaRecorder.stop()
    }
  }

  function startManualTurn() {
    if (!active.value || phase.value !== 'listening' || muted.value) return
    startRecorderCapture()
  }

  function interrupt() {
    if (!active.value) return
    clearEchoGuard()
    clearThinkingFallback()
    speechQueue.interrupt()
    for (const bubble of toValue(options.typing)) {
      const existing = turnTrackers.get(bubble.turnId) ?? {
        chunker: new SentenceChunker(),
        seenLen: 0,
        streamedAny: false,
        ignored: true,
      }
      existing.ignored = true
      turnTrackers.set(bubble.turnId, existing)
    }
    void options.stopActiveTurns()
    phase.value = 'listening'
    if (handsFree.value && !muted.value) {
      startRecorderCapture()
    }
  }

  function toggleMute() {
    if (!active.value) return
    muted.value = !muted.value
    if (muted.value) {
      teardownRecorder(true)
    } else if (phase.value === 'listening' && handsFree.value) {
      startRecorderCapture()
    }
  }

  function toggleHandsFree() {
    handsFree.value = !handsFree.value
    if (!active.value || phase.value !== 'listening' || muted.value) return
    teardownRecorder(true)
    if (handsFree.value) {
      startRecorderCapture()
    }
  }

  // Stream agent deltas into SentenceChunker -> SpeechQueue.
  watch(
    () => toValue(options.typing).map((t) => `${t.turnId}:${t.text.length}`),
    () => {
      if (!active.value) return
      clearEchoGuard()
      if (phase.value === 'listening' && toValue(options.typing).length > 0) {
        teardownRecorder(true)
        phase.value = 'thinking'
      }

      for (const bubble of toValue(options.typing)) {
        let tracker = turnTrackers.get(bubble.turnId)
        if (!tracker) {
          tracker = { chunker: new SentenceChunker(), seenLen: 0, streamedAny: false, ignored: false }
          turnTrackers.set(bubble.turnId, tracker)
        }
        if (tracker.ignored) continue

        if (bubble.text.length < tracker.seenLen) {
          // Tool call or turn reset cleared live text; flush completed narration and reset cursor.
          for (const sentence of tracker.chunker.flush()) {
            tracker.streamedAny = true
            speechQueue.enqueue(sentence, { agentId: bubble.agent })
          }
          tracker.seenLen = 0
        }

        if (bubble.text.length > tracker.seenLen) {
          const delta = bubble.text.slice(tracker.seenLen)
          tracker.seenLen = bubble.text.length
          for (const sentence of tracker.chunker.feed(delta)) {
            tracker.streamedAny = true
            speechQueue.enqueue(sentence, { agentId: bubble.agent })
          }
        }
      }

      if (toValue(options.typing).length === 0 && (phase.value === 'thinking' || phase.value === 'speaking') && !speechQueue.isActive) {
        maybeReturnToListening()
      }
    },
  )

  // Flush final agent messages (or speak full message when no deltas arrived).
  watch(
    () => toValue(options.messages).length,
    () => {
      if (!active.value) return
      for (const msg of toValue(options.messages)) {
        if (seenMessageIds.has(msg.messageId)) continue
        seenMessageIds.add(msg.messageId)
        if (msg.authorKind !== 'Agent') continue

        const tracker = msg.turnId ? turnTrackers.get(msg.turnId) : undefined
        if (tracker?.ignored) continue

        clearEchoGuard()
        clearThinkingFallback()

        if (tracker && (tracker.streamedAny || tracker.seenLen > 0)) {
          if (msg.text.length > tracker.seenLen) {
            const remainder = msg.text.slice(tracker.seenLen)
            for (const s of tracker.chunker.feed(remainder)) {
              speechQueue.enqueue(s, { agentId: msg.authorId })
            }
          }
          for (const s of tracker.chunker.flush()) {
            speechQueue.enqueue(s, { agentId: msg.authorId })
          }
        } else {
          const chunker = new SentenceChunker()
          for (const s of chunker.feed(msg.text)) {
            speechQueue.enqueue(s, { agentId: msg.authorId })
          }
          for (const s of chunker.flush()) {
            speechQueue.enqueue(s, { agentId: msg.authorId })
          }
        }
      }

      if ((phase.value === 'thinking' || phase.value === 'speaking') && toValue(options.typing).length === 0 && !speechQueue.isActive) {
        maybeReturnToListening()
      }
    },
  )

  watch(
    () => toValue(options.failures).length,
    () => {
      if (!active.value) return
      if (phase.value === 'thinking' && toValue(options.typing).length === 0 && !speechQueue.isActive) {
        maybeReturnToListening()
      }
    },
  )

  watch(() => toValue(options.currentRoomId), (next, prev) => {
    if (active.value && prev && next !== prev) stop()
  })

  watch(() => toValue(options.currentThreadId), (next, prev) => {
    // Keep the voice call alive when starting a brand-new thread (null -> id); stop if switching threads.
    if (active.value && prev && next !== prev) stop()
  })

  onBeforeUnmount(() => {
    stop()
    speechQueue.dispose()
  })

  return {
    active,
    phase,
    handsFree,
    muted,
    speechDetected,
    manualRecording,
    micLevel,
    lastError,
    start,
    stop,
    toggle,
    sendNow,
    startManualTurn,
    interrupt,
    toggleMute,
    toggleHandsFree,
  }
}
