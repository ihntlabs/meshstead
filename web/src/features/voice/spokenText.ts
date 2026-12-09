const THINK_BLOCK_RE = /<(?:think|thinking)(?:\s[^>]*)?>[\s\S]*?<\/(?:think|thinking)>/gi
const THINK_OPEN_RE = /<(?:think|thinking)(?=[\s>]|$)[\s\S]*$/i
const CODE_BLOCK_RE = /```[\s\S]*?```/g
const IMAGE_RE = /!\[([^\]]*)\]\((?:[^()]|\([^)]*\))*\)/g
const LINK_RE = /\[([^\]]+)\]\((?:[^()]|\([^)]*\))*\)/g
const URL_RE = /https?:\/\/\S+/g
const MEDIA_RE = /MEDIA:\S+?(?=[.,;:!?)\]]*(?:\s|$))/g
const INLINE_CODE_RE = /`([^`]+)`/g
const BOLD_STAR_RE = /\*\*([\s\S]+?)\*\*/g
const BOLD_UNDER_RE = /__([\s\S]+?)__/g
const ITALIC_STAR_RE = /(?<!\*)\*(?!\*)([\s\S]+?)(?<!\*)\*(?!\*)/g
const ITALIC_UNDER_RE = /(?<!_)_(?!_)([\s\S]+?)(?<!_)_(?!_)/g
const STRIKE_RE = /~~([\s\S]+?)~~/g
const HEADING_RE = /^[ \t]{0,3}#{1,6}[ \t]+(.+?)[ \t]*#*[ \t]*$/gm
const BLOCKQUOTE_RE = /^\s*>\s?/gm
const LIST_ITEM_RE = /^\s*(?:[-*+]|\d+[.)])\s+/gm
const HR_RE = /^\s*[-*_]{3,}\s*$/gm
const TABLE_PIPE_RE = /\s*\|\s*/g
const EMOJI_RE = /(?:\p{Extended_Pictographic}|\p{Emoji_Modifier}|[\u{1F1E6}-\u{1F1FF}]|\u200D)+/gu
const VARIATION_RE = /[\uFE0E\uFE0F]/g
const MULTI_SPACE_RE = /\s+/g

const STOP_PHRASES = new Set([
  'stop voice mode',
  'end voice call',
  'end call',
  'exit voice mode',
  'stop listening',
  'hang up',
])

const NOISE_ONLY_RE = /^(?:\[[^\]]+\]|\([^)]+\)|[\s.,!?;:\-–—…'"]*)$/

/**
 * Strips markdown, code blocks, URLs, <think> reasoning, and emojis so TTS reads natural prose.
 */
export function prepareSpokenText(raw: string): string {
  if (!raw) return ''
  let text = raw
  text = text.replace(THINK_BLOCK_RE, ' ')
  text = text.replace(THINK_OPEN_RE, ' ')
  text = text.replace(CODE_BLOCK_RE, ' ')
  text = text.replace(IMAGE_RE, (_, alt: string) => (alt ? ` ${alt} ` : ' '))
  text = text.replace(LINK_RE, '$1')
  text = text.replace(URL_RE, '')
  text = text.replace(MEDIA_RE, ' ')
  text = text.replace(INLINE_CODE_RE, '$1')
  text = text.replace(BOLD_STAR_RE, '$1')
  text = text.replace(BOLD_UNDER_RE, '$1')
  text = text.replace(ITALIC_STAR_RE, '$1')
  text = text.replace(ITALIC_UNDER_RE, '$1')
  text = text.replace(STRIKE_RE, '$1')
  text = text.replace(HEADING_RE, '$1, ')
  text = text.replace(BLOCKQUOTE_RE, '')
  text = text.replace(LIST_ITEM_RE, '')
  text = text.replace(HR_RE, '')
  text = text.replace(TABLE_PIPE_RE, '; ')
  text = text.replace(EMOJI_RE, '')
  text = text.replace(VARIATION_RE, '')
  return text.replace(MULTI_SPACE_RE, ' ').trim()
}

export function isVoiceStopPhrase(text: string): boolean {
  const normalized = text
    .trim()
    .toLowerCase()
    .replace(/[.!?,;:\s]+$/g, '')
  return STOP_PHRASES.has(normalized)
}

export function isEmptyOrNoiseTranscript(text: string): boolean {
  return NOISE_ONLY_RE.test(text.trim())
}
