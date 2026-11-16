import { describe, expect, it } from 'vitest'
import { elapsedLabel } from '@/features/chat/lib/elapsed'

const MIN = 60_000
const HOUR = 60 * MIN

describe('elapsedLabel', () => {
  it.each([
    [0, 'under a minute'],
    [1, 'under a minute'],
    [MIN - 1, 'under a minute'],
    [MIN, '1 min'],
    [4 * MIN + 59_999, '4 min'],
    [HOUR - 1, '59 min'],
    [HOUR, '1 h 0 min'],
    [HOUR + 5 * MIN, '1 h 5 min'],
    [26 * HOUR + 59 * MIN + 59_999, '26 h 59 min'],
  ])('%i ms reads %s', (ms, label) => {
    expect(elapsedLabel(ms)).toBe(label)
  })

  // The browser's clock can be behind the server's: a start time that is "in the future" is no time at all, never "-2 min".
  it.each([[-1], [-90_000], [-5 * HOUR]])('a negative %i ms reads under a minute', (ms) => {
    expect(elapsedLabel(ms)).toBe('under a minute')
  })
})
