import { api } from '@/shared/api/client'

/**
 * One registered Git provider's card, as GET /api/me/git/connections answers it: the server's own display name, secret label,
 * setup help and help link, plus - where the caller has connected it - the account the provider named and when it connected.
 * No token, no token suffix, no fingerprint: an unconnected card's id, account and time are null.
 */
export type GitConnectionView = {
  id: string | null
  kind: string
  displayName: string
  secretLabel: string
  secretHelp: string
  helpUrl: string | null
  account: string | null
  connectedAt: string | null
}

/** The caller's Git provider cards, one per registered kind. */
export const listGitConnections = () => api<GitConnectionView[]>('/api/me/git/connections')

/** Validates the secret with the provider and connects or replaces the caller's connection of the kind. The secret is sent once, write-only. */
export const connectGit = (kind: string, secret: string) =>
  api(`/api/me/git/connections/${encodeURIComponent(kind)}`, { method: 'PUT', body: { secret } })

/** Removes the caller's own connection by its opaque id. */
export const removeGitConnection = (id: string) => api(`/api/me/git/connections/${encodeURIComponent(id)}`, { method: 'DELETE' })
