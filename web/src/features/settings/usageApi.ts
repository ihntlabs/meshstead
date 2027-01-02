import { api } from '@/shared/api/client'

export type PersonalSpendCapTier = 'none' | 'ok' | 'threshold' | 'exceeded'

export type PersonalSpendCap = {
  capUsd: number | null
  alertThresholdPercent: number
  currentUsd: number
  remainingUsd: number | null
  percentUsed: number | null
  tier: PersonalSpendCapTier
  enforced: boolean
  resetsAtUtc: string
}

export type MyModelCostRow = {
  provider: string
  model: string
  calls: number
  inputTokens: number
  outputTokens: number
  cachedInputTokens: number
  estimatedUsd: number
}

export type MyDayCostRow = {
  day: string
  calls: number
  inputTokens: number
  outputTokens: number
  cachedInputTokens: number
  estimatedUsd: number
}

export type MyUsageSummary = {
  days: number
  todayUsd: number
  monthToDateUsd: number
  windowUsd: number
  totalCalls: number
  inputTokens: number
  outputTokens: number
  cachedInputTokens: number
  personalCap: PersonalSpendCap
  orgCapBlocked: boolean
  orgCapMessage: string | null
  byModel: MyModelCostRow[]
  byDay: MyDayCostRow[]
}

export const getMyUsage = (days = 30) => api<MyUsageSummary>(`/api/me/usage?days=${days}`)
