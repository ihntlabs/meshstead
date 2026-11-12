/**
 * A title for display: the markdown a first line often carries, taken out. Bold, italics,
 * strikethrough and inline code lose their marks, links keep their text, and leading heading,
 * quote and list markers go. The stored title is left as it is.
 *
 * Titles are cut at 60 characters (titleFrom), which can leave a mark without its pair
 * ("the **deploy pl…", "the `docker…"), so stray ** and backticks are dropped too.
 */
export function plainTitle(title: string): string {
  let s = title.trim()

  // Leading block markers, possibly stacked ("> - item").
  let before: string
  do {
    before = s
    s = s.replace(/^(?:#{1,6}\s+|>\s?|[-*+]\s+|\d+[.)]\s+)/, '').trimStart()
  } while (s !== before)

  // Split out code spans so their contents are kept exactly: [text, ticks, code, text, ...].
  const parts = s.split(/(`+)([^`]*?)\1/)
  s = parts
    .map((part, i) => {
      if (i % 3 === 1) return ''
      if (i % 3 === 2) return part
      return part
        .replace(/!?\[([^\]]*)\]\([^)]*\)/g, '$1')
        .replace(/\*\*(?=\S)(.+?)(?<=\S)\*\*/g, '$1')
        .replace(/(^|[^\w])__(?=\S)(.+?)(?<=\S)__(?!\w)/g, '$1$2')
        .replace(/~~(?=\S)(.+?)(?<=\S)~~/g, '$1')
        .replace(/(^|[^\w*])\*(?=\S)(.+?)(?<=\S)\*(?![\w*])/g, '$1$2')
        .replace(/(^|[^\w])_(?=\S)(.+?)(?<=\S)_(?!\w)/g, '$1$2')
        .replace(/\*\*|`/g, '')
    })
    .join('')

  return s.replace(/\s+/g, ' ').trim() || title.trim()
}
