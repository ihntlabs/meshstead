import { prepareSpokenText } from './spokenText'
import { synthesizeSpeech } from './voiceApi'

// 44-byte silent 8kHz mono PCM WAV used to unlock HTMLAudioElement inside a user click gesture.
const SILENT_WAV_DATA_URI =
  'data:audio/wav;base64,UklGRiQAAABXQVZFZm10IBAAAAABAAEAQB8AAEAfAAABAAgAZGF0YQAAAAA='

type QueueItem = {
  generation: number
  abort: AbortController
  promise: Promise<Blob>
}

export type SpeechSynthesizeOptions = {
  agentId?: string | null
  voice?: string | null
}

export type SpeechQueueOptions = {
  synthesize?: (text: string, signal?: AbortSignal, options?: SpeechSynthesizeOptions) => Promise<Blob>
  createAudio?: () => HTMLAudioElement
  onStateChange?: (speaking: boolean) => void
  onError?: (err: unknown) => void
}

/**
 * Pipelined sequential TTS playback queue that reuses one gesture-unlocked Audio element
 * so streaming sentence chunks play smoothly without overlapping or browser autoplay blocks.
 */
export class SpeechQueue {
  private readonly synthesize: (text: string, signal?: AbortSignal, options?: SpeechSynthesizeOptions) => Promise<Blob>
  private readonly createAudio: () => HTMLAudioElement
  private readonly onStateChange?: (speaking: boolean) => void
  private readonly onError?: (err: unknown) => void

  private audio: HTMLAudioElement | null = null
  private activeUrl: string | null = null
  private finishCurrentPlay: (() => void) | null = null
  private queue: QueueItem[] = []
  private draining = false
  private speaking = false
  private generation = 0

  constructor(options: SpeechQueueOptions = {}) {
    this.synthesize = options.synthesize ?? synthesizeSpeech
    this.createAudio = options.createAudio ?? (() => new Audio())
    this.onStateChange = options.onStateChange
    this.onError = options.onError
  }

  get isActive(): boolean {
    return this.speaking || this.queue.length > 0
  }

  unlock(): void {
    if (typeof Audio === 'undefined' && !this.createAudio) return
    try {
      if (!this.audio) {
        this.audio = this.createAudio()
      }
      this.audio.src = SILENT_WAV_DATA_URI
      const p = this.audio.play()
      if (p && typeof p.catch === 'function') {
        p.catch(() => {})
      }
    } catch {
      // Ignore unlock failures in headless/test environments.
    }
  }

  enqueue(rawText: string, options?: SpeechSynthesizeOptions): void {
    const cleaned = prepareSpokenText(rawText)
    if (!cleaned) return

    const abort = new AbortController()
    const generation = this.generation
    const promise = this.synthesize(cleaned, abort.signal, options)
    // Prevent unhandled rejection if interrupt() aborts this before drain() awaits it.
    promise.catch(() => {})
    this.queue.push({ generation, abort, promise })

    if (!this.draining) {
      void this.drain()
    }
  }

  interrupt(): void {
    this.generation += 1
    for (const item of this.queue) {
      item.abort.abort()
    }
    this.queue = []
    this.stopCurrentAudio()
    this.setSpeaking(false)
  }

  dispose(): void {
    this.interrupt()
    this.audio = null
  }

  private setSpeaking(next: boolean): void {
    if (this.speaking === next) return
    this.speaking = next
    this.onStateChange?.(next)
  }

  private stopCurrentAudio(): void {
    const finish = this.finishCurrentPlay
    this.finishCurrentPlay = null
    if (this.audio) {
      this.audio.onended = null
      this.audio.onerror = null
      try {
        this.audio.pause()
      } catch {
        // Ignore pause errors
      }
      this.audio.src = ''
    }
    if (this.activeUrl && typeof URL.revokeObjectURL === 'function') {
      URL.revokeObjectURL(this.activeUrl)
      this.activeUrl = null
    }
    finish?.()
  }

  private async drain(): Promise<void> {
    if (this.draining) return
    this.draining = true
    try {
      while (this.queue.length > 0) {
        const item = this.queue.shift()!
        if (item.generation !== this.generation) continue

        let blob: Blob
        try {
          blob = await item.promise
        } catch (err) {
          if (item.abort.signal.aborted || item.generation !== this.generation) continue
          if (err instanceof DOMException && err.name === 'AbortError') continue
          this.onError?.(err)
          continue
        }

        if (item.generation !== this.generation) continue
        await this.playBlob(blob, item.generation)
      }
    } finally {
      this.draining = false
      if (this.queue.length === 0) {
        this.setSpeaking(false)
      } else {
        void this.drain()
      }
    }
  }

  private playBlob(blob: Blob, generation: number): Promise<void> {
    return new Promise<void>((resolve) => {
      if (generation !== this.generation) {
        resolve()
        return
      }

      if (!this.audio) {
        this.audio = this.createAudio()
      }

      this.stopCurrentAudio()
      const url = URL.createObjectURL(blob)
      this.activeUrl = url
      const audio = this.audio

      let settled = false
      const finish = () => {
        if (settled) return
        settled = true
        if (this.finishCurrentPlay === finish) this.finishCurrentPlay = null
        audio.onended = null
        audio.onerror = null
        if (this.activeUrl === url && typeof URL.revokeObjectURL === 'function') {
          URL.revokeObjectURL(url)
          this.activeUrl = null
        }
        resolve()
      }
      this.finishCurrentPlay = finish

      audio.onended = finish
      audio.onerror = () => {
        this.onError?.(new Error('Could not play synthesized audio.'))
        finish()
      }

      this.setSpeaking(true)
      audio.src = url
      Promise.resolve(audio.play()).catch((err) => {
        if (generation === this.generation) {
          this.onError?.(err)
        }
        finish()
      })
    })
  }
}
