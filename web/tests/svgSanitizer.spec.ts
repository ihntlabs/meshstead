import { describe, expect, it } from 'vitest'
import { sanitizeSvg } from '@/features/chat/svgSanitizer'

describe('svgSanitizer', () => {
  it('accepts valid SVG charts and preserves safe elements and internal fragment refs', () => {
    const chart = `<?xml version="1.0" encoding="UTF-8"?>
<svg xmlns="http://www.w3.org/2000/svg" width="900" height="400" viewBox="0 0 900 400">
  <defs><linearGradient id="grad"><stop offset="0%" stop-color="#fff"/></linearGradient></defs>
  <rect width="100%" height="100%" fill="url(#grad)"/>
  <line x1="70" y1="344.2" x2="870" y2="344.2" stroke="#ddd"/>
  <text x="40" y="32" font-family="Arial" font-size="20">LaFollette, TN</text>
  <use href="#grad"/>
</svg>`
    const out = sanitizeSvg(chart)
    expect(out).not.toBeNull()
    expect(out).toContain('LaFollette, TN')
    expect(out).toContain('url(#grad)')
    expect(out).toContain('href="#grad"')
    expect(out).toContain('xmlns="http://www.w3.org/2000/svg"')
  })

  it('adds xmlns when omitted', () => {
    const out = sanitizeSvg('<svg viewBox="0 0 10 10"><circle cx="5" cy="5" r="4"/></svg>')
    expect(out).not.toBeNull()
    expect(out).toContain('xmlns="http://www.w3.org/2000/svg"')
  })

  it('returns null for non-SVG text, HTML, generic XML, or malformed SVG', () => {
    expect(sanitizeSvg('plain text')).toBeNull()
    expect(sanitizeSvg('<html><body>hi</body></html>')).toBeNull()
    expect(sanitizeSvg('<?xml version="1.0"?><note><body>hello</body></note>')).toBeNull()
    expect(sanitizeSvg('<svg><rect></svg>')).toBeNull()
    expect(sanitizeSvg('')).toBeNull()
  })

  it('strips active content, event handlers, external refs, and unsafe CSS urls', () => {
    const dirty = `<svg xmlns="http://www.w3.org/2000/svg" onload="alert(1)">
      <script>alert(1)</script>
      <foreignObject><div>html</div></foreignObject>
      <iframe src="https://evil.test"></iframe>
      <style>@import url("https://evil.test/a.css"); .a { fill: url(https://evil.test/x); } .b { fill: #333; }</style>
      <rect width="10" height="10" onclick="alert(2)" style="background:url(https://evil.test/bg)" />
      <a href="javascript:alert(3)"><text x="1" y="5">bad</text></a>
      <a href="https://evil.test"><text x="1" y="9">ext</text></a>
    </svg>`
    const out = sanitizeSvg(dirty)
    expect(out).not.toBeNull()
    expect(out).not.toContain('<script')
    expect(out).not.toContain('foreignObject')
    expect(out).not.toContain('<iframe')
    expect(out).not.toContain('onload')
    expect(out).not.toContain('onclick')
    expect(out).not.toContain('javascript:')
    expect(out).not.toContain('https://evil.test')
    expect(out).not.toContain('@import')
    expect(out).toContain('fill: #333')
  })

  it('normalizes HTML named entities and bare ampersands in LLM-generated SVGs', () => {
    const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="900" height="400" viewBox="0 0 900 400">
      <rect width="100%" height="100%" fill="white"/>
      <text x="40" y="32">LaFollette &amp; Oneida &middot; 47&deg;F &mdash; Rain & Snow</text>
    </svg>`
    const out = sanitizeSvg(svg)
    expect(out).not.toBeNull()
    expect(out).toContain('LaFollette &amp; Oneida')
    expect(out).toContain('47°F')
    expect(out).toContain('Rain &amp; Snow')
  })
})
