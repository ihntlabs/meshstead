import { describe, expect, it } from 'vitest'
import { isInternalSpaPath, renderMarkdown } from '@/shared/lib/markdown'

/** Render, then parse, so tests look at the DOM a reader would get. */
function dom(markdown: string) {
  const host = document.createElement('div')
  host.innerHTML = renderMarkdown(markdown)
  return host
}

describe('links in rendered output', () => {
  it('an_https_link_is_a_link', () => {
    const a = dom('[docs](https://docs.example/start)').querySelector('a')
    expect(a?.getAttribute('href')).toBe('https://docs.example/start')
    expect(a?.textContent).toBe('docs')
  })

  it('a_mailto_link_is_a_link', () => {
    expect(dom('[write](mailto:jeff@example.com)').querySelector('a')?.getAttribute('href')).toBe('mailto:jeff@example.com')
  })

  it('a_plain_http_link_is_plain_text', () => {
    for (const md of ['[status](http://x.example/health)', 'see http://x.example/health']) {
      const d = dom(md)
      expect(d.querySelector('a'), md).toBeNull()
      expect(d.textContent, md).toMatch(/status|http:\/\/x\.example\/health/)
    }
  })

  it('javascript_data_vbscript_and_file_links_never_become_links', () => {
    for (const href of ['javascript:alert(1)', 'data:text/html,<b>x</b>', 'vbscript:msgbox(1)', 'file:///etc/passwd', '/admin/people']) {
      const d = dom(`[click me](${href})`)
      expect(d.querySelector('a'), href).toBeNull()
      expect(d.querySelector('[href]'), href).toBeNull()
      expect(d.textContent, href).toContain('click me')
    }
  })

  it('every_link_opens_a_new_tab_with_no_opener_referrer_or_follow', () => {
    for (const md of ['[a](https://a.example)', 'https://b.example/x', '[m](mailto:m@example.com)']) {
      const a = dom(md).querySelector('a')!
      expect(a.getAttribute('target'), md).toBe('_blank')
      expect(a.getAttribute('rel'), md).toBe('noopener noreferrer nofollow')
    }
  })

  it('link_text_that_looks_like_another_host_shows_the_real_host', () => {
    const d = dom('[https://paypal.com/login](https://paypa1.example/steal)')
    expect(d.querySelector('a')?.getAttribute('href')).toBe('https://paypa1.example/steal')
    expect(d.querySelector('.md-link-host')?.textContent).toBe('goes to paypa1.example')

    // A bare domain counts as a URL too.
    expect(dom('[paypal.com](https://paypa1.example/)').querySelector('.md-link-host')?.textContent).toBe('goes to paypa1.example')
  })

  it('link_text_naming_the_same_host_or_plain_words_shows_no_host', () => {
    for (const md of ['[https://docs.example/a](https://docs.example/b)', 'https://docs.example/a', '[the docs](https://docs.example/)', '[www.docs.example](https://docs.example/)']) {
      expect(dom(md).querySelector('.md-link-host'), md).toBeNull()
    }
  })

  it('allowlisted_internal_spa_paths_render_as_in_app_links_without_target_blank', () => {
    const appUuid = '12345678-1234-4123-8123-123456789abc'
    const roomUuid = 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee'
    const threadUuid = '11111111-2222-4333-8444-555555555555'

    const allowed = [
      '/apps',
      '/boards',
      '/lists',
      `/apps/${appUuid}`,
      `/boards/${appUuid}`,
      `/lists/${appUuid}`,
      `/rooms/${roomUuid}`,
      `/rooms/${roomUuid}/threads/${threadUuid}`,
    ]
    for (const href of allowed) {
      expect(isInternalSpaPath(href), href).toBe(true)
      const a = dom(`[open](${href})`).querySelector('a')
      expect(a?.getAttribute('href'), href).toBe(href)
      expect(a?.getAttribute('data-internal-href'), href).toBe(href)
      expect(a?.getAttribute('target'), href).toBeNull()
      expect(a?.getAttribute('rel'), href).toBeNull()
    }

    const rejected = [
      '/admin/people',
      '/admin/apps',
      '//evil.example/apps/12345678-1234-4123-8123-123456789abc',
      `/apps/${appUuid}?x=1`,
      `/apps/${appUuid}#top`,
      `/apps/${appUuid}\\evil`,
      `/apps/%2f${appUuid}`,
      `/apps/../admin`,
      `/apps/${appUuid}@evil`,
      `/rooms/${roomUuid}/settings`,
      '/rooms',
    ]
    for (const href of rejected) {
      expect(isInternalSpaPath(href), href).toBe(false)
      expect(dom(`[open](${href})`).querySelector('a'), href).toBeNull()
    }
  })

  it('auto_linkifies_bare_uuid_internal_paths_without_partial_matches_or_code_blocks', () => {
    const appUuid = '12345678-1234-4123-8123-123456789abc'
    const roomUuid = 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee'
    const threadUuid = '11111111-2222-4333-8444-555555555555'

    const d = dom(`Open /apps/${appUuid}. Also (/rooms/${roomUuid}/threads/${threadUuid}) and /lists/${appUuid}!`)
    const links = [...d.querySelectorAll('a')].map((a) => ({
      href: a.getAttribute('href'),
      internal: a.getAttribute('data-internal-href'),
      target: a.getAttribute('target'),
    }))
    expect(links).toEqual([
      { href: `/apps/${appUuid}`, internal: `/apps/${appUuid}`, target: null },
      { href: `/rooms/${roomUuid}/threads/${threadUuid}`, internal: `/rooms/${roomUuid}/threads/${threadUuid}`, target: null },
      { href: `/lists/${appUuid}`, internal: `/lists/${appUuid}`, target: null },
    ])

    // Does not linkify inside code, pre, external/http URLs, or /api/ prefixes.
    for (const md of [
      `\`/apps/${appUuid}\``,
      `\`\`\`\n/apps/${appUuid}\n\`\`\``,
      `http://x.example/apps/${appUuid}`,
      `See /api/apps/${appUuid}`,
      `Check /apps/${appUuid}/extra`,
      `Check /apps/${appUuid}?foo=1`,
      'Browse /apps to see all apps.',
    ]) {
      expect(dom(md).querySelector('a'), md).toBeNull()
    }
  })
})

describe('invisible characters', () => {
  const tagA = String.fromCodePoint(0xe0041)

  it('a_tag_character_in_a_link_is_removed_from_the_href', () => {
    const a = dom(`[docs](https://docs.example/a${tagA}b)`).querySelector('a')
    expect(a?.getAttribute('href')).toBe('https://docs.example/ab')
  })

  it('zero_width_and_bidi_characters_are_removed_from_hrefs_and_image_addresses', () => {
    const a = dom('[x](https://docs.example/\u200Bp\u202Eq\u2066r)').querySelector('a')
    expect(a?.getAttribute('href')).toBe('https://docs.example/pqr')
    const card = dom(`![x](https://img.example/a\u200Db${tagA}.png)`).querySelector('[data-load-image]')
    expect(card?.getAttribute('data-src')).toBe('https://img.example/ab.png')
  })

  it('a_tag_character_in_text_shows_a_visible_marker', () => {
    const d = dom(`please${tagA} reply`)
    const marker = d.querySelector('.md-invisible')
    expect(marker?.textContent).toBe('⟦U+E0041⟧')
    expect(d.textContent).not.toContain(tagA)
  })

  it('a_run_of_hidden_characters_is_one_marker_that_says_how_many', () => {
    const hidden = [...'ignore'].map((c) => String.fromCodePoint(0xe0000 + c.charCodeAt(0))).join('')
    const d = dom(`hi${hidden} there, and \u200B\u200C in code: \`a\u202Eb\``)
    const markers = [...d.querySelectorAll('.md-invisible')].map((m) => m.textContent)
    expect(markers).toEqual(['⟦U+E0069 … 6 hidden⟧', '⟦U+200B U+200C⟧', '⟦U+202E⟧'])
    expect(d.querySelector('.md-invisible')?.getAttribute('title')).toContain('"ignore"')
  })

  it('emoji_joiners_and_flag_tags_are_left_alone', () => {
    const family = '👨\u200D👩\u200D👧'
    const scotland = '🏴\u{E0067}\u{E0062}\u{E0073}\u{E0063}\u{E0074}\u{E007F}'
    const d = dom(`${family} ${scotland}`)
    expect(d.querySelector('.md-invisible')).toBeNull()
    expect(d.textContent).toContain(family)
    expect(d.textContent).toContain(scotland)
  })
})
