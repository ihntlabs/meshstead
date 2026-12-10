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

export type OidcProviderPreset = {
  id: 'entra' | 'google' | 'okta' | 'authentik' | 'custom'
  label: string
  displayName: string
  issuerHint: string
  defaultScopes: string[]
}

export const OIDC_PRESETS: OidcProviderPreset[] = [
  {
    id: 'entra',
    label: 'Microsoft Entra ID',
    displayName: 'Microsoft',
    issuerHint: 'https://login.microsoftonline.com/<tenant-id>/v2.0',
    defaultScopes: ['openid', 'profile', 'email'],
  },
  {
    id: 'google',
    label: 'Google Workspace',
    displayName: 'Google',
    issuerHint: 'https://accounts.google.com',
    defaultScopes: ['openid', 'profile', 'email'],
  },
  {
    id: 'okta',
    label: 'Okta',
    displayName: 'Okta',
    issuerHint: 'https://<your-domain>.okta.com/oauth2/default',
    defaultScopes: ['openid', 'profile', 'email'],
  },
  {
    id: 'authentik',
    label: 'Authentik / Pocket ID',
    displayName: 'SSO',
    issuerHint: 'https://auth.example.com/application/o/meshstead/',
    defaultScopes: ['openid', 'profile', 'email'],
  },
  {
    id: 'custom',
    label: 'Custom OIDC',
    displayName: 'Single sign-on',
    issuerHint: 'https://idp.example.com',
    defaultScopes: ['openid', 'profile', 'email'],
  },
]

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
