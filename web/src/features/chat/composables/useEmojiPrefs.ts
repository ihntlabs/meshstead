import { ref } from 'vue'
import type { SkinTone } from '../lib/emojiData'

const RECENT_STORAGE_KEY = 'meshstead.emoji.recent'
const SKIN_TONE_STORAGE_KEY = 'meshstead.emoji.skinTone'
const MAX_RECENT = 24

function readRecent(): string[] {
  try {
    const raw = localStorage.getItem(RECENT_STORAGE_KEY)
    if (!raw) return []
    const parsed = JSON.parse(raw)
    if (!Array.isArray(parsed)) return []
    return parsed.filter((x): x is string => typeof x === 'string' && x.length > 0).slice(0, MAX_RECENT)
  } catch {
    return []
  }
}

function writeRecent(list: string[]) {
  try {
    localStorage.setItem(RECENT_STORAGE_KEY, JSON.stringify(list))
  } catch {
    // ignore storage errors
  }
}

function readSkinTone(): SkinTone {
  try {
    const raw = localStorage.getItem(SKIN_TONE_STORAGE_KEY)
    const n = Number(raw)
    if (n >= 0 && n <= 5 && Number.isInteger(n)) return n as SkinTone
  } catch {
    // ignore storage errors
  }
  return 0
}

function writeSkinTone(tone: SkinTone) {
  try {
    localStorage.setItem(SKIN_TONE_STORAGE_KEY, String(tone))
  } catch {
    // ignore storage errors
  }
}

const recentEmojis = ref<string[]>(readRecent())
const skinTone = ref<SkinTone>(readSkinTone())

export function useEmojiPrefs() {
  function recordRecent(unicode: string) {
    if (!unicode) return
    const next = [unicode, ...recentEmojis.value.filter((e) => e !== unicode)].slice(0, MAX_RECENT)
    recentEmojis.value = next
    writeRecent(next)
  }

  function setSkinTone(tone: SkinTone) {
    skinTone.value = tone
    writeSkinTone(tone)
  }

  return {
    recentEmojis,
    skinTone,
    recordRecent,
    setSkinTone,
  }
}
