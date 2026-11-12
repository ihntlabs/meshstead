import { api } from '@/shared/api/client'

export type StandingApproval = {
  id: string
  tool: string
  label: string
  where: string
  createdAt: string
  revokedByName: string | null
  revokedAt: string | null
}

/** A person's own standing rules: the active ones, and the ones an admin recently took back. */
export type MyStandingApprovals = { active: StandingApproval[]; takenBack: StandingApproval[] }

export const listStandingApprovals = () => api<MyStandingApprovals>('/api/me/standing-approvals')
export const revokeStandingApproval = (id: string) => api(`/api/me/standing-approvals/${encodeURIComponent(id)}`, { method: 'DELETE' })
