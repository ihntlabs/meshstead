/**
 * How long a turn has been running, in the words the status line uses: "under a minute", "4 min", "1 h 5 min".
 * Never a negative: the browser's clock can sit behind the server's, so a start in the future reads as no time at all.
 */
export function elapsedLabel(ms: number): string {
  const minutes = Math.floor(Math.max(0, ms) / 60_000)
  if (minutes === 0) return 'under a minute'
  if (minutes < 60) return `${minutes} min`
  return `${Math.floor(minutes / 60)} h ${minutes % 60} min`
}
