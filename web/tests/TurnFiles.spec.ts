import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { nextTick } from 'vue'
import TurnFiles from '@/features/chat/components/TurnFiles.vue'
import type { TurnPart } from '@/features/chat/types'
import { flush } from './helpers'

/** A version 1 file part for thread t1, artifact a1; `over` replaces fields of the file's data. */
const file = (over: Record<string, unknown> = {}): TurnPart => ({
  threadId: 't1',
  turnId: 'u1',
  seq: 1,
  at: '2026-11-12T20:15:00Z',
  part: {
    partId: 'p1',
    kind: 'file',
    kindVersion: 1,
    callId: null,
    summary: 'File: chart.png, 83 KB, from Jules\u2019 workspace',
    data: {
      artifactId: 'a1',
      title: 'chart.png',
      mediaType: 'image/png',
      size: 85_000,
      sha256: 'f'.repeat(64),
      display: 'image',
      source: false,
      provenance: { class: 'supplied', by: 'workspace', tool: null, label: 'From Jules\u2019 workspace' },
      ...over,
    },
  },
})

afterEach(() => {
  vi.unstubAllGlobals()
})

describe('TurnFiles', () => {
  it('an_image_part_shows_inline_and_opens_the_viewer_with_title_label_and_download', async () => {
    const w = mount(TurnFiles, { props: { threadId: 't1', parts: [file()] }, attachTo: document.body })
    const img = w.get('img')
    expect(img.attributes('src')).toBe('/api/threads/t1/artifacts/a1')
    expect(img.attributes('alt')).toBe('chart.png')
    expect(img.attributes('referrerpolicy')).toBe('no-referrer')
    expect(img.attributes('loading')).toBe('lazy')
    // The provenance label sits under the picture.
    expect(w.text()).toContain('From Jules\u2019 workspace')
    await w.get('button').trigger('click')
    await nextTick()
    const dialog = document.querySelector('[role="dialog"]')
    expect(dialog).not.toBeNull()
    expect(dialog!.textContent).toContain('chart.png')
    expect(dialog!.textContent).toContain('From Jules\u2019 workspace')
    const download = dialog!.querySelector('a[download="chart.png"]')
    expect(download).not.toBeNull()
    expect(download!.getAttribute('href')).toBe('/api/threads/t1/artifacts/a1')
    w.unmount()
  })

  it('a_text_part_previews_forty_lines_and_shows_all_on_request', async () => {
    const lines = Array.from({ length: 50 }, (_, i) => `line ${i + 1}`)
    const fetchMock = vi.fn(async () => new Response(lines.join('\n'), { status: 200 }))
    vi.stubGlobal('fetch', fetchMock)
    const w = mount(TurnFiles, {
      props: {
        threadId: 't1',
        parts: [file({ title: 'notes.txt', mediaType: 'text/plain', display: 'text', size: 300 })],
      },
    })
    await flush()
    expect(fetchMock).toHaveBeenCalledWith('/api/threads/t1/artifacts/a1', { credentials: 'same-origin' })
    const pre = w.get('pre')
    expect(pre.text()).toContain('line 40')
    expect(pre.text()).not.toContain('line 41')
    expect(w.text()).toContain('notes.txt')
    expect(w.text()).toContain('From Jules\u2019 workspace')
    expect(w.get('a[download="notes.txt"]').attributes('href')).toBe('/api/threads/t1/artifacts/a1')
    await w.get('button').trigger('click')
    expect(w.get('pre').text()).toContain('line 50')
  })

  it('a_text_file_is_fetched_only_when_it_first_comes_into_view', async () => {
    // An observer the test drives: `show` reports the observed card as visible, as scrolling to it would.
    const observers: { callback: IntersectionObserverCallback; targets: Element[]; disconnected: boolean }[] = []
    class FakeObserver {
      entry: (typeof observers)[number]
      constructor(callback: IntersectionObserverCallback) {
        this.entry = { callback, targets: [], disconnected: false }
        observers.push(this.entry)
      }
      observe(el: Element) { this.entry.targets.push(el) }
      disconnect() { this.entry.disconnected = true }
    }
    vi.stubGlobal('IntersectionObserver', FakeObserver)
    const show = (i: number) =>
      observers[i]!.callback(observers[i]!.targets.map((target) => ({ target, isIntersecting: true }) as IntersectionObserverEntry), {} as IntersectionObserver)
    const fetchMock = vi.fn(async () => new Response('the words', { status: 200 }))
    vi.stubGlobal('fetch', fetchMock)
    const text = (artifactId: string, partId: string): TurnPart => {
      const p = file({ artifactId, title: `${artifactId}.txt`, mediaType: 'text/plain', display: 'text', size: 9 })
      return { ...p, part: { ...p.part, partId } }
    }

    const w = mount(TurnFiles, { props: { threadId: 't1', parts: [text('a1', 'p1'), text('a2', 'p2')] } })
    await flush()
    // Opened, not yet seen: nothing fetched.
    expect(fetchMock).not.toHaveBeenCalled()

    show(1)
    await flush()
    expect(fetchMock.mock.calls).toEqual([['/api/threads/t1/artifacts/a2', { credentials: 'same-origin' }]])
    expect(w.findAll('pre').map((p) => p.text())).toEqual(['the words'])
    // Once is enough: the observer stops watching.
    expect(observers[1]!.disconnected).toBe(true)

    // Control: the other comes into view, and is fetched then.
    show(0)
    await flush()
    expect(fetchMock).toHaveBeenCalledTimes(2)
    expect(fetchMock).toHaveBeenLastCalledWith('/api/threads/t1/artifacts/a1', { credentials: 'same-origin' })
  })

  it('a_download_part_is_a_row_with_name_size_label_and_download', () => {
    const w = mount(TurnFiles, {
      props: {
        threadId: 't1',
        parts: [file({ title: 'archive.zip', mediaType: 'application/octet-stream', display: 'download', size: 3_355_443 })],
      },
    })
    const download = w.get('a[download]')
    expect(download.text()).toBe('Download')
    expect(download.attributes('href')).toBe('/api/threads/t1/artifacts/a1')
    expect(download.attributes('download')).toBe('archive.zip')
    expect(w.text()).toContain('archive.zip')
    expect(w.text()).toContain('3.2 MB')
    expect(w.text()).toContain('From Jules\u2019 workspace')
    expect(w.find('img').exists()).toBe(false)
    expect(w.find('pre').exists()).toBe(false)
  })

  it('an_unknown_kind_draws_its_summary', () => {
    const part = { ...file(), part: { ...file().part, kind: 'tool', data: null, summary: 'Looked the thing up' } }
    const w = mount(TurnFiles, { props: { threadId: 't1', parts: [part] } })
    expect(w.text()).toContain('Looked the thing up')
    expect(w.find('img').exists()).toBe(false)
    expect(w.find('pre').exists()).toBe(false)
    expect(w.find('a').exists()).toBe(false)
  })

  it('a_title_with_markup_is_drawn_as_text', () => {
    const w = mount(TurnFiles, { props: { threadId: 't1', parts: [file({ title: '<img src=x onerror=alert(1)>' })] } })
    // The title is drawn as the picture's alt text: the markup is words, not an element.
    expect(w.get('img').attributes('alt')).toBe('<img src=x onerror=alert(1)>')
    // The one img is the thumbnail; the markup in the title drew no extra element.
    expect(w.findAll('img').length).toBe(1)
    expect(w.find('img[onerror]').exists()).toBe(false)
  })

  it('image_wrapper_button_preserves_auto_height_on_coarse_touch_pointers', () => {
    const w = mount(TurnFiles, { props: { threadId: 't1', parts: [file()] } })
    const btnClasses = w.get('button').classes()
    expect(btnClasses).toContain('pointer-coarse:h-auto')
    expect(btnClasses).not.toContain('pointer-coarse:h-11')
  })

  it('an_svg_text_part_renders_as_a_sanitized_blob_image_with_source_toggle', async () => {
    const svg = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 100 50"><script>alert(1)</script><rect width="100" height="50" fill="white"/></svg>'
    vi.stubGlobal('fetch', vi.fn(async () => new Response(svg, { status: 200 })))
    const createSpy = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:https://meshstead.test/svg-1')
    const revokeSpy = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})

    const w = mount(TurnFiles, {
      props: {
        threadId: 't1',
        parts: [file({ title: 'LaFollette hourly weather forecast', mediaType: 'text/plain', display: 'text', source: true, size: svg.length })],
      },
      attachTo: document.body,
    })
    await flush()

    expect(createSpy).toHaveBeenCalledTimes(1)
    const img = w.get('img')
    expect(img.attributes('src')).toBe('blob:https://meshstead.test/svg-1')
    expect(img.attributes('alt')).toBe('LaFollette hourly weather forecast')
    expect(w.find('pre').exists()).toBe(false)
    expect(w.find('svg').exists()).toBe(false)

    const viewBtn = w.get('button[aria-label="View LaFollette hourly weather forecast"]')
    expect(viewBtn.classes()).toContain('pointer-coarse:h-auto')

    await viewBtn.trigger('click')
    await flush()
    expect(document.body.querySelector('a[aria-label="Open in new tab"]')).toBeNull()

    await w.get('[data-svg-toggle]').trigger('click')
    await flush()
    expect(w.find('pre').exists()).toBe(true)
    expect(w.get('pre').text()).toContain('<svg')

    w.unmount()
    expect(revokeSpy).toHaveBeenCalledWith('blob:https://meshstead.test/svg-1')
  })
})
