/** Supported mail/calendar account protocols, matching `MailCalAccountKind` on the server. */
export type MailCalAccountKind = 'jmap' | 'imap' | 'caldav' | 'google'

/** Who owns and may use a mail/calendar account, matching `MailCalAccountScope` on the server. */
export type MailCalAccountScope = 'personal' | 'org' | 'agent'

/** What mail operations an account permits (`MailAccessMode` on the server). */
export type MailAccessMode = 'full' | 'draft_only' | 'read_only'

/**
 * One connected mail and/or calendar account as returned by `/api/me/mail-calendar`, `/api/mail-calendar/shared`,
 * and `/api/admin/mail-calendar`. Never carries credentials or secret material.
 */
export type MailCalAccountView = {
  id: string
  label: string
  scope: MailCalAccountScope
  agentId: string | null
  allowInSharedRoomsWithApproval: boolean
  kind: MailCalAccountKind
  accountAddress: string
  endpoint: string
  useTls: boolean
  smtpEndpoint: string | null
  smtpUseTls: boolean
  defaultCalendarId: string | null
  supportsMail: boolean
  supportsCalendar: boolean
  mailAccessMode?: MailAccessMode
  connectedAt: string
  updatedAt: string
  supportsUpstreamRevocation?: boolean
  connectedAppsUrl?: string | null
}

/** Write-only payload for `PUT /api/me/mail-calendar/{label}`. */
export type MailCalAccountInput = {
  kind: MailCalAccountKind
  accountAddress: string
  endpoint?: string | null
  useTls?: boolean
  username?: string | null
  password?: string | null
  bearerToken?: string | null
  refreshToken?: string | null
  clientId?: string | null
  clientSecret?: string | null
  smtpEndpoint?: string | null
  smtpUseTls?: boolean
  defaultCalendarId?: string | null
  allowInSharedRoomsWithApproval?: boolean
  mailAccessMode?: MailAccessMode
}

/** Write-only payload for `PUT /api/admin/mail-calendar/{label}`. */
export type AdminMailCalAccountInput = MailCalAccountInput & {
  scope: 'org' | 'agent'
  agentId?: string | null
}

/** Result of `POST /api/me/mail-calendar/{id}/check`. */
export type MailCalCheckView = {
  ok: boolean
  accountDisplay: string | null
  error: string | null
}

/** Result of `POST /api/me/mail-calendar/{id}/notify`. */
export type MailCalNotifyAccepted = {
  accountId: string
  url?: string
}

/** Which source(s) a job arrival trigger inspects (`JobArrivalSource`). */
export type JobArrivalSource = 'Mail' | 'Calendar' | 'MailAndCalendar' | 'Webhook'

/** Whether an arrival-triggered job wakes only on new items or always builds fresh context (`JobArrivalMode`). */
export type JobArrivalMode = 'OnArrival' | 'Always'

/** Stored arrival trigger metadata on a job (`JobArrivalTrigger`). */
export type JobArrivalTrigger = {
  source: JobArrivalSource
  mode: JobArrivalMode
  accountId: string | null
  folder: string | null
  fromFilter: string | null
  subjectFilter: string | null
  unreadOnly: boolean
  lookaheadHours: number
  pollIntervalMinutes: number
  lastCheckedAt?: string | null
  lastCursor?: string | null
  seenKeys?: string[] | null
  webhookId?: string | null
  webhookName?: string | null
  eventFilter?: string | null
}

/** Input payload for `PUT /api/jobs/{jobId}/arrival` and nested `arrival` in `POST /api/jobs/arrival`. */
export type JobArrivalInput = {
  source: JobArrivalSource
  mode?: JobArrivalMode
  accountId?: string | null
  folder?: string | null
  fromFilter?: string | null
  subjectFilter?: string | null
  unreadOnly?: boolean
  lookaheadHours?: number
  pollIntervalMinutes?: number
  webhookId?: string | null
  eventFilter?: string | null
}

/** Input payload for `POST /api/jobs/arrival`. */
export type CreateArrivalJobInput = {
  name: string
  agent: string
  cron?: string | null
  instruction?: string | null
  arrival: JobArrivalInput
  targetRoomId?: string | null
}
