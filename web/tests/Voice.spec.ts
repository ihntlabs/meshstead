import { mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import VoiceCard from '@/features/admin/components/VoiceCard.vue'
import Composer from '@/features/chat/components/Composer.vue'
import MessageView from '@/features/chat/components/MessageView.vue'
import VoiceCallBar from '@/features/chat/components/VoiceCallBar.vue'
import type { ChatMessage } from '@/features/chat/types'
import { SentenceChunker } from '@/features/voice/sentenceChunker'
import { SpeechQueue } from '@/features/voice/speechQueue'
import { isEmptyOrNoiseTranscript, isVoiceStopPhrase, prepareSpokenText } from '@/features/voice/spokenText'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

async function settle() {
  await flush()
}

describe('Voice UI', () => {
  beforeEach(() => {
    Element.prototype.hasPointerCapture ??= () => false
    Element.prototype.releasePointerCapture ??= () => {}
    Element.prototype.scrollIntoView ??= () => {}
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    vi.spyOn(toast, 'error').mockImplementation(() => '')
  })

  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  it('VoiceCard loads admin voice settings and saves updates', async () => {
    const stub = stubApi({
      'GET /api/admin/voice': {
        status: 200,
        body: {
          sttEnabled: true,
          sttKind: 'provider',
          sttProvider: 'openai',
          sttBaseUrl: null,
          sttKeySet: false,
          sttKeyLast4: null,
          sttModel: 'whisper-1',
          ttsEnabled: true,
          ttsKind: 'provider',
          ttsProvider: 'openai',
          ttsBaseUrl: null,
          ttsKeySet: false,
          ttsKeyLast4: null,
          ttsModel: 'tts-1',
          ttsVoice: 'alloy',
          maxAudioBytes: 25 * 1024 * 1024,
          usingEnvDefaults: false,
          updatedAt: null,
        },
      },
      'GET /api/admin/provider-settings': {
        status: 200,
        body: [
          { name: 'openai', kind: 'openai-compatible', baseUrl: 'https://api.openai.com/v1', source: 'stored', keySet: true, keyLast4: '1234', keyUnreadable: false },
        ],
      },
      'PUT /api/admin/voice': { status: 204 },
    })

    const client = testQueryClient()
    const wrapper = mount(VoiceCard, { global: { plugins: [queryPlugin(client)] } })
    await settle()
    await wrapper.get('[data-capability-configure]').trigger('click')
    await settle()

    const sttModelInput = wrapper.get('#voice-stt-model').element as HTMLInputElement
    expect(sttModelInput.value).toBe('whisper-1')

    await wrapper.get('#voice-tts-voice').setValue('nova')
    await wrapper.get('form').trigger('submit')
    await settle()

    const putCall = stub.fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(putCall).toBeDefined()
    const body = JSON.parse(putCall![1]!.body as string)
    expect(body.sttEnabled).toBe(true)
    expect(body.ttsVoice).toBe('nova')
    expect(body.maxAudioBytes).toBe(25 * 1024 * 1024)
  })

  it('VoiceCard supports ElevenLabs write-only keys and Test TTS/STT feedback', async () => {
    const stub = stubApi({
      'GET /api/admin/voice': {
        status: 200,
        body: {
          sttEnabled: true,
          sttKind: 'elevenlabs',
          sttProvider: null,
          sttBaseUrl: null,
          sttKeySet: true,
          sttKeyLast4: '9999',
          sttModel: 'scribe_v1',
          ttsEnabled: true,
          ttsKind: 'elevenlabs',
          ttsProvider: null,
          ttsBaseUrl: null,
          ttsKeySet: false,
          ttsKeyLast4: null,
          ttsModel: 'eleven_turbo_v2_5',
          ttsVoice: 'BVA1oNX6xZt6o7QaUwxr',
          maxAudioBytes: 25 * 1024 * 1024,
          usingEnvDefaults: false,
          updatedAt: null,
        },
      },
      'GET /api/admin/provider-settings': { status: 200, body: [] },
      'POST /api/admin/voice/test': {
        status: 200,
        body: { ok: true, statusCode: 200, latencyMs: 42, audioBytes: 1234, error: null },
      },
      'PUT /api/admin/voice': { status: 204 },
    })

    const client = testQueryClient()
    const wrapper = mount(VoiceCard, { global: { plugins: [queryPlugin(client)] } })
    await settle()
    await wrapper.get('[data-capability-configure]').trigger('click')
    await settle()

    const ttsKeyInput = wrapper.get('#voice-tts-apikey')
    await ttsKeyInput.setValue('sk_el_new_secret_key')
    await wrapper.get('#voice-test-tts').trigger('click')
    await settle()

    expect(wrapper.get('[data-test-tts-result]').text()).toContain('1234 bytes')

    await wrapper.get('form').trigger('submit')
    await settle()

    const putCall = stub.fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(putCall).toBeDefined()
    const body = JSON.parse(putCall![1]!.body as string)
    expect(body.ttsKind).toBe('elevenlabs')
    expect(body.ttsApiKey).toBe('sk_el_new_secret_key')
    await wrapper.get('[data-capability-configure]').trigger('click')
    await settle()
    expect((wrapper.get('#voice-tts-apikey').element as HTMLInputElement).value).toBe('')
  })

  it('Composer hides mic when sttEnabled is false and transcribes recording when true', async () => {
    const disabledWrapper = mount(Composer, { props: { sttEnabled: false } })
    expect(disabledWrapper.find('[data-voice-mic]').exists()).toBe(false)

    const stopTrack = vi.fn()
    const getUserMedia = vi.fn().mockResolvedValue({
      getTracks: () => [{ stop: stopTrack }],
    })
    Object.defineProperty(navigator, 'mediaDevices', {
      configurable: true,
      value: { getUserMedia },
    })

    class MockMediaRecorder {
      state = 'inactive'
      mimeType = 'audio/webm'
      ondataavailable: ((e: { data: Blob }) => void) | null = null
      onstop: (() => Promise<void> | void) | null = null
      constructor() {
        recorderInstance = this
      }
      start() {
        this.state = 'recording'
      }
      stop() {
        this.state = 'inactive'
        this.ondataavailable?.({ data: new Blob(['audio-bytes'], { type: 'audio/webm' }) })
        void this.onstop?.()
      }
    }
    let recorderInstance: MockMediaRecorder | null = null
    vi.stubGlobal('MediaRecorder', MockMediaRecorder)

    const fetchMock = vi.fn().mockResolvedValue(
      new Response(JSON.stringify({ text: 'hello from mic' }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      }),
    )
    vi.stubGlobal('fetch', fetchMock)

    const wrapper = mount(Composer, { props: { sttEnabled: true, modelValue: '' } })
    const mic = wrapper.get('[data-voice-mic]')
    await mic.trigger('click')
    await settle()

    expect(getUserMedia).toHaveBeenCalledWith({ audio: true })
    expect((recorderInstance as MockMediaRecorder | null)?.state).toBe('recording')

    await mic.trigger('click')
    await settle()

    expect(fetchMock).toHaveBeenCalledWith('/api/voice/transcribe', expect.objectContaining({ method: 'POST' }))
    expect(wrapper.emitted('update:modelValue')?.at(-1)).toEqual(['hello from mic'])
    expect(stopTrack).toHaveBeenCalled()
  })

  it('MessageView shows Listen button on agent messages when ttsEnabled and plays audio', async () => {
    const agentMessage: ChatMessage = {
      messageId: 'm1',
      threadId: 't1',
      authorId: 'a1',
      authorKind: 'Agent',
      authorName: 'Assistant',
      text: 'Hello world',
      at: '2026-12-04T12:00:00Z',
      turnId: null,
    }

    const hiddenWrapper = mount(MessageView, {
      props: { message: agentMessage, ttsEnabled: false },
    })
    expect(hiddenWrapper.find('[data-listen-message]').exists()).toBe(false)

    const personMessage: ChatMessage = { ...agentMessage, authorKind: 'Person' }
    const personWrapper = mount(MessageView, {
      props: { message: personMessage, mine: true, ttsEnabled: true },
    })
    expect(personWrapper.find('[data-listen-message]').exists()).toBe(false)

    const playMock = vi.fn().mockResolvedValue(undefined)
    const pauseMock = vi.fn()
    class MockAudio {
      src = ''
      onended: (() => void) | null = null
      onerror: (() => void) | null = null
      constructor(url: string) {
        this.src = url
      }
      play = playMock
      pause = pauseMock
    }
    vi.stubGlobal('Audio', MockAudio)
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:mock-audio')
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})

    const fetchMock = vi.fn().mockResolvedValue(
      new Response(new Blob(['mp3-bytes'], { type: 'audio/mpeg' }), { status: 200 }),
    )
    vi.stubGlobal('fetch', fetchMock)

    const wrapper = mount(MessageView, {
      props: { message: agentMessage, ttsEnabled: true },
    })
    const listenBtn = wrapper.get('[data-listen-message]')
    await listenBtn.trigger('click')
    await settle()

    expect(fetchMock).toHaveBeenCalledWith(
      '/api/voice/speak',
      expect.objectContaining({ method: 'POST' }),
    )
    expect(playMock).toHaveBeenCalled()
    expect(listenBtn.text()).toContain('Stop')
  })

  it('prepareSpokenText strips markdown, code blocks, think tags, URLs, and emojis', () => {
    const raw = '<think>internal reasoning</think>Here is **your** [schedule](https://example.com) and `code`:\n```ts\nconst x = 1\n```\nCheck https://foo.bar/baz 🚀'
    const cleaned = prepareSpokenText(raw)
    expect(cleaned).toBe('Here is your schedule and code: Check')
    expect(isVoiceStopPhrase('End voice call!')).toBe(true)
    expect(isVoiceStopPhrase('Tell me a joke')).toBe(false)
    expect(isEmptyOrNoiseTranscript('[blank_audio]')).toBe(true)
    expect(isEmptyOrNoiseTranscript('Hello Bill')).toBe(false)
  })

  it('SentenceChunker splits streamed deltas and strips split think blocks', () => {
    const chunker = new SentenceChunker(15)
    expect(chunker.feed('<think>hmm ')).toEqual([])
    expect(chunker.feed('still thinking</think>Hi! ')).toEqual([])
    expect(chunker.feed('This is the first complete sentence. And second')).toEqual([
      'Hi! This is the first complete sentence.',
    ])
    expect(chunker.flush()).toEqual(['And second'])
  })

  it('SpeechQueue plays queued sentences sequentially and interrupts cleanly', async () => {
    const synthesized: string[] = []
    let abortedCount = 0
    const playUrls: string[] = []

    const fakeAudio = {
      src: '',
      onended: null as (() => void) | null,
      onerror: null as (() => void) | null,
      pause: vi.fn(),
      play: vi.fn(() => {
        playUrls.push(fakeAudio.src)
        return Promise.resolve()
      }),
    } as unknown as HTMLAudioElement

    let urlCounter = 0
    vi.spyOn(URL, 'createObjectURL').mockImplementation(() => `blob:q-${++urlCounter}`)
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})

    const queue = new SpeechQueue({
      synthesize: (text, signal) => {
        synthesized.push(text)
        signal?.addEventListener('abort', () => {
          abortedCount += 1
        })
        return new Promise((resolve, reject) => {
          if (text === 'Second sentence.') {
            signal?.addEventListener('abort', () => reject(new DOMException('Aborted', 'AbortError')))
            return
          }
          resolve(new Blob(['audio']))
        })
      },
      createAudio: () => fakeAudio,
    })

    queue.enqueue('First sentence.')
    queue.enqueue('Second sentence.')
    await settle()

    expect(synthesized).toEqual(['First sentence.', 'Second sentence.'])
    expect(playUrls).toEqual(['blob:q-1'])

    queue.interrupt()
    expect(abortedCount).toBe(1)
    expect(queue.isActive).toBe(false)
  })

  it('Composer shows voice call toggle when enabled and VoiceCallBar renders controls', async () => {
    const comp = mount(Composer, {
      props: { sttEnabled: true, voiceCallEnabled: true, voiceCallActive: false },
    })
    const toggleBtn = comp.get('[data-voice-call-toggle]')
    await toggleBtn.trigger('click')
    expect(comp.emitted('toggleVoiceCall')).toHaveLength(1)

    const bar = mount(VoiceCallBar, {
      props: {
        phase: 'speaking',
        handsFree: true,
        muted: false,
        speechDetected: false,
        manualRecording: false,
        micLevel: 0.4,
      },
    })
    expect(bar.get('[data-voice-call-bar]').text()).toContain('Speaking…')
    await bar.get('[data-voice-interrupt]').trigger('click')
    expect(bar.emitted('interrupt')).toHaveLength(1)
    await bar.get('[data-voice-call-end]').trigger('click')
    expect(bar.emitted('end')).toHaveLength(1)
  })

  it('Composer uses browser SpeechRecognition when sttKind is browser without calling server', async () => {
    const fetchMock = vi.fn()
    vi.stubGlobal('fetch', fetchMock)

    let instance: MockSpeechRecognition | null = null
    class MockSpeechRecognition {
      continuous = false
      interimResults = false
      lang = 'en-US'
      onresult: ((e: unknown) => void) | null = null
      onerror: ((e: unknown) => void) | null = null
      onend: (() => void) | null = null
      constructor() {
        instance = this
      }
      start = vi.fn()
      stop = vi.fn(() => this.onend?.())
      abort = vi.fn()
    }
    vi.stubGlobal('SpeechRecognition', MockSpeechRecognition)

    const wrapper = mount(Composer, { props: { sttEnabled: true, sttKind: 'browser', modelValue: '' } })
    await wrapper.get('[data-voice-mic]').trigger('click')
    expect(instance).not.toBeNull()
    expect(instance!.start).toHaveBeenCalled()

    instance!.onresult?.({
      resultIndex: 0,
      results: [{ isFinal: true, 0: { transcript: 'dictated via browser' } }],
    })
    await settle()

    expect(wrapper.emitted('update:modelValue')?.at(-1)).toEqual(['dictated via browser'])
    expect(fetchMock).not.toHaveBeenCalled()
  })

  it('MessageView passes agentId to /api/voice/speak and VoiceCard defaults to browser + edge', async () => {
    const playMock = vi.fn().mockResolvedValue(undefined)
    class MockAudio {
      src = ''
      onended: (() => void) | null = null
      onerror: (() => void) | null = null
      play = playMock
      pause = vi.fn()
    }
    vi.stubGlobal('Audio', MockAudio)
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:agent-voice')
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})

    const fetchMock = vi.fn().mockResolvedValue(
      new Response(new Blob(['mp3-bytes'], { type: 'audio/mpeg' }), { status: 200 }),
    )
    vi.stubGlobal('fetch', fetchMock)

    const msg: ChatMessage = {
      messageId: 'm2',
      threadId: 't1',
      authorId: 'bill',
      authorKind: 'Agent',
      authorName: 'Bill',
      text: 'Hello Jeff',
      at: '2026-12-06T00:00:00Z',
      turnId: null,
    }
    const msgView = mount(MessageView, { props: { message: msg, ttsEnabled: true } })
    await msgView.get('[data-listen-message]').trigger('click')
    await settle()

    const speakCall = fetchMock.mock.calls.find(([url]) => url === '/api/voice/speak')
    expect(speakCall).toBeDefined()
    expect(JSON.parse(speakCall![1].body as string)).toEqual({ text: 'Hello Jeff', agentId: 'bill' })

    stubApi({
      'GET /api/admin/voice': {
        status: 200,
        body: {
          sttEnabled: true,
          sttKind: 'browser',
          sttProvider: null,
          sttBaseUrl: null,
          sttKeySet: false,
          sttKeyLast4: null,
          sttModel: '',
          ttsEnabled: true,
          ttsKind: 'edge',
          ttsProvider: null,
          ttsBaseUrl: null,
          ttsKeySet: false,
          ttsKeyLast4: null,
          ttsModel: '',
          ttsVoice: 'en-US-AriaNeural',
          maxAudioBytes: 25 * 1024 * 1024,
          usingEnvDefaults: false,
          updatedAt: null,
        },
      },
      'GET /api/admin/provider-settings': { status: 200, body: [] },
    })

    const client = testQueryClient()
    const card = mount(VoiceCard, { global: { plugins: [queryPlugin(client)] } })
    await settle()
    expect(card.get('[data-capability-summary]').text()).toContain('Aria (US Female)')
    await card.get('[data-capability-configure]').trigger('click')
    await settle()
    expect(card.get('#voice-edge-preset').text()).toContain('Aria (US Female)')
    expect(card.find('#voice-tts-voice').exists()).toBe(false)
  })
})
