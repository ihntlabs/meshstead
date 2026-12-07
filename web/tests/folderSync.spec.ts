import { afterEach, describe, expect, it, vi } from 'vitest'
import { isIgnoredVaultPath, stripRootFolder, syncFolderToCollection } from '@/features/knowledge/folderSync'
import { stubApi } from './helpers'

describe('folderSync', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('strips root vault folder and ignores .obsidian and .trash paths', () => {
    expect(stripRootFolder('MyVault/Projects/Alpha.md')).toBe('Projects/Alpha.md')
    expect(stripRootFolder('Single.md')).toBe('Single.md')

    expect(isIgnoredVaultPath('.obsidian/workspace.json')).toBe(true)
    expect(isIgnoredVaultPath('Notes/.trash/old.md')).toBe(true)
    expect(isIgnoredVaultPath('.DS_Store')).toBe(true)
    expect(isIgnoredVaultPath('Projects/Alpha.md')).toBe(false)
  })

  it('plans delta sync and uploads only changed files while skipping binary/ignored files', async () => {
    const { fetchMock } = stubApi({
      'POST /api/knowledge/collections/col-1/sync/plan': {
        status: 200,
        body: { uploadPaths: ['Notes/new.md'], unchangedCount: 1, deletePaths: [] },
      },
      'POST /api/knowledge/collections/col-1/sync/apply': {
        status: 200,
        body: { upserted: 1, deleted: 0, queuedEmbeddings: 1 },
      },
    })

    const fileA = new File(['# Existing'], 'existing.md', { type: 'text/markdown' })
    const fileB = new File(['# New note'], 'new.md', { type: 'text/markdown' })
    const fileObsidian = new File(['{}'], 'app.json', { type: 'application/json' })
    const fileImg = new File([new Uint8Array([1, 2, 3])], 'pic.png', { type: 'image/png' })

    const result = await syncFolderToCollection('col-1', [
      { path: 'Notes/existing.md', file: fileA },
      { path: 'Notes/new.md', file: fileB },
      { path: '.obsidian/app.json', file: fileObsidian },
      { path: 'Assets/pic.png', file: fileImg },
    ])

    expect(result).toEqual({
      upserted: 1,
      unchanged: 1,
      deleted: 0,
      pdfsUploaded: 0,
      skipped: 2,
      errors: [],
    })

    const applyCalls = fetchMock.mock.calls.filter(([url]) => String(url).endsWith('/sync/apply'))
    expect(applyCalls).toHaveLength(1)
    const applyBody = JSON.parse(applyCalls[0]![1]!.body as string)
    expect(applyBody.upserts).toEqual([
      { path: 'Notes/new.md', content: '# New note', contentType: 'text/markdown' },
    ])
  })
})
