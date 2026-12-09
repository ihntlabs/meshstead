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
    expect(wrapper.find('input[value="directory"]').exists()).toBe(true)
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
    expect(wrapper.find('input[value="directory"]').exists()).toBe(false)
    expect(wrapper.find('input[value="git"]').exists()).toBe(true)
  })
})
