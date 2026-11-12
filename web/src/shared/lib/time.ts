const time = new Intl.DateTimeFormat(undefined, { hour: 'numeric', minute: '2-digit' })
const dayAndTime = new Intl.DateTimeFormat(undefined, { weekday: 'short', hour: 'numeric', minute: '2-digit' })
const date = new Intl.DateTimeFormat(undefined, { month: 'short', day: 'numeric' })

/** "8:15 PM" today, "Tue 8:15 PM" this week, "Nov 2" before that. */
export function shortWhen(iso: string, now = new Date()): string {
  const d = new Date(iso)
  const days = (now.getTime() - d.getTime()) / 86_400_000
  if (d.toDateString() === now.toDateString()) return time.format(d)
  if (days < 6) return dayAndTime.format(d)
  return date.format(d)
}

/** "8:15 PM": the time alone, for a message that already sits under its day. */
export function clockTime(iso: string): string {
  return time.format(new Date(iso))
}
