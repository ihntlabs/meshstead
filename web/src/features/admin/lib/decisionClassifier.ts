import type { DecisionClassifierKind } from '../api'

export const DEFAULT_DECISION_MODELS: Record<Exclude<DecisionClassifierKind, 'off'>, string> = {
  'gemini-provider': 'gemini-decision-2',
  gemini: 'gemini-decision-2',
  jev: 'jev-latest',
}

export const DECISION_KIND_LABELS: Record<Exclude<DecisionClassifierKind, 'off'>, string> = {
  'gemini-provider': 'Gemini provider (reuse key)',
  gemini: 'Google Gemini Decisions API',
  jev: 'TypeSafe AI Jev',
}

export const DECISION_NOTICE: Record<Exclude<DecisionClassifierKind, 'off'>, string> = {
  'gemini-provider': 'Sends short, secret-scrubbed message excerpts to Google Gemini Decisions API using the selected provider key.',
  gemini: 'Sends short, secret-scrubbed message excerpts to Google Gemini Decisions API.',
  jev: 'Sends short, secret-scrubbed message excerpts to TypeSafe AI Jev.',
}
