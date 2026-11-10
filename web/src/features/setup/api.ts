import { api } from '@/shared/api/client'

export type SetupStatus = { needsSetup: boolean }
export type SetupCompleted = { personId: string; inviteCode: string }

export const getSetupStatus = () => api<SetupStatus>('/api/setup/status')

export const completeSetup = (token: string, circleName: string, adminDisplayName: string) =>
  api<SetupCompleted>('/api/setup', { method: 'POST', body: { token, circleName, adminDisplayName } })
