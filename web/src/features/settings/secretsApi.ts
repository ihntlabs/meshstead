import { api } from '@/shared/api/client'

export type SecretKind = 'token' | 'login' | 'ssh_key'

export type UserSecretView = {
  name: string
  kind: SecretKind
  description: string
  username: string | null
  envVars: string[]
  updatedAt: string
  publicKey?: string | null
  allowedHosts?: string[] | null
  allowUrlSubstitution?: boolean
  allowBodySubstitution?: boolean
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
  allowedHosts?: string[]
  allowUrlSubstitution?: boolean
  allowBodySubstitution?: boolean
}

export type GenerateSshKeyInput = {
  name: string
  description: string
  username?: string
}

export const listSecrets = () => api<SecretsListView>('/api/me/secrets')

export const saveSecret = ({ name, kind, description, username, value, allowedHosts, allowUrlSubstitution, allowBodySubstitution }: SaveSecretInput) =>
  api<UserSecretView>(`/api/me/secrets/${encodeURIComponent(name)}`, {
    method: 'PUT',
    body: {
      kind,
      description,
      username: kind === 'token' ? null : (username?.trim() || (kind === 'login' ? '' : null)),
      value: value || null,
      ...(kind !== 'ssh_key' && allowedHosts !== undefined ? { allowedHosts } : {}),
      ...(kind !== 'ssh_key' && allowUrlSubstitution !== undefined ? { allowUrlSubstitution } : {}),
      ...(kind !== 'ssh_key' && allowBodySubstitution !== undefined ? { allowBodySubstitution } : {}),
    },
  })

export const generateSshKeySecret = ({ name, description, username }: GenerateSshKeyInput) =>
  api<UserSecretView>(`/api/me/secrets/${encodeURIComponent(name)}/generate-ssh-key`, {
    method: 'POST',
    body: {
      description,
      username: username?.trim() || null,
    },
  })

export const deleteSecret = (name: string) =>
  api(`/api/me/secrets/${encodeURIComponent(name)}`, { method: 'DELETE' })
