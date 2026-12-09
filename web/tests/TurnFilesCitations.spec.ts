import { flushPromises, mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import TurnFiles from '@/features/chat/components/TurnFiles.vue'
import type { TurnPart } from '@/features/chat/types'

function citationPart(id: string, collectionId: string, path: string, title: string, headingPath?: string): TurnPart {
  return {
    threadId: 'thread-1',
    turnId: 'turn-1',
    seq: 1,
    at: '2026-01-01T00:00:00Z',
    part: {
      partId: id,
      kind: 'knowledge-citation',
      kindVersion: 1,
      callId: 'call-1',
      summary: `Source: Scouting America · ${title}`,
      data: {
        collectionId,
        collectionSlug: 'scouting-america',
        collectionName: 'Scouting America',
        path,
        title,
        headingPath: headingPath ?? null,
      },
    },
  }
}

describe('TurnFiles knowledge citations', () => {
  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('renders deduplicated citation pills and loads document content on click', async () => {
    const fetchMock = vi.fn(async () =>
      new Response(
        JSON.stringify({
          id: 'doc-1',
          collectionId: 'col-1',
          path: 'ranks/eagle.md',
          title: 'Eagle Scout',
          sourceUrl: null,
          contentType: 'text/markdown',
          content: '# Eagle Scout\n\nEarn 21 merit badges.',
          tags: ['ranks'],
          aliases: [],
          links: [],
          byteCount: 40,
          chunkCount: 1,
          updatedAt: '2026-01-01T00:00:00Z',
        }),
        { status: 200, headers: { 'content-type': 'application/json' } },
      ),
    )
    vi.stubGlobal('fetch', fetchMock)

    const wrapper = mount(TurnFiles, {
      props: {
        threadId: 'thread-1',
        parts: [
          citationPart('kc-1', 'col-1', 'ranks/eagle.md', 'Eagle Scout', 'Requirement 3'),
          citationPart('kc-2', 'col-1', 'ranks/eagle.md', 'Eagle Scout', 'Requirement 3'),
          citationPart('kc-3', 'col-1', 'merit-badges/camping.md', 'Camping'),
        ],
      },
    })

    const pills = wrapper.findAll('[data-citation-pill]')
    expect(pills).toHaveLength(2)
    expect(wrapper.text()).toContain('Eagle Scout')
    expect(wrapper.text()).toContain('§ Requirement 3')
    expect(wrapper.text()).toContain('Camping')

    await pills[0].trigger('click')
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledWith(
      '/api/knowledge/collections/col-1/documents/content?path=ranks%2Feagle.md',
      expect.anything(),
    )
  })
})
