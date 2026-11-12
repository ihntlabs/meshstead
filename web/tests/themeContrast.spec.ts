/// <reference types="node" />
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, expect, it } from 'vitest'
import { THEMES } from '@/shared/lib/theme'

/**
 * Every theme, in light and dark, must keep its text readable: WCAG AA (4.5:1) for each pair of
 * tokens a component puts text on. The values are read straight from the theme blocks in main.css.
 */
const css = readFileSync(resolve(process.cwd(), 'src/shared/styles/main.css'), 'utf8') // vitest runs from web/

type Tokens = Record<string, string>

function block(theme: string, mode: 'light' | 'dark'): Tokens {
  const start = css.indexOf(`/* ---- Theme: ${theme}, ${mode} ---- */`)
  if (start < 0) throw new Error(`no ${mode} block for theme "${theme}"`)
  const next = css.indexOf('/* ----', start + 10)
  const end = css.indexOf("/* Tailwind's own palette", start)
  const text = css.slice(start, next > 0 && next < end ? next : end)
  const tokens: Tokens = {}
  for (const [, name, value] of text.matchAll(/--([\w-]+):\s*([^;]+);/g)) tokens[name!] = value!.trim()
  return tokens
}

type Rgb = [number, number, number]
const rgb = (hex: string): Rgb => {
  if (!/^#[0-9a-f]{6}$/i.test(hex)) throw new Error(`not a 6-digit hex colour: ${hex}`)
  return [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16)) as Rgb
}
const luminance = (c: Rgb) => {
  const [r, g, b] = c.map((v) => {
    const s = v / 255
    return s <= 0.03928 ? s / 12.92 : ((s + 0.055) / 1.055) ** 2.4
  }) as Rgb
  return 0.2126 * r + 0.7152 * g + 0.0722 * b
}
const contrast = (a: Rgb, b: Rgb) => {
  const [hi, lo] = [luminance(a), luminance(b)].sort((x, y) => y - x) as [number, number]
  return (hi + 0.05) / (lo + 0.05)
}
/** Text drawn at `alpha` over a background (Tailwind's `text-x/75`). */
const over = (fg: Rgb, bg: Rgb, alpha: number): Rgb => fg.map((v, i) => Math.round(v * alpha + bg[i]! * (1 - alpha))) as Rgb

/** [text token, background token, opacity of the text]. */
const TEXT_PAIRS: [string, string, number?][] = [
  ['foreground', 'background'],
  ['foreground', 'card'],
  ['foreground', 'muted'],
  ['foreground', 'code-bg'],
  ['card-foreground', 'card'],
  ['popover-foreground', 'popover'],
  ['primary-foreground', 'primary'],
  ['primary', 'background'],
  ['primary', 'card'],
  ['primary', 'sidebar-accent'],
  ['secondary-foreground', 'secondary'],
  ['muted-foreground', 'background'],
  ['muted-foreground', 'card'],
  ['muted-foreground', 'popover'],
  ['muted-foreground', 'muted'],
  ['muted-foreground', 'secondary'],
  ['muted-foreground', 'sidebar'],
  ['muted-foreground', 'sidebar-accent'],
  ['accent-foreground', 'accent'],
  ['destructive', 'background'],
  ['destructive', 'card'],
  ['destructive', 'popover'],
  ['sidebar-foreground', 'sidebar'],
  ['sidebar-accent-foreground', 'sidebar-accent'],
  ['sidebar-primary-foreground', 'sidebar-primary'],
  ['bubble-mine-foreground', 'bubble-mine'],
  ['bubble-person-foreground', 'bubble-person'],
  ['bubble-agent-foreground', 'bubble-agent'],
  ['bubble-agent-foreground', 'bubble-agent', 0.75], // work log lines
  ['avatar-person-foreground', 'avatar-person'],
  ['avatar-agent-foreground', 'avatar-agent'],
  ['notice-foreground', 'notice'],
  ['notice-foreground', 'notice', 0.8], // who decides
  ['notice-strong', 'notice'],
  ['code-comment', 'code-bg'],
  ['code-keyword', 'code-bg'],
  ['code-string', 'code-bg'],
  ['code-number', 'code-bg'],
  ['code-title', 'code-bg'],
  ['code-type', 'code-bg'],
  ['code-meta', 'code-bg'],
]
/** The focus ring carries meaning without text, so it needs 3:1 against what it sits on (WCAG 1.4.11). */
const MARK_PAIRS: [string, string][] = [
  ['ring', 'background'],
  ['ring', 'card'],
  ['ring', 'sidebar'],
]

describe('theme contrast', () => {
  for (const { id } of THEMES) {
    const light = block(id, 'light')
    const modes = { light, dark: { ...light, ...block(id, 'dark') } }

    it(`${id}_gives_every_token_a_value_in_light_and_names_the_same_colours_in_dark`, () => {
      const garden = block('garden', 'light')
      expect(Object.keys(light).sort()).toEqual(Object.keys(garden).sort())
      const colours = (t: Tokens) => Object.keys(t).filter((k) => /^#/.test(t[k]!)).sort()
      expect(colours(block(id, 'dark'))).toEqual(colours(light))
    })

    for (const [mode, tokens] of Object.entries(modes)) {
      it(`${id}_${mode}_text_meets_AA`, () => {
        const failures = TEXT_PAIRS.flatMap(([fg, bg, alpha = 1]) => {
          const ratio = contrast(over(rgb(tokens[fg]!), rgb(tokens[bg]!), alpha), rgb(tokens[bg]!))
          return ratio >= 4.5 ? [] : [`${fg}${alpha < 1 ? `/${alpha * 100}` : ''} on ${bg}: ${ratio.toFixed(2)}`]
        })
        expect(failures).toEqual([])
      })

      it(`${id}_${mode}_focus_ring_stands_out`, () => {
        const failures = MARK_PAIRS.flatMap(([fg, bg]) => {
          const ratio = contrast(rgb(tokens[fg]!), rgb(tokens[bg]!))
          return ratio >= 3 ? [] : [`${fg} on ${bg}: ${ratio.toFixed(2)}`]
        })
        expect(failures).toEqual([])
      })
    }
  }
})
