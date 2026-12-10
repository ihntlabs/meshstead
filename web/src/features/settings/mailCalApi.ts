import { api } from '@/shared/api/client'
import type {
  AdminMailCalAccountInput,
  MailAccessMode,
  MailCalAccountInput,
  MailCalAccountView,
  MailCalCheckView,
  MailCalNotifyAccepted,
} from './mailCalTypes'

/** Lists the signed-in person's connected personal mail and calendar accounts (non-secret metadata only). */
export const listMailCalAccounts = () => api<MailCalAccountView[]>('/api/me/mail-calendar')

/** Lists org-wide and agent-owned mail and calendar accounts visible to org members. */
export const listSharedMailCalAccounts = () => api<MailCalAccountView[]>('/api/mail-calendar/shared')

/**
 * Verifies and connects or updates a personal mail/calendar account under `label`.
 * Credentials are sent write-only and must never enter query keys or mutation variables.
 */
export const putMailCalAccount = (label: string, input: MailCalAccountInput) =>
  api<MailCalAccountView>(`/api/me/mail-calendar/${encodeURIComponent(label)}`, {
    method: 'PUT',
    body: input,
  })

/** Toggles whether a personal account can be used in shared rooms with explicit owner approval. */
export const setMailCalSharedRoomApproval = (id: string, allowInSharedRoomsWithApproval: boolean) =>
  api<MailCalAccountView>(`/api/me/mail-calendar/${encodeURIComponent(id)}/shared-rooms`, {
    method: 'PUT',
    body: { allowInSharedRoomsWithApproval },
  })

/** Updates the mail access mode (full / draft_only / read_only) on a personal account without re-entering credentials. */
export const setMailCalAccessMode = (id: string, mailAccessMode: MailAccessMode) =>
  api<MailCalAccountView>(`/api/me/mail-calendar/${encodeURIComponent(id)}/access-mode`, {
    method: 'PUT',
    body: { mailAccessMode },
  })

/** Removes a connected personal mail/calendar account and its sealed secret blob by id. */
export const deleteMailCalAccount = (id: string) =>
  api(`/api/me/mail-calendar/${encodeURIComponent(id)}`, { method: 'DELETE' })

/** Tests an existing connected personal mail/calendar account's credentials and connectivity on demand. */
export const checkMailCalAccount = (id: string) =>
  api<MailCalCheckView>(`/api/me/mail-calendar/${encodeURIComponent(id)}/check`, { method: 'POST' })

/** Triggers an immediate arrival-activity poll for a connected personal mail/calendar account. */
export const notifyMailCalAccount = (id: string) =>
  api<MailCalNotifyAccepted>(`/api/me/mail-calendar/${encodeURIComponent(id)}/notify`, { method: 'POST' })

/** Lists org-wide and agent-owned mail and calendar accounts for org admins. */
export const listAdminMailCalAccounts = () => api<MailCalAccountView[]>('/api/admin/mail-calendar')

/** Verifies and connects or updates an org-wide or agent-owned mail/calendar account under `label`. */
export const putAdminMailCalAccount = (label: string, input: AdminMailCalAccountInput) =>
  api<MailCalAccountView>(`/api/admin/mail-calendar/${encodeURIComponent(label)}`, {
    method: 'PUT',
    body: input,
  })

/** Removes an org-wide or agent-owned mail/calendar account by id (admin). */
export const deleteAdminMailCalAccount = (id: string) =>
  api(`/api/admin/mail-calendar/${encodeURIComponent(id)}`, { method: 'DELETE' })

/** Tests an existing org-wide or agent-owned mail/calendar account on demand (admin). */
export const checkAdminMailCalAccount = (id: string) =>
  api<MailCalCheckView>(`/api/admin/mail-calendar/${encodeURIComponent(id)}/check`, { method: 'POST' })

/** Updates the mail access mode on an org-wide or agent-owned account without re-entering credentials (admin). */
export const setAdminMailCalAccessMode = (id: string, mailAccessMode: MailAccessMode) =>
  api<MailCalAccountView>(`/api/admin/mail-calendar/${encodeURIComponent(id)}/access-mode`, {
    method: 'PUT',
    body: { mailAccessMode },
  })
