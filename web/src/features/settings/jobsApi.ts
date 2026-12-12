import { api } from '@/shared/api/client'
import type { JobOutcome } from './jobWords'
import type { CreateArrivalJobInput, JobArrivalInput, JobArrivalTrigger } from './mailCalTypes'

export type { CreateArrivalJobInput, JobArrivalInput, JobArrivalTrigger } from './mailCalTypes'

/** What a run last did. `reason` is a plain sentence from the server for a run that did not do its work. */
export type JobLast = {
  outcome: JobOutcome
  ranAt: string
  /** How long after its due time it ran, in seconds (0 when it was not late). */
  lateSeconds: number
  reason: string | null
  roomId?: string | null
  threadId?: string | null
  messageId?: string | null
  tokensUsed?: number
  endedAt?: string | null
}

export type JobRunRecord = {
  runId: string
  dueAt: string
  startedAt: string
  endedAt: string
  outcome: JobOutcome
  roomId: string | null
  threadId: string | null
  turnId: string | null
  messageId: string | null
  tokensUsed: number
  error: string | null
}

export type JobCheckView = {
  fetch: string[]
  hasScript: boolean
  script: string | null
}

export type JobDetail = {
  summary: Job
  instruction: string | null
  cron: string | null
  once: string | null
  check: JobCheckView | null
  nextRuns: string[]
  recentRuns: JobRunRecord[]
}

export type CreateJobInput = {
  name: string
  agent: string
  cron?: string | null
  once?: string | null
  timeZone?: string | null
  instruction: string
  targetRoomId?: string | null
  notify?: boolean
  denyAndCarryOn?: boolean
}

export type UpdateJobInput = {
  name: string
  cron?: string | null
  once?: string | null
  timeZone?: string | null
  instruction?: string | null
  targetRoomId?: string | null
  notify?: boolean
  denyAndCarryOn?: boolean
}

export type SchedulePreview = {
  valid: boolean
  description: string | null
  nextRuns: string[]
  error: string | null
}

/**
 * One of the signed-in person's jobs, as the Jobs page shows it. The `can` flags are what the server would accept for the job as it
 * is now: the page offers an action only when its flag is true, so it never has to guess a rule (a paused one-shot whose time has
 * passed cannot be resumed, and says so by `canResume` being false).
 */
export type Job = {
  id: string
  name: string
  /** The agent's id; the page shows its name. */
  agent: string
  /** The schedule in words, ending with its time zone. */
  schedule: string
  /** The zone the schedule is in (an IANA id): the page shows the job's times in it, so a time and its schedule agree. */
  timeZone: string
  state: 'on' | 'paused' | 'done'
  pausedWhy: string | null
  running: boolean
  nextRunAt: string | null
  last: JobLast | null
  tokensToday: number
  canPause: boolean
  canResume: boolean
  /** Why a paused job cannot be resumed (its one-time moment has passed), in the server's own words; null when it can. */
  resumeRefusal: string | null
  canRunNow: boolean
  notify: boolean
  yolo: boolean
  denyAndCarryOn?: boolean
  allowCodeShip?: boolean
  targetRoomId?: string | null
  targetRoomName?: string | null
  secrets?: string[]
  arrival?: JobArrivalTrigger | null
  waitingForApprovalSince: string | null
  waitingRoomId: string | null
  waitingThreadId: string | null
}

/** The person's jobs, whether the org's admin has paused every job, and the tokens one job may use in a day. */
export type JobRows = { jobsPaused: boolean; dailyTokens: number; jobs: Job[] }

export type JobInboxItem = {
  jobId: string
  jobName: string
  agent: string
  timeZone: string
  runId: string
  startedAt: string
  endedAt: string
  outcome: JobOutcome
  unread: boolean
  roomId: string | null
  threadId: string | null
  messageId: string | null
  tokensUsed: number
  error: string | null
  excerpt: string | null
}

export type JobsInboxView = {
  unreadCount: number
  items: JobInboxItem[]
}

export type JobsInboxUnreadView = {
  count: number
}

export type ContinueJobRunResponse = {
  roomId: string
  threadId: string
}

const job = (id: string) => `/api/jobs/${encodeURIComponent(id)}`

export const listJobs = () => api<JobRows>('/api/jobs')
export const getJobsInbox = () => api<JobsInboxView>('/api/jobs/inbox')
export const getJobsInboxUnread = () => api<JobsInboxUnreadView>('/api/jobs/inbox/unread')
export const markJobsInboxRead = (input: { runIds?: string[]; all?: boolean }) =>
  api<JobsInboxUnreadView>('/api/jobs/inbox/read', { method: 'POST', body: input })
export const continueJobRun = (jobId: string, runId: string, replyText?: string | null) =>
  api<ContinueJobRunResponse>(`${job(jobId)}/runs/${encodeURIComponent(runId)}/continue`, {
    method: 'POST',
    body: { replyText: replyText ?? null },
  })
export const getJob = (id: string) => api<JobDetail>(job(id))
export const createJob = (input: CreateJobInput) => api<Job>('/api/jobs', { method: 'POST', body: input })
export const updateJob = (id: string, input: UpdateJobInput) => api<Job>(job(id), { method: 'PUT', body: input })
export const previewJobSchedule = (input: { cron?: string | null; once?: string | null; timeZone?: string | null }) =>
  api<SchedulePreview>('/api/jobs/preview-schedule', { method: 'POST', body: input })
export const pauseJob = (id: string) => api(`${job(id)}/pause`, { method: 'POST' })
export const resumeJob = (id: string) => api(`${job(id)}/resume`, { method: 'POST' })
export const runJobNow = (id: string) => api(`${job(id)}/run`, { method: 'POST' })
export const setJobNotify = (id: string, notify: boolean) => api(`${job(id)}/notify`, { method: 'PUT', body: { notify } })
export const setJobYolo = (id: string, yolo: boolean) => api(`${job(id)}/yolo`, { method: 'PUT', body: { yolo } })
export const setJobDenyAndCarryOn = (id: string, denyAndCarryOn: boolean) => api(`${job(id)}/deny-and-carry-on`, { method: 'PUT', body: { denyAndCarryOn } })
export const setJobCodeShip = (id: string, allowCodeShip: boolean) => api(`${job(id)}/code-ship`, { method: 'PUT', body: { allowCodeShip } })
export const setJobSecrets = (id: string, secrets: string[]) => api(`${job(id)}/secrets`, { method: 'PUT', body: { secrets } })
export const createArrivalJob = (input: CreateArrivalJobInput) => api<Job>('/api/jobs/arrival', { method: 'POST', body: input })
export const setJobArrival = (id: string, input: JobArrivalInput) => api(`${job(id)}/arrival`, { method: 'PUT', body: input })
export const deleteJob = (id: string) => api(job(id), { method: 'DELETE' })

/** An admin's switch: every job of the org is held (or let go) at once. */
export const setJobsPaused = (paused: boolean) => api('/api/admin/jobs-paused', { method: 'PUT', body: { paused } })
