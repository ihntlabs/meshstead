import { applyDeltaSync, planDeltaSync, uploadKnowledgeFiles } from './api'

export type FolderSyncEntry = {
  path: string
  file: File
}

export type FolderSyncResult = {
  upserted: number
  unchanged: number
  deleted: number
  pdfsUploaded: number
  skipped: number
  errors: string[]
}

const TEXT_EXTENSIONS = new Set(['.md', '.markdown', '.txt', '.json', '.csv', '.html', '.htm'])
const IGNORED_SEGMENTS = new Set(['.obsidian', '.trash', '.git', 'node_modules'])
const MAX_BATCH_FILES = 25
const MAX_BATCH_BYTES = 4 * 1024 * 1024
const MAX_TEXT_FILE_BYTES = 2 * 1024 * 1024

function extensionOf(path: string): string {
  const idx = path.lastIndexOf('.')
  return idx >= 0 ? path.slice(idx).toLowerCase() : ''
}

function contentTypeFor(ext: string): string {
  switch (ext) {
    case '.md':
    case '.markdown':
      return 'text/markdown'
    case '.txt':
      return 'text/plain'
    case '.json':
      return 'application/json'
    case '.csv':
      return 'text/csv'
    case '.html':
    case '.htm':
      return 'text/html'
    default:
      return 'text/plain'
  }
}

export function stripRootFolder(rawPath: string): string {
  const normalized = rawPath.replace(/\\/g, '/').replace(/^\/+/, '')
  const firstSlash = normalized.indexOf('/')
  return firstSlash >= 0 ? normalized.slice(firstSlash + 1) : normalized
}

export function isIgnoredVaultPath(relPath: string): boolean {
  if (!relPath) return true
  const segments = relPath.split('/').filter(Boolean)
  if (segments.length === 0) return true
  for (const seg of segments) {
    if (IGNORED_SEGMENTS.has(seg.toLowerCase()) || seg.startsWith('.')) return true
  }
  return false
}

export async function sha256Hex(text: string): Promise<string> {
  const subtle = globalThis.crypto?.subtle
  if (!subtle) return ''
  try {
    const bytes = new TextEncoder().encode(text)
    const digest = await subtle.digest('SHA-256', bytes)
    return Array.from(new Uint8Array(digest))
      .map((b) => b.toString(16).padStart(2, '0'))
      .join('')
  } catch {
    return ''
  }
}

export function entriesFromFileList(files: File[]): FolderSyncEntry[] {
  const hasRelativePaths = files.some((f) => (f as File & { webkitRelativePath?: string }).webkitRelativePath?.includes('/'))
  return files.map((file) => {
    const rel = (file as File & { webkitRelativePath?: string }).webkitRelativePath
    const path = hasRelativePaths && rel ? stripRootFolder(rel) : file.name
    return { path, file }
  })
}

type WebkitEntry = {
  isFile: boolean
  isDirectory: boolean
  name: string
  fullPath: string
  file: (cb: (file: File) => void, err?: (e: unknown) => void) => void
  createReader: () => { readEntries: (cb: (entries: WebkitEntry[]) => void, err?: (e: unknown) => void) => void }
}

async function readDirectoryEntry(entry: WebkitEntry, prefix: string, out: FolderSyncEntry[]): Promise<void> {
  if (entry.isFile) {
    const file = await new Promise<File>((resolve, reject) => entry.file(resolve, reject))
    const path = prefix ? `${prefix}/${entry.name}` : entry.name
    out.push({ path, file })
    return
  }

  if (entry.isDirectory) {
    if (IGNORED_SEGMENTS.has(entry.name.toLowerCase()) || entry.name.startsWith('.')) return
    const reader = entry.createReader()
    const nextPrefix = prefix ? `${prefix}/${entry.name}` : entry.name
    while (true) {
      const batch = await new Promise<WebkitEntry[]>((resolve, reject) => reader.readEntries(resolve, reject))
      if (batch.length === 0) break
      for (const child of batch) {
        await readDirectoryEntry(child, nextPrefix, out)
      }
    }
  }
}

export async function collectDroppedFolderEntries(
  dataTransfer: DataTransfer,
): Promise<{ isDirectoryDrop: boolean; entries: FolderSyncEntry[]; files: File[] }> {
  const items = Array.from(dataTransfer.items ?? [])
  const webkitEntries = items
    .map((item) => ((item as DataTransferItem & { webkitGetAsEntry?: () => unknown }).webkitGetAsEntry?.() ?? null) as WebkitEntry | null)
    .filter((e): e is WebkitEntry => e !== null)

  const hasDirectory = webkitEntries.some((e) => e.isDirectory)
  if (!hasDirectory) {
    const files = Array.from(dataTransfer.files ?? [])
    return { isDirectoryDrop: false, entries: entriesFromFileList(files), files }
  }

  const out: FolderSyncEntry[] = []
  for (const entry of webkitEntries) {
    if (entry.isDirectory) {
      // Strip the top-level dropped vault folder name so relative paths match the vault contents.
      const reader = entry.createReader()
      while (true) {
        const batch = await new Promise<WebkitEntry[]>((resolve, reject) => reader.readEntries(resolve, reject))
        if (batch.length === 0) break
        for (const child of batch) {
          await readDirectoryEntry(child, '', out)
        }
      }
    } else if (entry.isFile) {
      await readDirectoryEntry(entry, '', out)
    }
  }
  return { isDirectoryDrop: true, entries: out, files: out.map((e) => e.file) }
}

export async function syncFolderToCollection(
  collectionId: string,
  entries: FolderSyncEntry[],
  options?: { deleteMissing?: boolean },
): Promise<FolderSyncResult> {
  const textItems: { path: string; content: string; sha256: string; contentType: string; bytes: number }[] = []
  const pdfFiles: File[] = []
  const errors: string[] = []
  let skipped = 0

  for (const entry of entries) {
    const cleanPath = entry.path.replace(/\\/g, '/').replace(/^\/+/, '')
    if (isIgnoredVaultPath(cleanPath)) {
      skipped++
      continue
    }

    const ext = extensionOf(cleanPath)
    if (ext === '.pdf') {
      pdfFiles.push(entry.file)
      continue
    }
    if (!TEXT_EXTENSIONS.has(ext)) {
      skipped++
      continue
    }
    if (entry.file.size > MAX_TEXT_FILE_BYTES) {
      errors.push(`${cleanPath}: exceeds 2 MB text file limit.`)
      skipped++
      continue
    }

    const content = await entry.file.text()
    const sha256 = await sha256Hex(content)
    textItems.push({
      path: cleanPath,
      content,
      sha256,
      contentType: contentTypeFor(ext),
      bytes: entry.file.size,
    })
  }

  let upserted = 0
  let unchanged = 0
  let deleted = 0
  let pdfsUploaded = 0

  if (textItems.length > 0 || options?.deleteMissing) {
    const plan = await planDeltaSync(collectionId, {
      files: textItems.map((t) => ({ path: t.path, sha256: t.sha256 })),
      deleteMissing: options?.deleteMissing ?? false,
    })
    unchanged = plan.unchangedCount

    const uploadSet = new Set(plan.uploadPaths)
    const toUpload = textItems.filter((t) => uploadSet.has(t.path))

    let batch: { path: string; content: string; contentType: string }[] = []
    let batchBytes = 0

    for (const item of toUpload) {
      if (batch.length > 0 && (batch.length >= MAX_BATCH_FILES || batchBytes + item.bytes > MAX_BATCH_BYTES)) {
        const res = await applyDeltaSync(collectionId, { upserts: batch })
        upserted += res.upserted
        batch = []
        batchBytes = 0
      }
      batch.push({ path: item.path, content: item.content, contentType: item.contentType })
      batchBytes += item.bytes
    }

    if (batch.length > 0 || plan.deletePaths.length > 0) {
      const res = await applyDeltaSync(collectionId, {
        upserts: batch.length > 0 ? batch : undefined,
        deletes: plan.deletePaths.length > 0 ? plan.deletePaths : undefined,
      })
      upserted += res.upserted
      deleted += res.deleted
    }
  }

  if (pdfFiles.length > 0) {
    const pdfRes = await uploadKnowledgeFiles(collectionId, pdfFiles)
    pdfsUploaded = pdfRes.uploaded
    skipped += pdfRes.skipped
    errors.push(...pdfRes.errors)
  }

  return { upserted, unchanged, deleted, pdfsUploaded, skipped, errors }
}
