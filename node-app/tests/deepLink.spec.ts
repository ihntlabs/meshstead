import { describe, expect, it } from 'vitest'
import { parsePairDeepLink } from '@/lib/deepLink'

describe('parsePairDeepLink', () => {
  it('parses a valid meshstead://pair link with server, code, and optional name', () => {
    const parsed = parsePairDeepLink(
      'meshstead://pair?server=https%3A%2F%2Fmeshstead.example.org&code=ABC123&name=Work+Laptop',
    )
    expect(parsed).toEqual({
      serverUrl: 'https://meshstead.example.org',
      code: 'ABC123',
      deviceName: 'Work Laptop',
    })
  })

  it('parses a valid link without device name', () => {
    const parsed = parsePairDeepLink('meshstead://pair?server=http%3A%2F%2Flocalhost%3A5000&code=XYZ999')
    expect(parsed).toEqual({
      serverUrl: 'http://localhost:5000',
      code: 'XYZ999',
      deviceName: '',
    })
  })

  it('rejects non-meshstead schemes or wrong hosts', () => {
    expect(parsePairDeepLink('https://meshstead.example.org/pair?server=https://a.com&code=123')).toBeNull()
    expect(parsePairDeepLink('meshstead://other?server=https://a.com&code=123')).toBeNull()
  })

  it('rejects missing code or non-http(s) server URLs', () => {
    expect(parsePairDeepLink('meshstead://pair?server=https://a.com')).toBeNull()
    expect(parsePairDeepLink('meshstead://pair?server=javascript:alert(1)&code=123')).toBeNull()
    expect(parsePairDeepLink('not a url')).toBeNull()
  })
})
