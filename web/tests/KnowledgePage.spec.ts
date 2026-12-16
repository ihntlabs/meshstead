import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import KnowledgePage from '@/features/knowledge/pages/KnowledgePage.vue'

describe('KnowledgePage', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('renders collections, documents with tags, search tester, and sync source editor', async () => {
    const colId = '11111111-1111-1111-1111-111111111111'
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input)
        if (url === '/api/knowledge/capabilities') {
          return new Response(
            JSON.stringify({
              directorySyncEnabled: true,
              embeddingsEnabled: true,
              embeddingsProvider: 'ollama',
              embeddingsModel: 'nomic-embed-text',
            }),
            {
              status: 200,
              headers: { 'content-type': 'application/json' },
            },
          )
        }
        if (url === '/api/knowledge/collections') {
          return new Response(
            JSON.stringify([
              {
                id: colId,
                slug: 'eng-vault',
                name: 'Engineering Vault',
                description: 'Runbooks and ADRs',
                scopeKind: 'Org',
                ownerPersonId: null,
                groupIds: [],
                canManage: true,
                documentCount: 1,
                chunkCount: 3,
                totalBytes: 1024,
                source: {
                  kind: 'directory',
                  directoryPath: '/vaults/eng',
                  gitRepoUrl: null,
                  gitBranch: null,
                  pathPrefix: null,
                  hasAuthToken: false,
                  authTokenLast4: null,
                  hasWebhookSecret: false,
                  ignoreGlobs: ['.obsidian/**'],
                  syncIntervalMinutes: 15,
                  writebackSubfolder: 'Inbox',
                  lastSyncedAt: null,
                  lastSyncError: null,
                  lastSyncSummary: null,
                },
                createdAt: '2026-01-01T00:00:00Z',
                updatedAt: '2026-01-01T00:00:00Z',
              },
            ]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.startsWith(`/api/knowledge/collections/${colId}/documents`)) {
          return new Response(
            JSON.stringify([
              {
                id: '22222222-2222-2222-2222-222222222222',
                collectionId: colId,
                path: 'runbooks/deploy.md',
                title: 'Deploy Runbook',
                sourceUrl: null,
                contentType: 'text/markdown',
                tags: ['ops', 'deploy'],
                aliases: [],
                links: ['Rollback'],
                byteCount: 1024,
                chunkCount: 3,
                updatedAt: '2026-01-01T00:00:00Z',
              },
            ]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        return new Response(JSON.stringify([]), { status: 200, headers: { 'content-type': 'application/json' } })
      }),
    )

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = mount(KnowledgePage, {
      global: {
        plugins: [[VueQueryPlugin, { queryClient: qc }]],
        stubs: { RouterLink: { template: '<a><slot /></a>' } },
      },
    })
    await flushPromises()

    expect(wrapper.text()).toContain('Engineering Vault')
    expect(wrapper.text()).toContain('Hybrid search (FTS + Vector · nomic-embed-text)')
    expect(wrapper.text()).toContain('directory')
    expect(wrapper.text()).toContain('Deploy Runbook')
    expect(wrapper.text()).toContain('#ops')
    expect(wrapper.text()).toContain('Search tester')
    expect(wrapper.text()).toContain('Sync now')
    expect(wrapper.text()).toContain('Re-embed')
    expect(wrapper.find('[role="radio"][value="directory"]').exists()).toBe(true)
  })

  it('hides Directory sync option when server capabilities disable it for manual collections', async () => {
    const colId = '11111111-1111-1111-1111-111111111111'
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input)
        if (url === '/api/knowledge/capabilities') {
          return new Response(
            JSON.stringify({
              directorySyncEnabled: false,
              embeddingsEnabled: false,
              embeddingsProvider: null,
              embeddingsModel: null,
            }),
            {
              status: 200,
              headers: { 'content-type': 'application/json' },
            },
          )
        }
        if (url === '/api/knowledge/collections') {
          return new Response(
            JSON.stringify([
              {
                id: colId,
                slug: 'scouting-america',
                name: 'Scouting America',
                description: 'Ranks and merit badges',
                scopeKind: 'Org',
                ownerPersonId: null,
                groupIds: [],
                canManage: true,
                documentCount: 0,
                chunkCount: 0,
                totalBytes: 0,
                source: {
                  kind: 'manual',
                  directoryPath: null,
                  gitRepoUrl: null,
                  gitBranch: null,
                  pathPrefix: null,
                  hasAuthToken: false,
                  authTokenLast4: null,
                  hasWebhookSecret: false,
                  ignoreGlobs: [],
                  syncIntervalMinutes: 15,
                  writebackSubfolder: null,
                  lastSyncedAt: null,
                  lastSyncError: null,
                  lastSyncSummary: null,
                },
                createdAt: '2026-01-01T00:00:00Z',
                updatedAt: '2026-01-01T00:00:00Z',
              },
            ]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        return new Response(JSON.stringify([]), { status: 200, headers: { 'content-type': 'application/json' } })
      }),
    )

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = mount(KnowledgePage, {
      global: {
        plugins: [[VueQueryPlugin, { queryClient: qc }]],
        stubs: { RouterLink: { template: '<a><slot /></a>' } },
      },
    })
    await flushPromises()

    expect(wrapper.text()).toContain('Scouting America')
    expect(wrapper.text()).toContain('Full-text search only')
    expect(wrapper.text()).toContain('Import / sync folder')
    const reembedBtn = wrapper.findAll('button').find((b) => b.text().includes('Re-embed'))
    expect(reembedBtn?.attributes('disabled')).toBeDefined()
    expect(wrapper.find('[role="radio"][value="directory"]').exists()).toBe(false)
    expect(wrapper.find('[role="radio"][value="git"]').exists()).toBe(true)
  })

  it('confirms before deleting a collection or document', async () => {
    const calls: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input)
        const method = (init?.method ?? 'GET').toUpperCase()
        calls.push(`${method} ${url}`)
        if (url.endsWith('/api/knowledge/capabilities')) {
          return new Response(JSON.stringify({ directorySyncEnabled: false, embeddingsEnabled: false, embeddingsModel: null }), {
            status: 200,
            headers: { 'content-type': 'application/json' },
          })
        }
        if (url.endsWith('/api/knowledge/collections')) {
          return new Response(
            JSON.stringify([
              {
                id: 'col1',
                name: 'Handbook',
                description: null,
                canManage: true,
                visibility: 'org',
                documentCount: 1,
                source: {
                  kind: 'manual',
                  directoryPath: null,
                  gitRepoUrl: null,
                  gitBranch: null,
                  pathPrefix: null,
                  hasAuthToken: false,
                  authTokenLast4: null,
                  hasWebhookSecret: false,
                  ignoreGlobs: [],
                  syncIntervalMinutes: 15,
                  writebackSubfolder: null,
                  lastSyncedAt: null,
                  lastSyncError: null,
                  lastSyncSummary: null,
                },
                createdAt: '2026-01-01T00:00:00Z',
                updatedAt: '2026-01-01T00:00:00Z',
              },
            ]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.includes('/api/knowledge/collections/col1/documents/content')) {
          return new Response(
            JSON.stringify({
              id: 'doc1',
              collectionId: 'col1',
              path: 'notes/intro.md',
              title: 'Intro',
              content: 'Hello',
              tags: [],
              aliases: [],
              links: [],
              updatedAt: '2026-01-01T00:00:00Z',
            }),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.includes('/api/knowledge/collections/col1/documents')) {
          return new Response(
            JSON.stringify([
              {
                id: 'doc1',
                collectionId: 'col1',
                path: 'notes/intro.md',
                title: 'Intro',
                tags: [],
                aliases: [],
                updatedAt: '2026-01-01T00:00:00Z',
              },
            ]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (method === 'DELETE') {
          return new Response(null, { status: 204 })
        }
        return new Response(JSON.stringify([]), { status: 200, headers: { 'content-type': 'application/json' } })
      }),
    )

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = mount(KnowledgePage, {
      global: {
        plugins: [[VueQueryPlugin, { queryClient: qc }]],
        stubs: { RouterLink: { template: '<a><slot /></a>' } },
      },
      attachTo: document.body,
    })
    await flushPromises()

    await wrapper.get('[data-delete-collection]').trigger('click')
    await flushPromises()
    expect(calls.some((c) => c.startsWith('DELETE '))).toBe(false)

    const confirmCollectionBtn = document.body.querySelector('[data-testid="confirm-delete-collection"]') as HTMLButtonElement
    expect(confirmCollectionBtn).toBeTruthy()
    confirmCollectionBtn.click()
    await flushPromises()
    expect(calls.some((c) => c.startsWith('DELETE ') && c.includes('/api/knowledge/collections/col1'))).toBe(true)

    const docBtn = wrapper.findAll('button').find((b) => b.text().includes('Intro'))!
    await docBtn.trigger('click')
    await flushPromises()
    await flushPromises()

    const deleteDocBtn = document.body.querySelector('[data-delete-document]') as HTMLButtonElement
    expect(deleteDocBtn).toBeTruthy()
    deleteDocBtn.click()
    await flushPromises()
    expect(calls.some((c) => c.startsWith('DELETE ') && c.includes('notes%2Fintro.md'))).toBe(false)

    const confirmDocBtn = document.body.querySelector('[data-testid="confirm-delete-document"]') as HTMLButtonElement
    expect(confirmDocBtn).toBeTruthy()
    confirmDocBtn.click()
    await flushPromises()
    expect(calls.some((c) => c.startsWith('DELETE ') && c.includes('documents'))).toBe(true)

    wrapper.unmount()
  })

  it('displays document chunks & embedding status, triggers document re-embed, and clips a URL', async () => {
    const colId = '11111111-1111-1111-1111-111111111111'
    const clippedPayloads: unknown[] = []
    let reembedCalled = false

    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input)
        const method = (init?.method ?? 'GET').toUpperCase()
        if (url === '/api/knowledge/capabilities') {
          return new Response(
            JSON.stringify({
              directorySyncEnabled: false,
              embeddingsEnabled: true,
              embeddingsProvider: 'ollama',
              embeddingsModel: 'nomic-embed-text',
            }),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url === '/api/knowledge/collections') {
          return new Response(
            JSON.stringify([
              {
                id: colId,
                slug: 'notes',
                name: 'Notes',
                description: '',
                scopeKind: 'Personal',
                ownerPersonId: 'u1',
                groupIds: [],
                canManage: true,
                documentCount: 1,
                chunkCount: 2,
                totalBytes: 512,
                source: {
                  kind: 'manual',
                  hasAuthToken: false,
                  hasWebhookSecret: false,
                  ignoreGlobs: [],
                  syncIntervalMinutes: 15,
                },
                createdAt: '2026-01-01T00:00:00Z',
                updatedAt: '2026-01-01T00:00:00Z',
              },
            ]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.includes(`/api/knowledge/collections/${colId}/documents/content`)) {
          return new Response(
            JSON.stringify({
              id: 'doc1',
              collectionId: colId,
              path: 'notes/intro.md',
              title: 'Intro',
              sourceUrl: 'https://example.com/intro',
              contentType: 'text/markdown',
              content: '# Intro\nHello world',
              contentHash: 'abc',
              tags: ['guide'],
              aliases: [],
              links: [],
              byteCount: 20,
              chunkCount: 2,
              updatedAt: '2026-01-01T00:00:00Z',
            }),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.includes(`/api/knowledge/collections/${colId}/documents/chunks`)) {
          return new Response(
            JSON.stringify({
              documentId: 'doc1',
              path: 'notes/intro.md',
              embeddingsConfigured: true,
              activeEmbeddingKey: 'ollama/nomic-embed-text/768',
              totalChunks: 2,
              embeddedChunks: 1,
              staleChunks: 1,
              chunks: [
                {
                  id: 'ch1',
                  chunkIndex: 0,
                  headingPath: 'Intro',
                  tags: ['guide'],
                  text: 'Chunk one text',
                  charCount: 14,
                  status: 'embedded',
                  embeddingKey: 'ollama/nomic-embed-text/768',
                  dimensions: 768,
                },
                {
                  id: 'ch2',
                  chunkIndex: 1,
                  headingPath: 'Intro > Details',
                  tags: [],
                  text: 'Chunk two text',
                  charCount: 14,
                  status: 'stale',
                  embeddingKey: 'openai/text-embedding-3-small/1536',
                  dimensions: 1536,
                },
              ],
            }),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.includes(`/api/knowledge/collections/${colId}/documents/reembed`) && method === 'POST') {
          reembedCalled = true
          return new Response(JSON.stringify({ queued: 1 }), { status: 200, headers: { 'content-type': 'application/json' } })
        }
        if (url === `/api/knowledge/collections/${colId}/clip-url` && method === 'POST') {
          clippedPayloads.push(JSON.parse(String(init?.body)))
          return new Response(
            JSON.stringify({
              id: 'doc2',
              collectionId: colId,
              path: 'clips/article.md',
              title: 'Article',
              sourceUrl: 'https://example.com/article',
              contentType: 'text/markdown',
              content: '# Article\nBody',
              contentHash: 'def',
              tags: ['web'],
              aliases: [],
              links: [],
              byteCount: 14,
              chunkCount: 1,
              updatedAt: '2026-01-01T00:00:00Z',
            }),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        if (url.startsWith(`/api/knowledge/collections/${colId}/documents`)) {
          return new Response(
            JSON.stringify([
              {
                id: 'doc1',
                collectionId: colId,
                path: 'notes/intro.md',
                title: 'Intro',
                sourceUrl: 'https://example.com/intro',
                contentType: 'text/markdown',
                tags: ['guide'],
                aliases: [],
                links: [],
                byteCount: 20,
                chunkCount: 2,
                updatedAt: '2026-01-01T00:00:00Z',
              },
            ]),
            { status: 200, headers: { 'content-type': 'application/json' } },
          )
        }
        return new Response(JSON.stringify([]), { status: 200, headers: { 'content-type': 'application/json' } })
      }),
    )

    const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const wrapper = mount(KnowledgePage, {
      global: {
        plugins: [[VueQueryPlugin, { queryClient: qc }]],
        stubs: { RouterLink: { template: '<a><slot /></a>' } },
      },
      attachTo: document.body,
    })
    await flushPromises()

    // Open document viewer and switch to Chunks & Embeddings tab
    const docBtn = wrapper.findAll('button').find((b) => b.text().includes('Intro'))!
    await docBtn.trigger('click')
    await flushPromises()
    await flushPromises()

    const chunksTab = document.body.querySelector<HTMLButtonElement>('[data-doc-chunks-tab]')!
    chunksTab.click()
    await vi.dynamicImportSettled()
    await flushPromises()
    await flushPromises()

    const panel = document.body.querySelector('[data-doc-chunks-panel]')!
    expect(panel.textContent).toContain('2 chunks')
    expect(panel.textContent).toContain('1 embedded')
    expect(panel.textContent).toContain('1 stale')
    expect(panel.textContent).toContain('ollama/nomic-embed-text/768')
    expect(panel.textContent).toContain('Chunk one text')
    expect(panel.textContent).toContain('Chunk two text')

    const reembedBtn = document.body.querySelector<HTMLButtonElement>('[data-reembed-document]')!
    reembedBtn.click()
    await flushPromises()
    expect(reembedCalled).toBe(true)

    // Close document viewer and open URL clipper
    const closeBtn = Array.from(document.body.querySelectorAll('button')).find((b) => b.textContent?.trim() === 'Close')!
    closeBtn.click()
    await flushPromises()

    await wrapper.get('[data-clip-url-btn]').trigger('click')
    await flushPromises()

    const urlInput = document.body.querySelector<HTMLInputElement>('[data-clip-url-input]')!
    urlInput.value = 'https://example.com/article'
    urlInput.dispatchEvent(new Event('input'))
    const tagsInput = document.body.querySelector<HTMLInputElement>('[data-clip-tags-input]')!
    tagsInput.value = 'web, #docs'
    tagsInput.dispatchEvent(new Event('input'))
    await flushPromises()

    const clipForm = document.body.querySelector<HTMLButtonElement>('[data-clip-submit]')!.closest('form')!
    clipForm.dispatchEvent(new Event('submit'))
    await flushPromises()

    expect(clippedPayloads.length).toBe(1)
    expect(clippedPayloads[0]).toEqual({
      url: 'https://example.com/article',
      tags: ['web', 'docs'],
    })

    wrapper.unmount()
  })
})
