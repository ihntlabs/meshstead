import { useLocalStorage } from '@vueuse/core'
import type { SkinTone } from '../lib/emojiData'

const RECENT_STORAGE_KEY = 'meshstead.emoji.recent'
const SKIN_TONE_STORAGE_KEY = 'meshstead.emoji.skinTone'
const MAX_RECENT = 24

const recentEmojis = useLocalStorage<string[]>(RECENT_STORAGE_KEY, [], {
  serializer: {
    read: (raw) => {
      try {
        const parsed = JSON.parse(raw)
        if (!Array.isArray(parsed)) return []
        return parsed.filter((x): x is string => typeof x === 'string' && x.length > 0).slice(0, MAX_RECENT)
      } catch {
        return []
      }
    },
    write: (list) => JSON.stringify(list),
  },
})

const skinTone = useLocalStorage<SkinTone>(SKIN_TONE_STORAGE_KEY, 0, {
  serializer: {
    read: (raw) => {
      const n = Number(raw)
      return n >= 0 && n <= 5 && Number.isInteger(n) ? (n as SkinTone) : 0
    },
    write: (tone) => String(tone),
  },
})

export function useEmojiPrefs() {
  function recordRecent(unicode: string) {
    if (!unicode) return
    recentEmojis.value = [unicode, ...recentEmojis.value.filter((e) => e !== unicode)].slice(0, MAX_RECENT)
  }

  function setSkinTone(tone: SkinTone) {
    skinTone.value = tone
  }

  return {
    recentEmojis,
    skinTone,
    recordRecent,
    setSkinTone,
  }
}
