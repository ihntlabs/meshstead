import { api } from '@/shared/api/client'

export type OidcPublicStatus = {
  enabled: boolean
  displayName: string | null
  ssoOnly?: boolean
}

export type MyOidcStatus = {
  providerEnabled: boolean
  providerDisplayName: string | null
  linked: boolean
  email: string | null
  displayName: string | null
  linkedAt: string | null
  canUnlink: boolean
}

export type OidcAdminView = {
  configured: boolean
  enabled: boolean
  ssoOnly?: boolean
  unlinkedActiveMemberCount?: number
  oidcOnlyMemberCount?: number
  providerDisplay: string
  issuerUrl: string
  clientId: string
  clientSecretSet: boolean
  clientSecretLast4: string | null
  scopes: string[]
  allowedEmailDomains: string[]
  autoProvisionUsers: boolean
  callbackUrl: string
  updatedAt: string | null
}

export type PutAdminOidc = {
  enabled: boolean
  ssoOnly: boolean
  displayName: string
  issuerUrl: string
  clientId: string
  clientSecret?: string
  scopes: string[]
  allowedEmailDomains: string[]
  autoProvisionUsers: boolean
}

export type PutAdminOidcPayload = PutAdminOidc

export type OidcDiscoveryTestView = {
  configured: boolean
  reachable: boolean
  statusCode: number | null
  latencyMs: number
  authorizationEndpoint: string | null
  tokenEndpoint: string | null
  jwkCount: number
}

export const getOidcStatus = () => api<OidcPublicStatus>('/api/auth/oidc/status')

export const getMyOidcStatus = () => api<MyOidcStatus>('/api/me/oidc')

export const startLinkOidc = (returnUrl = '/settings/account?tab=sign-in') =>
  api<{ authorizeUrl: string }>('/api/me/oidc/link', { method: 'POST', body: { returnUrl } })

export const startOidcReverify = (returnUrl = '/settings/account?tab=sign-in') =>
  api<{ authorizeUrl: string }>('/api/me/reverify/oidc', { method: 'POST', body: { returnUrl } })

export const unlinkOidc = () => api('/api/me/oidc/link', { method: 'DELETE' })

export const getAdminOidc = () => api<OidcAdminView>('/api/admin/oidc')

export const putAdminOidc = (body: PutAdminOidc) =>
  api('/api/admin/oidc', { method: 'PUT', body })

export const deleteAdminOidc = () => api('/api/admin/oidc', { method: 'DELETE' })

export const testAdminOidc = (issuerUrl?: string) =>
  api<OidcDiscoveryTestView>('/api/admin/oidc/test', { method: 'POST', body: { issuerUrl: issuerUrl || null } })
