import { api } from '@/shared/api/client'

export type SetupStatus = { needsSetup: boolean }
export type SetupCompleted = { personId: string; inviteCode: string }

export const getSetupStatus = () => api<SetupStatus>('/api/setup/status')

export const completeSetup = (token: string, orgName: string, adminDisplayName: string, timeZone?: string, email?: string | null) =>
  api<SetupCompleted>('/api/setup', { method: 'POST', body: { token, orgName, adminDisplayName, timeZone: timeZone ?? null, email: email ?? null } })
