import { api } from '@/shared/api/client'

/**
 * One registered Git provider's card, as GET /api/me/git/connections answers it: the server's own display name, secret label,
 * setup help and help link, plus - where the caller has connected it - the account the provider named and when it connected.
 * No token, no token suffix, no fingerprint: an unconnected card's id, account and time are null.
 */
export type OAuthScopeOptionView = {
  id: string
  label: string
}

export type ConnectionOAuthView = {
  available: boolean
  scopeOptions: OAuthScopeOptionView[]
  supportsUpstreamRevocation?: boolean
  connectedAppsUrl?: string | null
}

export type GitConnectionView = {
  id: string | null
  kind: string
  displayName: string
  secretLabel: string
  secretHelp: string
  helpUrl: string | null
  account: string | null
  connectedAt: string | null
  oauth?: ConnectionOAuthView | null
  reconnectRequired?: boolean
  lastRefreshError?: string | null
  accessTokenExpiresAt?: string | null
  hasRefreshToken?: boolean
  connectedViaOAuth?: boolean
  supportsUpstreamRevocation?: boolean
  connectedAppsUrl?: string | null
}

/**
 * One registered non-Git service connection's card, as GET /api/me/connections answers it.
 */
export type ServiceConnectionView = {
  id: string | null
  kind: string
  displayName: string
  secretLabel: string
  secretHelp: string
  helpUrl: string | null
  addressLabel: string | null
  addressHelp: string | null
  address: string | null
  account: string | null
  connectedAt: string | null
  oauth?: ConnectionOAuthView | null
  reconnectRequired?: boolean
  lastRefreshError?: string | null
  accessTokenExpiresAt?: string | null
  hasRefreshToken?: boolean
  connectedViaOAuth?: boolean
  supportsUpstreamRevocation?: boolean
  connectedAppsUrl?: string | null
}

/** The caller's Git provider cards, one per registered kind. */
export const listGitConnections = () => api<GitConnectionView[]>('/api/me/git/connections')

/** Validates the secret with the provider and connects or replaces the caller's connection of the kind. The secret is sent once, write-only. */
export const connectGit = (kind: string, secret: string) =>
  api(`/api/me/git/connections/${encodeURIComponent(kind)}`, { method: 'PUT', body: { secret } })

/** Removes the caller's own connection by its opaque id. */
export const removeGitConnection = (id: string) => api(`/api/me/git/connections/${encodeURIComponent(id)}`, { method: 'DELETE' })

/** The caller's non-Git service connection cards, one per registered service kind. */
export const listServiceConnections = () => api<ServiceConnectionView[]>('/api/me/connections')

/** Validates the secret (and optional address) with the service and connects or replaces the caller's connection. Write-only. */
export const connectService = (kind: string, secret: string, address?: string | null) =>
  api<ServiceConnectionView>(`/api/me/connections/${encodeURIComponent(kind)}`, {
    method: 'PUT',
    body: address !== undefined && address !== null ? { secret, address } : { secret },
  })

/** Removes the caller's own non-Git service connection by its opaque id. */
export const removeServiceConnection = (id: string) => api(`/api/me/connections/${encodeURIComponent(id)}`, { method: 'DELETE' })
