import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { nextTick } from 'vue'
import Composer from '@/features/chat/components/Composer.vue'
import MessageView from '@/features/chat/components/MessageView.vue'
import type { ChatMessage } from '@/features/chat/types'
import { flush } from './helpers'

afterEach(() => {
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('Multimodal Composer & MessageView', () => {
  it('stages_local_attachments_on_new_thread_and_sends_without_text', async () => {
    vi.stubGlobal('URL', {
      ...URL,
      createObjectURL: vi.fn(() => 'blob:mock-preview'),
      revokeObjectURL: vi.fn(),
    })

    const w = mount(Composer, { attachTo: document.body })
    const sendBtn = w.get('button[aria-label="Send"]')
    expect((sendBtn.element as HTMLButtonElement).disabled).toBe(true)

    const file = new File([new Uint8Array([0x89, 0x50, 0x4e, 0x47])], 'diagram.png', { type: 'image/png' })
    const input = w.get('input[type="file"]').element as HTMLInputElement
    Object.defineProperty(input, 'files', { value: [file], configurable: true })
    await w.get('input[type="file"]').trigger('change')
    await nextTick()

    expect(w.find('[data-composer-attachments]').exists()).toBe(true)
    expect(w.get('[data-composer-attachment] img').attributes('src')).toBe('blob:mock-preview')
    expect((sendBtn.element as HTMLButtonElement).disabled).toBe(false)

    await w.get('form').trigger('submit')
    const emitted = w.emitted('send')
    expect(emitted).toHaveLength(1)
    expect(emitted![0]![0]).toBe('')
    expect((emitted![0]![1] as Array<{ fileName: string; kind: string }>)[0]!.fileName).toBe('diagram.png')
    expect((emitted![0]![1] as Array<{ fileName: string; kind: string }>)[0]!.kind).toBe('Image')
    expect(w.find('[data-composer-attachments]').exists()).toBe(false)
    w.unmount()
  })

  it('uploads_and_deletes_draft_attachment_when_thread_is_open', async () => {
    vi.stubGlobal('URL', {
      ...URL,
      createObjectURL: vi.fn(() => 'blob:mock-preview'),
      revokeObjectURL: vi.fn(),
    })
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input.toString()
      if (init?.method === 'POST' && url.endsWith('/api/threads/t1/attachments')) {
        return new Response(
          JSON.stringify({
            attachmentId: 'a'.repeat(32),
            threadId: 't1',
            fileName: 'clip.mp3',
            mediaType: 'audio/mpeg',
            kind: 'Audio',
            size: 1024,
            fileExtension: 'mp3',
            createdAt: '2026-12-03T12:00:00Z',
          }),
          { status: 201, headers: { 'Content-Type': 'application/json' } },
        )
      }
      if (init?.method === 'DELETE' && url.endsWith(`/api/threads/t1/attachments/${'a'.repeat(32)}`)) {
        return new Response(null, { status: 204 })
      }
      throw new Error(`Unexpected fetch: ${init?.method} ${url}`)
    })
    vi.stubGlobal('fetch', fetchMock)

    const w = mount(Composer, { props: { threadId: 't1' }, attachTo: document.body })
    const file = new File([new Uint8Array(1024)], 'clip.mp3', { type: 'audio/mpeg' })
    const input = w.get('input[type="file"]').element as HTMLInputElement
    Object.defineProperty(input, 'files', { value: [file], configurable: true })
    await w.get('input[type="file"]').trigger('change')
    await flush()
    await nextTick()

    expect(fetchMock).toHaveBeenCalledTimes(1)
    expect(w.text()).toContain('clip.mp3')

    await w.get('button[aria-label="Remove clip.mp3"]').trigger('click')
    await flush()
    expect(fetchMock).toHaveBeenCalledTimes(2)
    expect(w.find('[data-composer-attachments]').exists()).toBe(false)
    w.unmount()
  })

  it('renders_image_audio_and_file_attachments_in_message_stream', async () => {
    const message: ChatMessage = {
      messageId: 'm1',
      threadId: 't1',
      authorKind: 'Person',
      authorId: 'p1',
      authorName: 'Jeff',
      text: '',
      at: '2026-12-03T12:00:00Z',
      turnId: null,
      attachments: [
        { attachmentId: 'a'.repeat(32), fileName: 'chart.png', mediaType: 'image/png', kind: 'Image', size: 2048 },
        { attachmentId: 'b'.repeat(32), fileName: 'voice.mp3', mediaType: 'audio/mpeg', kind: 'Audio', size: 4096 },
        { attachmentId: 'c'.repeat(32), fileName: 'report.pdf', mediaType: 'application/pdf', kind: 'File', size: 10_240 },
      ],
    }

    const w = mount(MessageView, { props: { message, mine: true }, attachTo: document.body })
    // Empty text with attachments omits the empty prose bubble.
    expect(w.find('.message-prose').exists()).toBe(false)

    const img = w.get('[data-message-attachments] img')
    expect(img.attributes('src')).toBe(`/api/threads/t1/attachments/${'a'.repeat(32)}`)
    expect(img.attributes('alt')).toBe('chart.png')

    const audio = w.get('[data-message-attachments] audio')
    expect(audio.attributes('src')).toBe(`/api/threads/t1/attachments/${'b'.repeat(32)}`)

    const fileLink = w.get(`[data-message-attachments] a[download="report.pdf"]`)
    expect(fileLink.attributes('href')).toBe(`/api/threads/t1/attachments/${'c'.repeat(32)}`)

    // Clicking the image opens ImageViewer
    await w.get('button[aria-label="View chart.png"]').trigger('click')
    await nextTick()
    const dialog = document.querySelector('[role="dialog"]')
    expect(dialog).not.toBeNull()
    expect(dialog!.textContent).toContain('chart.png')
    w.unmount()
  })
})
