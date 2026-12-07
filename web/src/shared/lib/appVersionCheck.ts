import { toast } from 'vue-sonner'

let notifiedUpdate = false

function extractMainAssetSrc(html: string): string | null {
  const match = /<script\b[^>]*\btype=["']module["'][^>]*\bsrc=["']([^"']+)["']/i.exec(html)
  return match?.[1] ?? null
}

function currentMainAssetSrc(): string | null {
  if (typeof document === 'undefined') return null
  const el = document.querySelector('script[type="module"][src*="/assets/"]')
  return el?.getAttribute('src') ?? null
}

/**
 * Checks whether the server's `index.html` now points to a newer main JS bundle than this open tab loaded.
 * Safe no-op in tests or offline environments.
 */
export async function checkForAppUpdate(): Promise<boolean> {
  const current = currentMainAssetSrc()
  if (!current || typeof fetch !== 'function') return false
  try {
    const res = await fetch('/index.html', { cache: 'no-store', credentials: 'same-origin' })
    if (!res.ok) return false
    const html = await res.text()
    const latest = extractMainAssetSrc(html)
    return Boolean(latest && latest !== current)
  } catch {
    return false
  }
}

export async function notifyIfAppUpdated(): Promise<void> {
  if (notifiedUpdate) return
  if (!(await checkForAppUpdate())) return
  notifiedUpdate = true
  toast.info('Meshstead updated', {
    description: 'Reload to use the latest version.',
    duration: Infinity,
    action: {
      label: 'Reload',
      onClick: () => window.location.reload(),
    },
  })
}
