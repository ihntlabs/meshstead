type SpeechRecognitionResultItem = {
  isFinal: boolean
  0: { transcript: string }
}

type SpeechRecognitionEventLike = {
  resultIndex: number
  results: ArrayLike<SpeechRecognitionResultItem>
}

type SpeechRecognitionErrorEventLike = {
  error: string
}

type SpeechRecognitionLike = {
  continuous: boolean
  interimResults: boolean
  lang: string
  onresult: ((e: SpeechRecognitionEventLike) => void) | null
  onerror: ((e: SpeechRecognitionErrorEventLike) => void) | null
  onend: (() => void) | null
  start: () => void
  stop: () => void
  abort: () => void
}

type SpeechRecognitionCtor = new () => SpeechRecognitionLike

function getSpeechRecognitionCtor(): SpeechRecognitionCtor | null {
  if (typeof window === 'undefined') return null
  const w = window as unknown as {
    SpeechRecognition?: SpeechRecognitionCtor
    webkitSpeechRecognition?: SpeechRecognitionCtor
  }
  return w.SpeechRecognition ?? w.webkitSpeechRecognition ?? null
}

export function isBrowserSpeechRecognitionSupported(): boolean {
  return getSpeechRecognitionCtor() !== null
}

export type BrowserSpeechStartOptions = {
  continuous: boolean
  interimResults: boolean
  lang?: string
  onInterim?: (text: string) => void
  onFinal: (text: string) => void
  onEnd?: () => void
  onError?: (message: string) => void
}

export class BrowserSpeechSession {
  private recognition: SpeechRecognitionLike | null = null
  private stoppedManually = false

  get active(): boolean {
    return this.recognition !== null
  }

  start(opts: BrowserSpeechStartOptions): boolean {
    const Ctor = getSpeechRecognitionCtor()
    if (!Ctor) {
      opts.onError?.('Browser speech recognition is not supported in this browser. Try Chrome, Edge, or Safari, or configure a server STT provider.')
      return false
    }

    this.abort()
    this.stoppedManually = false

    const rec = new Ctor()
    rec.continuous = opts.continuous
    rec.interimResults = opts.interimResults
    rec.lang = opts.lang ?? (typeof navigator !== 'undefined' ? navigator.language || 'en-US' : 'en-US')

    rec.onresult = (e) => {
      let finalChunk = ''
      let interimChunk = ''
      for (let i = e.resultIndex; i < e.results.length; i++) {
        const res = e.results[i]
        if (!res?.[0]) continue
        const transcript = res[0].transcript ?? ''
        if (res.isFinal) {
          finalChunk += transcript
        } else {
          interimChunk += transcript
        }
      }
      if (interimChunk.trim()) {
        opts.onInterim?.(interimChunk.trim())
      }
      if (finalChunk.trim()) {
        opts.onFinal(finalChunk.trim())
      }
    }

    rec.onerror = (e) => {
      if (this.stoppedManually || e.error === 'aborted' || e.error === 'no-speech') return
      if (e.error === 'not-allowed' || e.error === 'service-not-allowed') {
        opts.onError?.('Microphone permission was denied.')
        return
      }
      if (e.error === 'audio-capture') {
        opts.onError?.('No microphone was found.')
        return
      }
      opts.onError?.(`Speech recognition error (${e.error}).`)
    }

    rec.onend = () => {
      if (this.recognition === rec) {
        this.recognition = null
      }
      opts.onEnd?.()
    }

    this.recognition = rec
    try {
      rec.start()
      return true
    } catch (err) {
      this.recognition = null
      opts.onError?.(err instanceof Error ? err.message : 'Could not start speech recognition.')
      return false
    }
  }

  stop(): void {
    this.stoppedManually = true
    const rec = this.recognition
    this.recognition = null
    if (!rec) return
    try {
      rec.stop()
    } catch {
      // ignore
    }
  }

  abort(): void {
    this.stoppedManually = true
    const rec = this.recognition
    this.recognition = null
    if (!rec) return
    rec.onresult = null
    rec.onerror = null
    rec.onend = null
    try {
      rec.abort()
    } catch {
      // ignore
    }
  }
}
