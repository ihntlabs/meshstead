import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, describe, expect, it, vi } from 'vitest'
import SystemEmailTab from '@/features/admin/components/SystemEmailTab.vue'
import { keys } from '@/shared/query/keys'
import { chooseOption, flush, queryPlugin, stubApi, testQueryClient } from './helpers'

const initialSetting = {
  enabled: true,
  host: 'smtp.example.com',
  port: 587,
  useImplicitTls: false,
  requireStartTls: true,
  username: 'mailer@example.com',
  passwordSet: true,
  fromAddress: 'noreply@example.com',
  fromName: 'Meshstead',
  updatedAt: '2026-12-10T00:00:00Z',
}

async function mountTab(routes: Record<string, { status: number; body?: unknown }> = {}) {
  const client = testQueryClient()
  const stub = stubApi({
    'GET /api/admin/system-email': { status: 200, body: initialSetting },
    'PUT /api/admin/system-email': { status: 200, body: initialSetting },
    'POST /api/admin/system-email/test': { status: 200, body: { ok: true } },
    ...routes,
  })
  const pinia = createPinia()
  setActivePinia(pinia)
  const wrapper = mount(SystemEmailTab, {
    global: { plugins: [pinia, queryPlugin(client)] },
    attachTo: document.body,
  })
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, client, ...stub }
}

describe('SystemEmailTab', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('loads_existing_settings_and_shows_saved_password_hint', async () => {
    const { wrapper } = await mountTab()

    expect((wrapper.get('input#system-email-host').element as HTMLInputElement).value).toBe('smtp.example.com')
    expect((wrapper.get('input#system-email-port').element as HTMLInputElement).value).toBe('587')
    expect((wrapper.get('input#system-email-username').element as HTMLInputElement).value).toBe('mailer@example.com')
    expect((wrapper.get('input#system-email-from-address').element as HTMLInputElement).value).toBe('noreply@example.com')
    expect((wrapper.get('input#system-email-from-name').element as HTMLInputElement).value).toBe('Meshstead')
    expect(wrapper.text()).toContain('Leave blank to keep saved password.')
  })

  it('saves_settings_with_security_mode_and_invalidates_admin_org_queries', async () => {
    const { wrapper, fetchMock, client } = await mountTab()
    const invalidateSpy = vi.spyOn(client, 'invalidateQueries')

    await wrapper.get('input#system-email-host').setValue('mail.internal')
    await wrapper.get('input#system-email-port').setValue('465')
    await chooseOption(wrapper.get('#system-email-security').element, 'Implicit TLS')
    await wrapper.get('form').trigger('submit')
    for (let i = 0; i < 4; i++) await flush()

    const put = fetchMock.mock.calls.find(([, init]) => init?.method === 'PUT')
    expect(put).toBeDefined()
    expect(JSON.parse(put![1]!.body as string)).toEqual({
      enabled: true,
      host: 'mail.internal',
      port: 465,
      useImplicitTls: true,
      requireStartTls: false,
      username: 'mailer@example.com',
      password: null,
      fromAddress: 'noreply@example.com',
      fromName: 'Meshstead',
    })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.adminOrg.root() })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.profile.email() })
    expect(invalidateSpy).toHaveBeenCalledWith({ queryKey: keys.profile.emailDigest() })
  })

  it('sends_test_email_and_displays_success_and_error_feedback', async () => {
    const { wrapper, fetchMock } = await mountTab()

    await wrapper.get('input#system-email-test-to').setValue('admin@example.com')
    const sendBtn = wrapper.findAll('button').find((b) => b.text().trim() === 'Send test email')!
    await sendBtn.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    const post = fetchMock.mock.calls.find(([url, init]) => String(url).includes('/test') && init?.method === 'POST')
    expect(JSON.parse(post![1]!.body as string)).toEqual({ toEmail: 'admin@example.com' })
    expect(wrapper.get('[data-test-result]').text()).toContain('Test email sent successfully.')

    wrapper.unmount()

    const failed = await mountTab({
      'POST /api/admin/system-email/test': { status: 200, body: { ok: false, error: 'SMTP connection refused' } },
    })
    const failBtn = failed.wrapper.findAll('button').find((b) => b.text().trim() === 'Send test email')!
    await failBtn.trigger('click')
    for (let i = 0; i < 4; i++) await flush()

    expect(failed.wrapper.get('[data-test-result]').text()).toContain('SMTP connection refused')
  })
})
