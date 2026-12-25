export type UiCardTone = 'neutral' | 'info' | 'success' | 'warning' | 'danger'

export type UiCardListStatus = 'pending' | 'in_progress' | 'done' | 'error'

export interface UiCardMetricItem {
  label: string
  value: string
  delta?: string
  tone?: UiCardTone
}

export interface UiCardKeyValueItem {
  label: string
  value: string
  mono?: boolean
}

export interface UiCardListItem {
  title: string
  detail?: string
  badge?: string
  tone?: UiCardTone
  status?: UiCardListStatus
}

export type UiCardBlock =
  | { type: 'metrics'; items: UiCardMetricItem[] }
  | { type: 'key_value'; items: UiCardKeyValueItem[] }
  | { type: 'table'; columns: string[]; rows: string[][] }
  | { type: 'list'; items: UiCardListItem[] }
  | { type: 'callout'; text: string; tone?: UiCardTone }
  | { type: 'text'; markdown: string }

export type UiCardActionStyle = 'primary' | 'secondary' | 'outline' | 'danger'

export type UiCardAction =
  | { type: 'send_prompt'; label: string; prompt: string; style?: UiCardActionStyle }
  | { type: 'open_url'; label: string; url: string; style?: UiCardActionStyle }
  | { type: 'copy'; label: string; text: string; style?: UiCardActionStyle }

export interface UiCardPartData {
  title: string
  subtitle?: string
  tone?: UiCardTone
  badge?: string
  cardKey?: string
  blocks: UiCardBlock[]
  actions?: UiCardAction[]
  footer?: string
  untrusted?: boolean
}
