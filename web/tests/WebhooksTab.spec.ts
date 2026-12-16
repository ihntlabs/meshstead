import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { mount } from '@vue/test-utils'
import { afterEach, describe, expect, it, vi } from 'vitest'
import WebhooksTab from '@/features/admin/pages/WebhooksTab.vue'
import type { AdminWebhookView } from '@/features/admin/webhooksApi'

const mounted: Array<ReturnType<typeof mount>> = []
const flush = () => new Promise<void>((resolve) => setTimeout(resolve, 0))

afterEach(() => {
  while (mounted.length) mounted.pop()!.unmount()
  document.body.innerHTML = ''
  vi.restoreAllMocks()
})

function webhook(overrides: Partial<AdminWebhookView> = {}): AdminWebhookView {
  return {
    id: 'wh-1',
    slug: 'abc123slug',
    endpointUrl: 'https://example.test/api/webhooks/abc123slug',
    name: 'GitHub CI',
    description: 'Build alerts',
    provider: 'GitHub',
    enabled: true,
    allowMemberBinding: true,
    allowedEvents: ['push'],
    maxTimestampSkewSeconds: 300,
    hasPreviousSecretOverlap: false,
    previousSecretExpiresAt: null,
    receivedCount: 4,
    duplicateCount: 1,
    skippedBusyCount: 0,
    lastReceivedAt: null,
    lastEventType: null,
    createdAt: '2026-12-10T00:00:00Z',
    updatedAt: '2026-12-10T00:00:00Z',
    ...overrides,
  }
}

function mountTab(webhooks: AdminWebhookView[]) {
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
    const method = init?.method ?? 'GET'
    const path = new URL(url, 'http://localhost').pathname
    if (method === 'GET' && path === '/api/admin/webhooks') {
      return new Response(JSON.stringify(webhooks), { status: 200, headers: { 'content-type': 'application/json' } })
    }
    if (method === 'POST' && path === '/api/admin/webhooks') {
      const created = webhook({ id: 'wh-2', name: 'Linear Sync', provider: 'Linear' })
      webhooks = [...webhooks, created]
      return new Response(JSON.stringify({ webhook: created, signingSecret: 'whsec_test_secret_once' }), {
        status: 200,
        headers: { 'content-type': 'application/json' },
      })
    }
    if (method === 'POST' && path === '/api/admin/webhooks/wh-1/rotate-secret') {
      return new Response(
        JSON.stringify({ webhook: webhook({ hasPreviousSecretOverlap: true }), signingSecret: 'whsec_rotated', previousSecretExpiresAt: '2026-12-12T00:00:00Z' }),
        { status: 200, headers: { 'content-type': 'application/json' } },
      )
    }
    return new Response(null, { status: 204 })
  })
  vi.stubGlobal('fetch', fetchMock)
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  const wrapper = mount(WebhooksTab, {
    global: { plugins: [[VueQueryPlugin, { queryClient }]] },
  })
  mounted.push(wrapper)
  return { wrapper, fetchMock }
}

describe('WebhooksTab', () => {
  it('renders webhooks, creates one with one-time secret banner, and rotates secret', async () => {
    const { wrapper } = mountTab([webhook()])
    for (let i = 0; i < 4; i++) await flush()

    expect(wrapper.text()).toContain('GitHub CI')
    expect(wrapper.text()).toContain('https://example.test/api/webhooks/abc123slug')

    await wrapper.get('[data-webhook-create]').trigger('click')
    await flush()
    const nameInput = document.body.querySelector('[data-webhook-name]') as HTMLInputElement
    nameInput.value = 'Linear Sync'
    nameInput.dispatchEvent(new Event('input', { bubbles: true }))
    await flush()
    const createBtn = Array.from(document.body.querySelectorAll('button')).find((b) => b.textContent?.trim() === 'Create webhook') as HTMLButtonElement
    createBtn.click()
    for (let i = 0; i < 6; i++) await flush()

    expect(wrapper.get('[data-revealed-secret]').text()).toBe('whsec_test_secret_once')

    await wrapper.get('button[aria-label="Rotate secret GitHub CI"]').trigger('click')
    await flush()
    const rotateConfirm = Array.from(document.body.querySelectorAll('button')).find((b) => b.textContent?.trim() === 'Rotate secret') as HTMLButtonElement
    rotateConfirm.click()
    for (let i = 0; i < 6; i++) await flush()
    expect(wrapper.get('[data-revealed-secret]').text()).toBe('whsec_rotated')
  })
})
