import { api } from '@/shared/api/client'

export type SecretKind = 'token' | 'login'

export type UserSecretView = {
  name: string
  kind: SecretKind
  description: string
  username: string | null
  envVars: string[]
  updatedAt: string
}

export type SecretsListView = {
  keyConfigured: boolean
  secrets: UserSecretView[]
}

export type SaveSecretInput = {
  name: string
  kind: SecretKind
  description: string
  username?: string
  value?: string
}

export const listSecrets = () => api<SecretsListView>('/api/me/secrets')

export const saveSecret = ({ name, kind, description, username, value }: SaveSecretInput) =>
  api<UserSecretView>(`/api/me/secrets/${encodeURIComponent(name)}`, {
    method: 'PUT',
    body: {
      kind,
      description,
      username: kind === 'login' ? username ?? '' : null,
      value: value || null,
    },
  })

export const deleteSecret = (name: string) =>
  api(`/api/me/secrets/${encodeURIComponent(name)}`, { method: 'DELETE' })
