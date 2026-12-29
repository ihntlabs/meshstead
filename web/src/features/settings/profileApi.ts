import { ApiError, api } from '@/shared/api/client'

export type UnitPreference = 'Auto' | 'Imperial' | 'Metric'

export type MyProfile = {
  displayName: string
  timeZone: string
  location: string | null
  units: UnitPreference
  about: string | null
}

export type UpdateMyProfile = MyProfile

export const getMyProfile = () => api<MyProfile>('/api/me/profile')

export const updateMyProfile = (body: UpdateMyProfile) =>
  api<MyProfile>('/api/me/profile', { method: 'PUT', body })

export type MyEmailView = {
  email: string | null
  systemEmailConfigured: boolean
  emailVerified: boolean
  pendingEmail: string | null
}

export const getMyEmail = () => api<MyEmailView>('/api/me/email')

export const updateMyEmail = (email: string | null) =>
  api<MyEmailView>('/api/me/email', { method: 'PUT', body: { email } })

export const resendMyEmailVerification = () =>
  api('/api/me/email/resend-verification', { method: 'POST' })

export const cancelPendingMyEmail = () =>
  api<MyEmailView>('/api/me/email/pending', { method: 'DELETE' })

export type EmailDigestPreference = {
  enabled: boolean
  emailSet: boolean
  systemEmailConfigured: boolean
}

export const getMyEmailDigest = () => api<EmailDigestPreference>('/api/me/email-digest')

export const updateMyEmailDigest = (enabled: boolean) =>
  api<EmailDigestPreference>('/api/me/email-digest', { method: 'PUT', body: { enabled } })

const DEFAULT_DATA_EXPORT_FILENAME = 'meshstead-my-data.zip'

function parseDownloadFilename(contentDisposition: string | null): string {
  if (!contentDisposition) return DEFAULT_DATA_EXPORT_FILENAME

  const utf8Match = /filename\*\s*=\s*UTF-8''([^;\s]+)/i.exec(contentDisposition)
  if (utf8Match?.[1]) {
    try {
      const decoded = decodeURIComponent(utf8Match[1]).replace(/[/\\]/g, '').trim()
      if (decoded) return decoded
    } catch {
      // fall through to standard filename parameter
    }
  }

  const quotedMatch = /filename\s*=\s*"([^"]+)"/i.exec(contentDisposition)
  if (quotedMatch?.[1]) {
    const cleaned = quotedMatch[1].replace(/[/\\]/g, '').trim()
    if (cleaned) return cleaned
  }

  const bareMatch = /filename\s*=\s*([^;\s]+)/i.exec(contentDisposition)
  if (bareMatch?.[1]) {
    const cleaned = bareMatch[1].replace(/^["']|["']$/g, '').replace(/[/\\]/g, '').trim()
    if (cleaned) return cleaned
  }

  return DEFAULT_DATA_EXPORT_FILENAME
}

export async function downloadMyData(): Promise<{ blob: Blob; filename: string }> {
  const response = await fetch('/api/me/data-export', {
    method: 'GET',
    credentials: 'same-origin',
  })

  if (!response.ok) {
    let message =
      response.status === 429
        ? 'Too many export requests. Please wait a minute before trying again.'
        : response.statusText || `Could not download your data (${response.status}).`
    let title: string | undefined
    try {
      const problem = (await response.json()) as { title?: string; detail?: string }
      title = problem.title
      if (response.status === 429) {
        message = problem.detail || 'Too many export requests. Please wait a minute before trying again.'
      } else {
        message = problem.detail || problem.title || message
      }
    } catch {
      // non-JSON error body
    }
    throw new ApiError(response.status, message, title)
  }

  const blob = await response.blob()
  const filename = parseDownloadFilename(response.headers.get('Content-Disposition'))
  return { blob, filename }
}
