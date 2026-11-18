import { describe, expect, it } from 'vitest'
import { networkSize } from '@/features/settings/networkSize'

/**
 * The same table as the C# `NetworkLine.Size` in `src/Meshstead.Tools/Egress/NetworkLine.cs`: decimal units, one decimal below 10,
 * none from 10, and a count that rounds to 1,000 of a unit written in the next one.
 */
describe('networkSize', () => {
  it.each([
    [0, '0 B'],
    [999, '999 B'],
    [1000, '1 KB'],
    [9_000, '9 KB'],
    [9_949, '9.9 KB'],
    [9_950, '10 KB'],
    [3_100_000, '3.1 MB'],
    [42_000_000, '42 MB'],
    [999_499, '999 KB'],
    [999_999, '1 MB'],
    [1_500_000_000, '1.5 GB'],
    [5_000_000_000_000_000, '5000 TB'],
  ])('writes %i as %s', (bytes, expected) => {
    expect(networkSize(bytes)).toBe(expected)
  })
})
