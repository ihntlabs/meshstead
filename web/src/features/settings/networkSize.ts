const UNITS = ['KB', 'MB', 'GB', 'TB']

/**
 * A byte count in decimal units, written the way the command's own Network line writes it (`NetworkLine.Size` in
 * `src/Meshstead.Tools/Egress/NetworkLine.cs`), so the page and the model read the same number the same way: whole bytes under
 * 1,000 (`512 B`), then KB, MB, GB and TB, with one decimal below 10 (`3.1 MB`, `9 KB` — a whole one drops its `.0`) and none
 * from 10 (`42 MB`). A count that rounds to 1,000 of a unit is written in the next (`999_999` is `1 MB`); the last unit never
 * rolls over, so a huge count stays `5000 TB`.
 */
export function networkSize(bytes: number): string {
  if (bytes < 1000) return `${bytes} B`
  let value = bytes
  for (let i = 0; i < UNITS.length; i++) {
    value /= 1000
    // Half away from zero, exactly as `Math.Round(value, digits, MidpointRounding.AwayFromZero)`; for the positive counts the
    // server sends, `Math.round` is the same rule.
    const rounded = value < 10 ? Math.round(value * 10) / 10 : Math.round(value)
    if (rounded < 1000 || i === UNITS.length - 1) {
      // "0.#" below 10 (a trailing ".0" is dropped), "0" from 10.
      return `${rounded < 10 ? rounded.toFixed(1).replace(/\.0$/, '') : rounded} ${UNITS[i]}`
    }
  }
  // Unreachable: the last unit always returns above. The C# throws here; a page never should.
  return `${bytes} B`
}
