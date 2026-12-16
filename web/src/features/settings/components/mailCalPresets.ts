import type { AdminMailCalAccountInput, MailAccessMode, MailCalAccountInput, MailCalAccountKind, MailCalAccountView } from '../mailCalTypes'

export type MailCalProviderPresetId = 'google' | 'fastmail' | 'icloud' | 'outlook' | 'custom'

export type MailCalProviderPreset = {
  id: MailCalProviderPresetId
  label: string
  description: string
  kind: MailCalAccountKind
  prefillsServer: boolean
  endpoint: string
  useTls: boolean
  smtpEndpoint: string
  smtpUseTls: boolean
  defaultCalendarId: string
  addressPlaceholder: string
  defaultLabel: string
  serverSummary: string
}

export type GoogleOAuthStartPayload = {
  scope: 'personal' | 'org' | 'agent'
  agentId?: string | null
  label?: string | null
  mailAccessMode: MailAccessMode
  includeMail: boolean
  includeCalendar: boolean
  allowInSharedRoomsWithApproval: boolean
  defaultCalendarId?: string | null
}

export type MailCalFormState = {
  scope: 'org' | 'agent'
  agentId: string
  allowInSharedRoomsWithApproval: boolean
  provider: MailCalProviderPresetId
  kind: MailCalAccountKind
  label: string
  accountAddress: string
  endpoint: string
  useTls: boolean
  smtpEndpoint: string
  smtpUseTls: boolean
  username: string
  password: string
  bearerToken: string
  clientId: string
  clientSecret: string
  refreshToken: string
  defaultCalendarId: string
  mailAccessMode: MailAccessMode
  includeMail: boolean
  includeCalendar: boolean
}

export function createInitialMailCalState(defaultAgentId = ''): MailCalFormState {
  const preset = getProviderPreset('google')
  return {
    scope: 'org',
    agentId: defaultAgentId,
    allowInSharedRoomsWithApproval: false,
    provider: 'google',
    kind: preset.kind,
    label: '',
    accountAddress: '',
    endpoint: preset.endpoint,
    useTls: preset.useTls,
    smtpEndpoint: preset.smtpEndpoint,
    smtpUseTls: preset.smtpUseTls,
    username: '',
    password: '',
    bearerToken: '',
    clientId: '',
    clientSecret: '',
    refreshToken: '',
    defaultCalendarId: preset.defaultCalendarId,
    mailAccessMode: 'full',
    includeMail: true,
    includeCalendar: true,
  }
}

export function clearMailCalSecrets(state: MailCalFormState): void {
  state.password = ''
  state.bearerToken = ''
  state.clientSecret = ''
  state.refreshToken = ''
}

export function applyProviderPresetToState(state: MailCalFormState, id: MailCalProviderPresetId): void {
  const preset = getProviderPreset(id)
  state.provider = id
  state.kind = preset.kind
  state.endpoint = preset.endpoint
  state.useTls = preset.useTls
  state.smtpEndpoint = preset.smtpEndpoint
  state.smtpUseTls = preset.smtpUseTls
  state.defaultCalendarId = preset.defaultCalendarId
}

export function syncMailCalStateFromAccount(
  state: MailCalFormState,
  acct: MailCalAccountView,
  isSameAccount: boolean,
  fallbackAgentId: string,
): void {
  state.scope = acct.scope === 'agent' ? 'agent' : 'org'
  state.agentId = acct.agentId ?? fallbackAgentId
  state.allowInSharedRoomsWithApproval = acct.allowInSharedRoomsWithApproval
  state.label = acct.label
  state.provider = inferProviderPreset(acct)
  state.kind = acct.kind
  state.accountAddress = acct.accountAddress
  state.endpoint = acct.kind === 'google' ? '' : acct.endpoint
  state.useTls = acct.useTls
  state.smtpEndpoint = acct.smtpEndpoint ?? ''
  state.smtpUseTls = acct.smtpUseTls
  const existingUsername = (acct as MailCalAccountView & { username?: string | null }).username
  if (existingUsername) state.username = existingUsername
  else if (!isSameAccount) state.username = acct.kind === 'imap' || acct.kind === 'caldav' ? acct.accountAddress : ''
  state.clientId = ''
  state.defaultCalendarId = acct.defaultCalendarId ?? ''
  state.mailAccessMode = acct.mailAccessMode ?? 'full'
  state.includeMail = acct.supportsMail
  state.includeCalendar = acct.supportsCalendar
}

export type MailCalFormDraft = MailCalFormState & {
  mode: 'personal' | 'admin'
  editing: MailCalAccountView | null
}

export const MAIL_CAL_PROVIDER_PRESETS: readonly MailCalProviderPreset[] = [
  {
    id: 'google',
    label: 'Google',
    description: 'Gmail & Google Calendar',
    kind: 'google',
    prefillsServer: false,
    endpoint: '',
    useTls: true,
    smtpEndpoint: '',
    smtpUseTls: true,
    defaultCalendarId: '',
    addressPlaceholder: 'alice@gmail.com',
    defaultLabel: 'gmail',
    serverSummary: 'https://gmail.googleapis.com:443',
  },
  {
    id: 'fastmail',
    label: 'Fastmail',
    description: 'JMAP mail & calendar',
    kind: 'jmap',
    prefillsServer: true,
    endpoint: 'https://api.fastmail.com/jmap/session',
    useTls: true,
    smtpEndpoint: '',
    smtpUseTls: true,
    defaultCalendarId: '',
    addressPlaceholder: 'alice@fastmail.com',
    defaultLabel: 'fastmail',
    serverSummary: 'api.fastmail.com/jmap/session (JMAP)',
  },
  {
    id: 'icloud',
    label: 'iCloud',
    description: 'IMAP, SMTP & CalDAV',
    kind: 'imap',
    prefillsServer: true,
    endpoint: 'imap.mail.me.com:993',
    useTls: true,
    smtpEndpoint: 'smtp.mail.me.com:587',
    smtpUseTls: false,
    defaultCalendarId: 'caldav.icloud.com',
    addressPlaceholder: 'alice@icloud.com',
    defaultLabel: 'icloud',
    serverSummary: 'imap.mail.me.com:993 · smtp.mail.me.com:587 · caldav.icloud.com',
  },
  {
    id: 'outlook',
    label: 'Outlook / Microsoft 365',
    description: 'IMAP & SMTP',
    kind: 'imap',
    prefillsServer: true,
    endpoint: 'outlook.office365.com:993',
    useTls: true,
    smtpEndpoint: 'smtp.office365.com:587',
    smtpUseTls: false,
    defaultCalendarId: '',
    addressPlaceholder: 'alice@outlook.com',
    defaultLabel: 'outlook',
    serverSummary: 'outlook.office365.com:993 · smtp.office365.com:587',
  },
  {
    id: 'custom',
    label: 'Custom IMAP / CalDAV / JMAP',
    description: 'Enter server details manually',
    kind: 'imap',
    prefillsServer: false,
    endpoint: '',
    useTls: true,
    smtpEndpoint: '',
    smtpUseTls: true,
    defaultCalendarId: '',
    addressPlaceholder: 'alice@example.com',
    defaultLabel: 'personal',
    serverSummary: '',
  },
] as const

export const CUSTOM_PROTOCOL_OPTIONS: readonly { id: MailCalAccountKind; label: string }[] = [
  { id: 'imap', label: 'IMAP / SMTP' },
  { id: 'jmap', label: 'JMAP' },
  { id: 'caldav', label: 'CalDAV' },
] as const

export const MAIL_CAL_LABEL_PATTERN = /^[a-z0-9][a-z0-9_-]{0,63}$/

export function getProviderPreset(id: MailCalProviderPresetId): MailCalProviderPreset {
  return MAIL_CAL_PROVIDER_PRESETS.find((p) => p.id === id) ?? MAIL_CAL_PROVIDER_PRESETS[0]!
}

export function inferProviderPreset(account: MailCalAccountView): MailCalProviderPresetId {
  if (account.kind === 'google') return 'google'
  const endpoint = (account.endpoint ?? '').toLowerCase()
  if (account.kind === 'jmap' && endpoint.includes('fastmail.com')) return 'fastmail'
  if (account.kind === 'imap' && endpoint.includes('mail.me.com')) return 'icloud'
  if (account.kind === 'imap' && endpoint.includes('office365.com')) return 'outlook'
  return 'custom'
}

export function endpointPlaceholderForKind(kind: MailCalAccountKind): string {
  if (kind === 'imap') return 'imap.example.com:993'
  if (kind === 'caldav') return 'https://caldav.example.com'
  return 'https://api.fastmail.com/jmap/session'
}

export function endpointLabelForKind(kind: MailCalAccountKind): string {
  return kind === 'imap' ? 'IMAP server (host:port)' : 'Server origin (URL)'
}

export function buildMailCalSavePayload(
  d: MailCalFormDraft,
): { error: string } | { label: string; input: MailCalAccountInput; adminInput?: AdminMailCalAccountInput } {
  const normalizedLabel = (d.editing ? d.editing.label : d.label).trim().toLowerCase()
  if (!normalizedLabel || !MAIL_CAL_LABEL_PATTERN.test(normalizedLabel)) {
    return { error: 'Account label must be 1 to 64 lowercase letters, digits, hyphens, or underscores, starting with a letter or digit.' }
  }
  const trimmedAddress = d.accountAddress.trim()
  if (!trimmedAddress) return { error: 'An account email address or username is required.' }

  const needsEndpoint = d.kind !== 'google'
  const trimmedEndpoint = d.endpoint.trim()
  if (needsEndpoint && !trimmedEndpoint) {
    return { error: d.kind === 'imap' ? 'Enter the IMAP server host and optional port.' : 'Enter the server URL.' }
  }

  const hasCred =
    d.kind === 'jmap'
      ? d.bearerToken.length > 0
      : d.kind === 'google'
        ? d.refreshToken.length > 0 || d.bearerToken.length > 0
        : d.password.length > 0
  if (!hasCred) {
    return {
      error:
        d.kind === 'jmap'
          ? 'Provide a bearer token.'
          : d.kind === 'google'
            ? 'Provide an OAuth refresh token or bearer token.'
            : 'Provide a password.',
    }
  }
  if (d.mode === 'admin' && d.scope === 'agent' && !d.agentId.trim()) {
    return { error: 'Select an agent for this mailbox.' }
  }

  const input: MailCalAccountInput = {
    kind: d.kind,
    accountAddress: trimmedAddress,
    endpoint: needsEndpoint ? trimmedEndpoint : null,
    useTls: d.useTls,
    username: d.kind === 'imap' || d.kind === 'caldav' ? d.username.trim() || null : null,
    password: d.kind === 'imap' || d.kind === 'caldav' ? d.password || null : null,
    bearerToken: d.kind === 'jmap' || d.kind === 'google' ? d.bearerToken || null : null,
    refreshToken: d.kind === 'google' ? d.refreshToken || null : null,
    clientId: d.kind === 'google' ? d.clientId.trim() || null : null,
    clientSecret: d.kind === 'google' ? d.clientSecret || null : null,
    smtpEndpoint: d.kind === 'imap' ? d.smtpEndpoint.trim() || null : null,
    smtpUseTls: d.smtpUseTls,
    defaultCalendarId: d.kind === 'caldav' || d.kind === 'google' || d.provider === 'icloud' ? d.defaultCalendarId.trim() || null : null,
    ...(d.kind !== 'caldav' ? { mailAccessMode: d.mailAccessMode } : {}),
    ...(d.mode === 'personal' ? { allowInSharedRoomsWithApproval: d.allowInSharedRoomsWithApproval } : {}),
  }

  if (d.mode === 'admin') {
    return {
      label: normalizedLabel,
      input,
      adminInput: { ...input, scope: d.scope, agentId: d.scope === 'agent' ? d.agentId.trim() : null },
    }
  }
  return { label: normalizedLabel, input }
}

export function buildGoogleOAuthPayload(
  d: Pick<MailCalFormDraft, 'mode' | 'scope' | 'agentId' | 'label' | 'mailAccessMode' | 'includeMail' | 'includeCalendar' | 'allowInSharedRoomsWithApproval' | 'defaultCalendarId'>,
): { error: string } | { payload: GoogleOAuthStartPayload } {
  const rawLabel = d.label.trim()
  if (rawLabel && !MAIL_CAL_LABEL_PATTERN.test(rawLabel.toLowerCase())) {
    return { error: 'Account label must be 1–64 lowercase letters, digits, hyphens, or underscores.' }
  }
  if (!d.includeMail && !d.includeCalendar) {
    return { error: 'Select at least Mail or Calendar access.' }
  }
  if (d.mode === 'admin' && d.scope === 'agent' && !d.agentId.trim()) {
    return { error: 'Select an agent for this mailbox.' }
  }
  return {
    payload: {
      scope: d.mode === 'admin' ? d.scope : 'personal',
      agentId: d.mode === 'admin' && d.scope === 'agent' ? d.agentId.trim() : null,
      label: rawLabel ? rawLabel.toLowerCase() : null,
      mailAccessMode: d.mailAccessMode,
      includeMail: d.includeMail,
      includeCalendar: d.includeCalendar,
      allowInSharedRoomsWithApproval: d.mode === 'personal' ? d.allowInSharedRoomsWithApproval : false,
      defaultCalendarId: d.defaultCalendarId.trim() || null,
    },
  }
}
