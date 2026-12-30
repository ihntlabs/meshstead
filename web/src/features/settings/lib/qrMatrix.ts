/**
 * Pure TypeScript ISO/IEC 18004 QR Code encoder (Byte mode, ECC Level M, Versions 1–15).
 * Zero external dependencies and zero network calls; renders as an inline SVG path.
 */

export interface QrMatrix {
  version: number
  /** Matrix dimension excluding the quiet zone (21..77). */
  size: number
  /** Total SVG viewBox dimension including the 4-module quiet zone on each side. */
  svgSize: number
  /** Row-major boolean grid of dark modules (length === size * size). */
  modules: boolean[]
  /** Single SVG path data string for all dark modules shifted by the 4-module quiet zone. */
  svgPath: string
}

interface VersionSpec {
  version: number
  maxBytes: number
  ecPerBlock: number
  g1Blocks: number
  g1DataCw: number
  g2Blocks: number
  g2DataCw: number
  remainderBits: number
  alignment: readonly number[]
}

// Verified ISO/IEC 18004 ECC Level M (Byte mode) tables, Versions 1–15 (Appendix A).
const VERSION_SPECS: readonly VersionSpec[] = [
  { version: 1, maxBytes: 14, ecPerBlock: 10, g1Blocks: 1, g1DataCw: 16, g2Blocks: 0, g2DataCw: 0, remainderBits: 0, alignment: [] },
  { version: 2, maxBytes: 26, ecPerBlock: 16, g1Blocks: 1, g1DataCw: 28, g2Blocks: 0, g2DataCw: 0, remainderBits: 7, alignment: [6, 18] },
  { version: 3, maxBytes: 42, ecPerBlock: 26, g1Blocks: 1, g1DataCw: 44, g2Blocks: 0, g2DataCw: 0, remainderBits: 7, alignment: [6, 22] },
  { version: 4, maxBytes: 62, ecPerBlock: 18, g1Blocks: 2, g1DataCw: 32, g2Blocks: 0, g2DataCw: 0, remainderBits: 7, alignment: [6, 26] },
  { version: 5, maxBytes: 84, ecPerBlock: 24, g1Blocks: 2, g1DataCw: 43, g2Blocks: 0, g2DataCw: 0, remainderBits: 7, alignment: [6, 30] },
  { version: 6, maxBytes: 106, ecPerBlock: 16, g1Blocks: 4, g1DataCw: 27, g2Blocks: 0, g2DataCw: 0, remainderBits: 7, alignment: [6, 34] },
  { version: 7, maxBytes: 122, ecPerBlock: 18, g1Blocks: 4, g1DataCw: 31, g2Blocks: 0, g2DataCw: 0, remainderBits: 0, alignment: [6, 22, 38] },
  { version: 8, maxBytes: 152, ecPerBlock: 22, g1Blocks: 2, g1DataCw: 38, g2Blocks: 2, g2DataCw: 39, remainderBits: 0, alignment: [6, 24, 42] },
  { version: 9, maxBytes: 180, ecPerBlock: 22, g1Blocks: 3, g1DataCw: 36, g2Blocks: 2, g2DataCw: 37, remainderBits: 0, alignment: [6, 26, 46] },
  { version: 10, maxBytes: 213, ecPerBlock: 26, g1Blocks: 4, g1DataCw: 43, g2Blocks: 1, g2DataCw: 44, remainderBits: 0, alignment: [6, 28, 50] },
  { version: 11, maxBytes: 251, ecPerBlock: 30, g1Blocks: 1, g1DataCw: 50, g2Blocks: 4, g2DataCw: 51, remainderBits: 0, alignment: [6, 30, 54] },
  { version: 12, maxBytes: 287, ecPerBlock: 22, g1Blocks: 6, g1DataCw: 36, g2Blocks: 2, g2DataCw: 37, remainderBits: 0, alignment: [6, 32, 58] },
  { version: 13, maxBytes: 331, ecPerBlock: 22, g1Blocks: 8, g1DataCw: 37, g2Blocks: 1, g2DataCw: 38, remainderBits: 0, alignment: [6, 34, 62] },
  { version: 14, maxBytes: 362, ecPerBlock: 24, g1Blocks: 4, g1DataCw: 40, g2Blocks: 5, g2DataCw: 41, remainderBits: 3, alignment: [6, 26, 46, 66] },
  { version: 15, maxBytes: 412, ecPerBlock: 24, g1Blocks: 5, g1DataCw: 41, g2Blocks: 5, g2DataCw: 42, remainderBits: 3, alignment: [6, 26, 48, 70] },
]

export const QUIET_ZONE = 4

// GF(256) with primitive polynomial x^8 + x^4 + x^3 + x^2 + 1 (0x11d).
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
  if (a === 0 || b === 0) return 0
  return GF_EXP[GF_LOG[a]! + GF_LOG[b]!]!
}

function rsGeneratorPoly(degree: number): Uint8Array {
  let poly = new Uint8Array([1])
  for (let i = 0; i < degree; i++) {
    const next = new Uint8Array(poly.length + 1)
    const root = GF_EXP[i]!
    for (let j = 0; j < poly.length; j++) {
      next[j] = next[j]! ^ poly[j]!
      next[j + 1] = next[j + 1]! ^ gfMul(poly[j]!, root)
    }
    poly = next
  }
  return poly
}

function rsComputeEcc(data: Uint8Array, ecCount: number): Uint8Array {
  const gen = rsGeneratorPoly(ecCount)
  const rem = new Uint8Array(ecCount)
  for (let i = 0; i < data.length; i++) {
    const factor = data[i]! ^ rem[0]!
    rem.copyWithin(0, 1)
    rem[ecCount - 1] = 0
    if (factor !== 0) {
      for (let j = 0; j < ecCount; j++) {
        rem[j] = rem[j]! ^ gfMul(gen[j + 1]!, factor)
      }
    }
  }
  return rem
}

function bchRemainder(value: number, generator: number, genDegree: number): number {
  let v = value << genDegree
  for (let i = 31; i >= genDegree; i--) {
    if ((v >>> i) & 1) v ^= generator << (i - genDegree)
  }
  return v
}

export function formatInfoBits(mask: number): number {
  // ECC Level M = 0b00.
  const data = (0b00 << 3) | (mask & 0x07)
  return ((data << 10) | bchRemainder(data, 0x537, 10)) ^ 0x5412
}

export function versionInfoBits(version: number): number {
  return (version << 12) | bchRemainder(version, 0x1f25, 12)
}

function encodeDataCodewords(bytes: Uint8Array, spec: VersionSpec): Uint8Array {
  const totalDataCw = spec.g1Blocks * spec.g1DataCw + spec.g2Blocks * spec.g2DataCw
  const capacityBits = totalDataCw * 8
  const bits: number[] = []

  const pushBits = (value: number, length: number) => {
    for (let i = length - 1; i >= 0; i--) bits.push((value >>> i) & 1)
  }

  // Byte mode indicator (0b0100) + character count indicator (8 bits for v1–9, 16 bits for v10–15).
  pushBits(0b0100, 4)
  pushBits(bytes.length, spec.version <= 9 ? 8 : 16)
  for (const b of bytes) pushBits(b, 8)

  // Terminator (up to 4 zero bits).
  const terminator = Math.min(4, capacityBits - bits.length)
  for (let i = 0; i < terminator; i++) bits.push(0)

  // Pad to byte boundary.
  while (bits.length % 8 !== 0) bits.push(0)

  const out = new Uint8Array(totalDataCw)
  let cwIndex = 0
  for (let i = 0; i < bits.length; i += 8) {
    let v = 0
    for (let b = 0; b < 8; b++) v = (v << 1) | bits[i + b]!
    out[cwIndex++] = v
  }

  // Alternating pad codewords 0xEC, 0x11.
  let padToggle = 0
  while (cwIndex < totalDataCw) {
    out[cwIndex++] = padToggle === 0 ? 0xec : 0x11
    padToggle ^= 1
  }
  return out
}

function interleaveCodewords(dataCw: Uint8Array, spec: VersionSpec): Uint8Array {
  const dataBlocks: Uint8Array[] = []
  const ecBlocks: Uint8Array[] = []
  let offset = 0
  let maxDataLen = 0

  const addGroup = (count: number, size: number) => {
    for (let b = 0; b < count; b++) {
      const slice = dataCw.slice(offset, offset + size)
      offset += size
      dataBlocks.push(slice)
      ecBlocks.push(rsComputeEcc(slice, spec.ecPerBlock))
      if (size > maxDataLen) maxDataLen = size
    }
  }

  addGroup(spec.g1Blocks, spec.g1DataCw)
  addGroup(spec.g2Blocks, spec.g2DataCw)

  const totalBlocks = dataBlocks.length
  const totalBytes = dataCw.length + totalBlocks * spec.ecPerBlock
  const result = new Uint8Array(totalBytes)
  let out = 0

  for (let i = 0; i < maxDataLen; i++) {
    for (let b = 0; b < totalBlocks; b++) {
      const blk = dataBlocks[b]!
      if (i < blk.length) result[out++] = blk[i]!
    }
  }
  for (let i = 0; i < spec.ecPerBlock; i++) {
    for (let b = 0; b < totalBlocks; b++) {
      result[out++] = ecBlocks[b]![i]!
    }
  }
  return result
}

function buildFunctionLayer(spec: VersionSpec): { size: number; modules: Uint8Array; isFunction: Uint8Array } {
  const size = spec.version * 4 + 17
  const modules = new Uint8Array(size * size)
  const isFunction = new Uint8Array(size * size)

  const setFn = (r: number, c: number, dark: boolean) => {
    if (r < 0 || c < 0 || r >= size || c >= size) return
    const idx = r * size + c
    modules[idx] = dark ? 1 : 0
    isFunction[idx] = 1
  }

  // Finder patterns + 1-module white separators.
  const drawFinder = (top: number, left: number) => {
    for (let dr = -1; dr <= 7; dr++) {
      for (let dc = -1; dc <= 7; dc++) {
        const inOuter = dr >= 0 && dr <= 6 && dc >= 0 && dc <= 6
        const onBorder = dr === 0 || dr === 6 || dc === 0 || dc === 6
        const inCenter = dr >= 2 && dr <= 4 && dc >= 2 && dc <= 4
        setFn(top + dr, left + dc, inOuter && (onBorder || inCenter))
      }
    }
  }
  drawFinder(0, 0)
  drawFinder(0, size - 7)
  drawFinder(size - 7, 0)

  // Timing patterns.
  for (let i = 8; i < size - 8; i++) {
    const dark = i % 2 === 0
    setFn(6, i, dark)
    setFn(i, 6, dark)
  }

  // Alignment patterns (skipping the 3 finder corners).
  for (const r of spec.alignment) {
    for (const c of spec.alignment) {
      const overlapsFinder =
        (r <= 8 && c <= 8) || (r <= 8 && c >= size - 9) || (r >= size - 9 && c <= 8)
      if (overlapsFinder) continue
      for (let dr = -2; dr <= 2; dr++) {
        for (let dc = -2; dc <= 2; dc++) {
          const dist = Math.max(Math.abs(dr), Math.abs(dc))
          setFn(r + dr, c + dc, dist === 0 || dist === 2)
        }
      }
    }
  }

  // Reserve format info areas (skipping row/col 6 timing pattern modules).
  for (let i = 0; i <= 8; i++) {
    if (i !== 6) {
      setFn(8, i, false)
      setFn(i, 8, false)
    }
  }
  for (let i = 0; i < 8; i++) setFn(8, size - 1 - i, false)
  for (let i = 0; i < 7; i++) setFn(size - 1 - i, 8, false)

  // Dark module at (4 * version + 9, 8).
  setFn(spec.version * 4 + 9, 8, true)

  // Version info areas (Versions 7–15).
  if (spec.version >= 7) {
    const vBits = versionInfoBits(spec.version)
    for (let i = 0; i < 18; i++) {
      const dark = ((vBits >>> i) & 1) === 1
      const a = size - 11 + (i % 3)
      const b = Math.floor(i / 3)
      setFn(a, b, dark)
      setFn(b, a, dark)
    }
  }

  return { size, modules, isFunction }
}

function writeFormatInfo(modules: Uint8Array, size: number, mask: number) {
  const bits = formatInfoBits(mask)
  const bit = (i: number) => ((bits >>> i) & 1)

  // Top-left copy (MSB at (8,0) -> LSB at (0,8)).
  for (let i = 0; i <= 5; i++) modules[8 * size + i] = bit(14 - i)
  modules[8 * size + 7] = bit(8)
  modules[8 * size + 8] = bit(7)
  modules[7 * size + 8] = bit(6)
  for (let i = 0; i <= 5; i++) modules[(5 - i) * size + 8] = bit(5 - i)

  // Split copy (bottom-left vertical, top-right horizontal).
  for (let i = 0; i <= 6; i++) modules[(size - 1 - i) * size + 8] = bit(14 - i)
  for (let i = 0; i <= 7; i++) modules[8 * size + (size - 8 + i)] = bit(7 - i)
}

function placeDataBits(modules: Uint8Array, isFunction: Uint8Array, size: number, codewords: Uint8Array) {
  const totalBits = codewords.length * 8
  let bitIdx = 0
  let up = true

  for (let col = size - 1; col >= 1; col -= 2) {
    if (col === 6) col-- // Skip vertical timing pattern.
    for (let step = 0; step < size; step++) {
      const row = up ? size - 1 - step : step
      for (let dx = 0; dx < 2; dx++) {
        const c = col - dx
        const idx = row * size + c
        if (isFunction[idx]) continue
        if (bitIdx < totalBits) {
          const byte = codewords[bitIdx >>> 3]!
          modules[idx] = (byte >>> (7 - (bitIdx & 7))) & 1
          bitIdx++
        } else {
          modules[idx] = 0
        }
      }
    }
    up = !up
  }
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

function computePenalty(modules: Uint8Array, size: number): number {
  let penalty = 0

  // Rule 1: runs of 5+ same-color modules in rows and columns.
  for (let r = 0; r < size; r++) {
    let runColor = modules[r * size]!
    let runLen = 1
    for (let c = 1; c < size; c++) {
      const color = modules[r * size + c]!
      if (color === runColor) {
        runLen++
      } else {
        if (runLen >= 5) penalty += 3 + (runLen - 5)
        runColor = color
        runLen = 1
      }
    }
    if (runLen >= 5) penalty += 3 + (runLen - 5)
  }
  for (let c = 0; c < size; c++) {
    let runColor = modules[c]!
    let runLen = 1
    for (let r = 1; r < size; r++) {
      const color = modules[r * size + c]!
      if (color === runColor) {
        runLen++
      } else {
        if (runLen >= 5) penalty += 3 + (runLen - 5)
        runColor = color
        runLen = 1
      }
    }
    if (runLen >= 5) penalty += 3 + (runLen - 5)
  }

  // Rule 2: 2x2 blocks of identical color.
  for (let r = 0; r < size - 1; r++) {
    for (let c = 0; c < size - 1; c++) {
      const v = modules[r * size + c]!
      if (
        v === modules[r * size + c + 1]! &&
        v === modules[(r + 1) * size + c]! &&
        v === modules[(r + 1) * size + c + 1]!
      ) {
        penalty += 3
      }
    }
  }

  // Rule 3: finder-like 1:1:3:1:1 patterns with 4-module white margin on either side.
  const isPattern = (line: Uint8Array, start: number): boolean =>
    line[start] === 1 &&
    line[start + 1] === 0 &&
    line[start + 2] === 1 &&
    line[start + 3] === 1 &&
    line[start + 4] === 1 &&
    line[start + 5] === 0 &&
    line[start + 6] === 1

  const isQuiet = (line: Uint8Array, start: number): boolean => {
    for (let k = 0; k < 4; k++) {
      const idx = start + k
      if (idx >= 0 && idx < size && line[idx] !== 0) return false
    }
    return true
  }

  const lineBuf = new Uint8Array(size)
  for (let i = 0; i < size; i++) {
    // Row
    for (let j = 0; j < size; j++) lineBuf[j] = modules[i * size + j]!
    for (let j = 0; j <= size - 7; j++) {
      if (isPattern(lineBuf, j) && (isQuiet(lineBuf, j - 4) || isQuiet(lineBuf, j + 7))) penalty += 40
    }
    // Column
    for (let j = 0; j < size; j++) lineBuf[j] = modules[j * size + i]!
    for (let j = 0; j <= size - 7; j++) {
      if (isPattern(lineBuf, j) && (isQuiet(lineBuf, j - 4) || isQuiet(lineBuf, j + 7))) penalty += 40
    }
  }

  // Rule 4: balance of dark modules relative to 50%.
  let darkCount = 0
  for (let i = 0; i < modules.length; i++) darkCount += modules[i]!
  const k = Math.floor(Math.abs(darkCount * 20 - modules.length * 10) / modules.length)
  penalty += k * 10

  return penalty
}

function buildSvgPath(modules: Uint8Array, size: number): string {
  const parts: string[] = []
  for (let r = 0; r < size; r++) {
    let c = 0
    while (c < size) {
      if (!modules[r * size + c]) {
        c++
        continue
      }
      const start = c
      while (c < size && modules[r * size + c]) c++
      parts.push(`M${start + QUIET_ZONE} ${r + QUIET_ZONE}h${c - start}v1h-${c - start}z`)
    }
  }
  return parts.join('')
}

/** Encodes a UTF-8 string into a QR Code matrix (ECC Level M, Versions 1–15). */
export function encodeQrMatrix(text: string): QrMatrix {
  const bytes = new TextEncoder().encode(text)
  const spec = VERSION_SPECS.find((v) => bytes.length <= v.maxBytes)
  if (!spec) {
    throw new RangeError(`QR input exceeds maximum supported length of 412 UTF-8 bytes (got ${bytes.length}).`)
  }

  const dataCw = encodeDataCodewords(bytes, spec)
  const interleaved = interleaveCodewords(dataCw, spec)
  const { size, modules: base, isFunction } = buildFunctionLayer(spec)
  placeDataBits(base, isFunction, size, interleaved)

  let bestMask = 0
  let bestPenalty = Number.POSITIVE_INFINITY
  let bestModules = base

  for (let mask = 0; mask < 8; mask++) {
    const candidate = base.slice()
    for (let r = 0; r < size; r++) {
      for (let c = 0; c < size; c++) {
        const idx = r * size + c
        if (!isFunction[idx] && maskBit(mask, r, c)) candidate[idx] = candidate[idx]! ^ 1
      }
    }
    writeFormatInfo(candidate, size, mask)
    const penalty = computePenalty(candidate, size)
    if (penalty < bestPenalty) {
      bestPenalty = penalty
      bestMask = mask
      bestModules = candidate
    }
  }

  // Ensure format info matches winning mask (already written into bestModules).
  void bestMask

  return {
    version: spec.version,
    size,
    svgSize: size + QUIET_ZONE * 2,
    modules: Array.from(bestModules, (v) => v === 1),
    svgPath: buildSvgPath(bestModules, size),
  }
}

export { VERSION_SPECS as _QR_VERSION_SPECS }
