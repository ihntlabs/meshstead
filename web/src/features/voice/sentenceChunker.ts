const SENTENCE_BOUNDARY_RE = /(?<=[.!?])(?:\s|\n)|(?:\n\n)/
const THINK_BLOCK_RE = /<(?:think|thinking)(?:\s[^>]*)?>[\s\S]*?<\/(?:think|thinking)>/gi
const THINK_OPEN_RE = /<(?:think|thinking)(?=[\s>]|$)/i

/**
 * Accumulates streamed token deltas, strips <think> blocks, and emits complete sentences
 * once they reach at least `minLen` characters so TTS starts speaking early.
 */
export class SentenceChunker {
  private readonly minLen: number
  private buf = ''

  constructor(minLen = 20) {
    this.minLen = minLen
  }

  feed(delta: string): string[] {
    if (!delta) return []
    this.buf = (this.buf + delta).replace(THINK_BLOCK_RE, '')
    if (THINK_OPEN_RE.test(this.buf)) {
      return []
    }

    const out: string[] = []
    let start = 0
    while (start < this.buf.length) {
      const slice = this.buf.slice(start)
      const match = SENTENCE_BOUNDARY_RE.exec(slice)
      if (!match) break

      const end = start + match.index + match[0].length
      const head = this.buf.slice(0, end)
      if (head.trim().length < this.minLen) {
        start = end
        continue
      }

      out.push(head.trim())
      this.buf = this.buf.slice(end)
      start = 0
    }
    return out
  }

  flush(): string[] {
    let tail = this.buf.replace(THINK_BLOCK_RE, '')
    this.buf = ''
    const openMatch = THINK_OPEN_RE.exec(tail)
    if (openMatch) {
      tail = tail.slice(0, openMatch.index)
    }
    const trimmed = tail.trim()
    return trimmed ? [trimmed] : []
  }

  reset(): void {
    this.buf = ''
  }
}
