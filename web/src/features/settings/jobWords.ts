/**
 * The words for a job's times, its state and its last run, in one place: the owner's Jobs page (`JobCard.vue`) and the admin's table of
 * jobs (`UsagePage.vue`) say them the same way, so a person and an admin reading about one job read the same sentences.
 */

/** What a run can have ended in, as the server stores it. */
export type JobOutcome = 'posted' | 'nothing-new' | 'failed' | 'over-budget'

/**
 * A time in the zone the job's schedule is in, with the zone's name, so "8:00 AM EST" sits beside "Mondays at 8:00 · America/New_York".
 * A zone this browser does not know falls back to the viewer's own, named, rather than no time at all.
 */
export function when(iso: string, timeZone: string) {
  const options: Intl.DateTimeFormatOptions = { weekday: 'short', month: 'short', day: 'numeric', hour: 'numeric', minute: '2-digit', timeZoneName: 'short' }
  try {
    return new Date(iso).toLocaleString('en-US', { ...options, timeZone })
  } catch {
    return new Date(iso).toLocaleString('en-US', options)
  }
}

/** A tick is a minute, so a run within two minutes of its time was on time. */
export const LATE_AFTER = 120

export function span(seconds: number) {
  const minutes = Math.round(seconds / 60)
  if (minutes < 60) return `${minutes} minute${minutes === 1 ? '' : 's'}`
  const hours = Math.round(seconds / 3600)
  return `${hours} hour${hours === 1 ? '' : 's'}`
}

export const OUTCOMES = {
  posted: 'Posted',
  'nothing-new': 'Nothing new, so nothing was posted',
  failed: 'Failed',
  'over-budget': 'Skipped',
} as const

/** The state badge: Done, Paused, Running (a run is under way) or On. */
export function statePill(state: 'on' | 'paused' | 'done', running: boolean) {
  if (state === 'done') return { label: 'Done', variant: 'secondary' as const }
  if (state === 'paused') return { label: 'Paused', variant: 'outline' as const }
  return running ? { label: 'Running', variant: 'default' as const } : { label: 'On', variant: 'default' as const }
}

/** How the last run ended, when it ran and, when it was late, how late: "Posted · Mon, Nov 25, 8:03 AM EST · 3 minutes late". */
export function lastRunLine(last: { outcome: JobOutcome; ranAt: string; lateSeconds: number }, timeZone: string) {
  const late = last.lateSeconds >= LATE_AFTER ? ` · ${span(last.lateSeconds)} late` : ''
  return `${OUTCOMES[last.outcome]} · ${when(last.ranAt, timeZone)}${late}`
}
