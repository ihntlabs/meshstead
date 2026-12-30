import { describe, expect, it } from 'vitest'
import {
  _QR_VERSION_SPECS,
  encodeQrMatrix,
  formatInfoBits,
  QUIET_ZONE,
  versionInfoBits,
} from '@/features/settings/lib/qrMatrix'

// Standard GF(256) evaluation for Reed-Solomon syndrome verification.
const GF_EXP = new Uint8Array(512)
const GF_LOG = new Uint8Array(256)
{
  let x = 1
  for (let i = 0; i < 255; i++) {
    GF_EXP[i] = x
    GF_LOG[x] = i
    x <<= 1
    if (x & 0x100) x ^= 0x11d
  }
  for (let i = 255; i < 512; i++) GF_EXP[i] = GF_EXP[i - 255]!
}
function gfMul(a: number, b: number): number {
  return a === 0 || b === 0 ? 0 : GF_EXP[GF_LOG[a]! + GF_LOG[b]!]!
}
function rsSyndromesZero(block: Uint8Array, ecCount: number): boolean {
  for (let i = 0; i < ecCount; i++) {
    const root = GF_EXP[i]!
    let val = 0
    for (let j = 0; j < block.length; j++) {
      val = gfMul(val, root) ^ block[j]!
    }
    if (val !== 0) return false
  }
  return true
}

function maskBit(mask: number, r: number, c: number): boolean {
  switch (mask) {
    case 0: return (r + c) % 2 === 0
    case 1: return r % 2 === 0
    case 2: return c % 3 === 0
    case 3: return (r + c) % 3 === 0
    case 4: return (Math.floor(r / 2) + Math.floor(c / 3)) % 2 === 0
    case 5: return ((r * c) % 2) + ((r * c) % 3) === 0
    case 6: return (((r * c) % 2) + ((r * c) % 3)) % 2 === 0
    case 7: return (((r + c) % 2) + ((r * c) % 3)) % 2 === 0
    default: return false
  }
}

function buildFunctionMask(version: number, size: number, alignment: readonly number[]): Uint8Array {
  const fn = new Uint8Array(size * size)
  const mark = (r: number, c: number) => {
    if (r >= 0 && c >= 0 && r < size && c < size) fn[r * size + c] = 1
  }
  for (const [top, left] of [[0, 0], [0, size - 7], [size - 7, 0]] as const) {
    for (let dr = -1; dr <= 7; dr++) {
      for (let dc = -1; dc <= 7; dc++) mark(top + dr, left + dc)
    }
  }
  for (let i = 8; i < size - 8; i++) {
    mark(6, i)
    mark(i, 6)
  }
  for (const r of alignment) {
    for (const c of alignment) {
      const overlapsFinder =
        (r <= 8 && c <= 8) || (r <= 8 && c >= size - 9) || (r >= size - 9 && c <= 8)
      if (overlapsFinder) continue
      for (let dr = -2; dr <= 2; dr++) {
        for (let dc = -2; dc <= 2; dc++) mark(r + dr, c + dc)
      }
    }
  }
  for (let i = 0; i <= 8; i++) {
    mark(8, i)
    mark(i, 8)
  }
  for (let i = 0; i < 8; i++) mark(8, size - 1 - i)
  for (let i = 0; i < 7; i++) mark(size - 1 - i, 8)
  mark(version * 4 + 9, 8)
  if (version >= 7) {
    for (let i = 0; i < 18; i++) {
      const a = size - 11 + (i % 3)
      const b = Math.floor(i / 3)
      mark(a, b)
      mark(b, a)
    }
  }
  return fn
}

function readTopLeftFormat(modules: boolean[], size: number): number {
  const bit = (r: number, c: number) => (modules[r * size + c] ? 1 : 0)
  let bits = 0
  for (let i = 0; i <= 5; i++) bits = (bits << 1) | bit(8, i)
  bits = (bits << 1) | bit(8, 7)
  bits = (bits << 1) | bit(8, 8)
  bits = (bits << 1) | bit(7, 8)
  for (let i = 5; i >= 0; i--) bits = (bits << 1) | bit(i, 8)
  return bits
}

function readSplitFormat(modules: boolean[], size: number): number {
  const bit = (r: number, c: number) => (modules[r * size + c] ? 1 : 0)
  let bits = 0
  for (let i = 0; i <= 6; i++) bits = (bits << 1) | bit(size - 1 - i, 8)
  for (let i = 0; i <= 7; i++) bits = (bits << 1) | bit(8, size - 8 + i)
  return bits
}

function decodeAndVerifyQr(text: string) {
  const qr = encodeQrMatrix(text)
  const spec = _QR_VERSION_SPECS.find((v) => v.version === qr.version)!
  const fn = buildFunctionMask(qr.version, qr.size, spec.alignment)

  const fmtTopLeft = readTopLeftFormat(qr.modules, qr.size)
  const fmtSplit = readSplitFormat(qr.modules, qr.size)
  expect(fmtTopLeft).toBe(fmtSplit)

  let matchedMask = -1
  for (let m = 0; m < 8; m++) {
    if (formatInfoBits(m) === fmtTopLeft) matchedMask = m
  }
  expect(matchedMask).toBeGreaterThanOrEqual(0)

  // Read interleaved codeword bits in zigzag order and unmask.
  const totalDataCw = spec.g1Blocks * spec.g1DataCw + spec.g2Blocks * spec.g2DataCw
  const totalBlocks = spec.g1Blocks + spec.g2Blocks
  const totalCw = totalDataCw + totalBlocks * spec.ecPerBlock
  const rawBits: number[] = []
  let up = true
  for (let col = qr.size - 1; col >= 1; col -= 2) {
    if (col === 6) col--
    for (let step = 0; step < qr.size; step++) {
      const row = up ? qr.size - 1 - step : step
      for (let dx = 0; dx < 2; dx++) {
        const c = col - dx
        const idx = row * qr.size + c
        if (fn[idx]) continue
        const raw = qr.modules[idx] ? 1 : 0
        rawBits.push(raw ^ (maskBit(matchedMask, row, c) ? 1 : 0))
      }
    }
    up = !up
  }
  expect(rawBits.length).toBe(totalCw * 8 + spec.remainderBits)

  const codewords = new Uint8Array(totalCw)
  for (let i = 0; i < totalCw; i++) {
    let v = 0
    for (let b = 0; b < 8; b++) v = (v << 1) | rawBits[i * 8 + b]!
    codewords[i] = v
  }

  // Deinterleave data + EC blocks and assert Reed-Solomon syndromes are all zero.
  const blockLengths: number[] = [
    ...Array<number>(spec.g1Blocks).fill(spec.g1DataCw),
    ...Array<number>(spec.g2Blocks).fill(spec.g2DataCw),
  ]
  const dataBlocks = blockLengths.map((len) => new Uint8Array(len))
  const ecBlocks = blockLengths.map(() => new Uint8Array(spec.ecPerBlock))
  const maxDataLen = Math.max(...blockLengths)
  let pos = 0
  for (let i = 0; i < maxDataLen; i++) {
    for (let b = 0; b < totalBlocks; b++) {
      if (i < blockLengths[b]!) dataBlocks[b]![i] = codewords[pos++]!
    }
  }
  for (let i = 0; i < spec.ecPerBlock; i++) {
    for (let b = 0; b < totalBlocks; b++) ecBlocks[b]![i] = codewords[pos++]!
  }
  for (let b = 0; b < totalBlocks; b++) {
    const full = new Uint8Array(blockLengths[b]! + spec.ecPerBlock)
    full.set(dataBlocks[b]!, 0)
    full.set(ecBlocks[b]!, blockLengths[b]!)
    expect(rsSyndromesZero(full, spec.ecPerBlock)).toBe(true)
  }

  // Reconstruct bitstream and decode UTF-8 byte-mode payload.
  const dataStream = new Uint8Array(totalDataCw)
  let dPos = 0
  for (const blk of dataBlocks) {
    dataStream.set(blk, dPos)
    dPos += blk.length
  }
  let bitCursor = 0
  const readBits = (count: number) => {
    let v = 0
    for (let i = 0; i < count; i++) {
      v = (v << 1) | ((dataStream[bitCursor >>> 3]! >>> (7 - (bitCursor & 7))) & 1)
      bitCursor++
    }
    return v
  }
  expect(readBits(4)).toBe(0b0100) // Byte mode
  const byteLen = readBits(qr.version <= 9 ? 8 : 16)
  const payload = new Uint8Array(byteLen)
  for (let i = 0; i < byteLen; i++) payload[i] = readBits(8)
  expect(new TextDecoder().decode(payload)).toBe(text)
  return qr
}

describe('qrMatrix (ISO/IEC 18004 ECC Level M, Byte mode)', () => {
  it('matches Appendix A capacity math (freeModules === totalCw * 8 + remainderBits) for all versions 1–15', () => {
    for (const spec of _QR_VERSION_SPECS) {
      const size = spec.version * 4 + 17
      const fn = buildFunctionMask(spec.version, size, spec.alignment)
      let freeModules = 0
      for (let i = 0; i < fn.length; i++) {
        if (!fn[i]) freeModules++
      }
      const totalDataCw = spec.g1Blocks * spec.g1DataCw + spec.g2Blocks * spec.g2DataCw
      const totalCw = totalDataCw + (spec.g1Blocks + spec.g2Blocks) * spec.ecPerBlock
      expect(freeModules).toBe(totalCw * 8 + spec.remainderBits)
    }
  })

  it('produces exact ISO/IEC 18004 format info bits for ECC Level M masks 0–7', () => {
    // ISO/IEC 18004 Table C.1 (ECC M = 00)
    expect([0, 1, 2, 3, 4, 5, 6, 7].map((m) => formatInfoBits(m))).toEqual([
      0x5412, 0x5125, 0x5e7c, 0x5b4b, 0x45f9, 0x40ce, 0x4f97, 0x4aa0,
    ])
  })

  it('produces exact ISO/IEC 18004 version info bits for versions 7–15', () => {
    // ISO/IEC 18004 Table D.1
    expect([7, 8, 9, 10, 11, 12, 13, 14, 15].map((v) => versionInfoBits(v))).toEqual([
      0x07c94, 0x085bc, 0x09a99, 0x0a4d3, 0x0bbf6, 0x0c762, 0x0d847, 0x0e60d, 0x0f928,
    ])
  })

  it('encodes and round-trip verifies representative payloads across Versions 1, 2, 6, 8, 10, and 15', () => {
    // v1 (<=14B), v2 multi-byte UTF-8 (20B), typical otpauth v6, longer v8, 16-bit count v10+, max v15 (412B)
    const v1 = decodeAndVerifyQr('hello world')
    expect(v1.version).toBe(1)
    expect(v1.size).toBe(21)
    expect(v1.svgSize).toBe(21 + QUIET_ZONE * 2)

    const utf8 = decodeAndVerifyQr('🔑🔑🔑🔑🔑') // 5 chars, 20 UTF-8 bytes -> Version 2
    expect(utf8.version).toBe(2)

    const otpAuth = 'otpauth://totp/Meshstead:jeff%40example.com?secret=JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP&issuer=Meshstead&algorithm=SHA1&digits=6&period=30'
    const vOtp = decodeAndVerifyQr(otpAuth)
    expect(vOtp.version).toBeGreaterThanOrEqual(7)
    expect(vOtp.svgPath.startsWith('M')).toBe(true)
    // Deterministic output
    expect(encodeQrMatrix(otpAuth).svgPath).toBe(vOtp.svgPath)

    const longOtpAuth = `otpauth://totp/${'A'.repeat(40)}:${'u'.repeat(40)}?secret=JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP&issuer=${'A'.repeat(40)}&algorithm=SHA1&digits=6&period=30`
    const vLong = decodeAndVerifyQr(longOtpAuth)
    expect(vLong.version).toBeGreaterThanOrEqual(10)

    const v15 = decodeAndVerifyQr('X'.repeat(412))
    expect(v15.version).toBe(15)
    expect(v15.size).toBe(77)
  })

  it('draws valid finder patterns, timing patterns, and dark module', () => {
    const qr = encodeQrMatrix('https://meshstead.local')
    const at = (r: number, c: number) => qr.modules[r * qr.size + c]
    // Top-left finder center 3x3 is dark, ring at offset 1 is light, border at 0/6 is dark.
    expect(at(0, 0)).toBe(true)
    expect(at(3, 3)).toBe(true)
    expect(at(1, 1)).toBe(false)
    expect(at(7, 7)).toBe(false)
    // Dark module at (4 * version + 9, 8).
    expect(at(4 * qr.version + 9, 8)).toBe(true)
    // Timing pattern alternates starting dark at index 6.
    expect(at(6, 8)).toBe(true)
    expect(at(6, 9)).toBe(false)
    expect(at(8, 6)).toBe(true)
    expect(at(9, 6)).toBe(false)
  })

  it('throws RangeError when input exceeds 412 UTF-8 bytes', () => {
    expect(() => encodeQrMatrix('a'.repeat(413))).toThrow(RangeError)
    // 104 4-byte UTF-8 emojis = 416 bytes > 412 max.
    expect(() => encodeQrMatrix('🔐'.repeat(104))).toThrow(RangeError)
  })
})
