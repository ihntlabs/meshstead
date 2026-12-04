import { api } from '@/shared/api/client'
import type {
  MailCalAccountInput,
  MailCalAccountView,
  MailCalCheckView,
  MailCalNotifyAccepted,
} from './mailCalTypes'

/** Lists the signed-in person's connected mail and calendar accounts (non-secret metadata only). */
export const listMailCalAccounts = () => api<MailCalAccountView[]>('/api/me/mail-calendar')

/**
 * Verifies and connects or updates a mail/calendar account under `label`.
 * Credentials are sent write-only and must never enter query keys or mutation variables.
 */
export const putMailCalAccount = (label: string, input: MailCalAccountInput) =>
  api<MailCalAccountView>(`/api/me/mail-calendar/${encodeURIComponent(label)}`, {
    method: 'PUT',
    body: input,
  })

/** Removes a connected mail/calendar account and its sealed secret blob by id. */
export const deleteMailCalAccount = (id: string) =>
  api(`/api/me/mail-calendar/${encodeURIComponent(id)}`, { method: 'DELETE' })

/** Tests an existing connected mail/calendar account's credentials and connectivity on demand. */
export const checkMailCalAccount = (id: string) =>
  api<MailCalCheckView>(`/api/me/mail-calendar/${encodeURIComponent(id)}/check`, { method: 'POST' })

/** Triggers an immediate arrival-activity poll for a connected mail/calendar account. */
export const notifyMailCalAccount = (id: string) =>
  api<MailCalNotifyAccepted>(`/api/me/mail-calendar/${encodeURIComponent(id)}/notify`, { method: 'POST' })
