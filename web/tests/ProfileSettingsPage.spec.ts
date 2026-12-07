import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { toast } from 'vue-sonner'
import { useSession } from '@/features/auth/store'
import ProfileSettingsPage from '@/features/settings/pages/ProfileSettingsPage.vue'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

async function settle() {
  for (let i = 0; i < 4; i++) await flush()
}

describe('ProfileSettingsPage', () => {
  beforeEach(() => {
    vi.spyOn(toast, 'success').mockImplementation(() => '')
    vi.spyOn(toast, 'error').mockImplementation(() => '')
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('loads and saves profile fields and updates session displayName', async () => {
    setActivePinia(createPinia())
    const session = useSession()
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Home' }

    const stub = stubApi({
      'GET /api/me/profile': {
        status: 200,
        body: {
          displayName: 'Jeff',
          timeZone: 'America/New_York',
          location: null,
          units: 'Auto',
          about: null,
        },
      },
      'PUT /api/me/profile': {
        status: 200,
        body: {
          displayName: 'Jeff J.',
          timeZone: 'America/New_York',
          location: 'Oneida, TN 37766',
          units: 'Auto',
          about: 'Keep answers concise.',
        },
      },
    })

    const wrapper = mount(ProfileSettingsPage, {
      global: { plugins: [queryPlugin(testQueryClient())] },
    })
    await settle()

    expect((wrapper.get('#profile-display-name').element as HTMLInputElement).value).toBe('Jeff')

    await wrapper.get('#profile-display-name').setValue('Jeff J.')
    await wrapper.get('#profile-location').setValue('Oneida, TN 37766')
    await wrapper.get('#profile-about').setValue('Keep answers concise.')
    await wrapper.get('form').trigger('submit')
    await settle()

    const puts = stub.fetchMock.mock.calls.filter(([, init]) => init?.method === 'PUT')
    expect(puts).toHaveLength(1)
    expect(JSON.parse(puts[0]![1]!.body as string)).toEqual({
      displayName: 'Jeff J.',
      timeZone: 'America/New_York',
      location: 'Oneida, TN 37766',
      units: 'Auto',
      about: 'Keep answers concise.',
    })
    expect(session.me?.displayName).toBe('Jeff J.')
    expect(toast.success).toHaveBeenCalledWith('Profile saved.')
  })

  it('uses browser time zone when button is clicked and shows 400 validation error inline', async () => {
    setActivePinia(createPinia())
    const session = useSession()
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Member', orgName: 'Home' }

    const resolvedSpy = vi.spyOn(Intl.DateTimeFormat.prototype, 'resolvedOptions').mockReturnValue({
      timeZone: 'America/Chicago',
    } as Intl.ResolvedDateTimeFormatOptions)

    stubApi({
      'GET /api/me/profile': {
        status: 200,
        body: {
          displayName: 'Jeff',
          timeZone: 'America/New_York',
          location: null,
          units: 'Auto',
          about: null,
        },
      },
      'PUT /api/me/profile': {
        status: 400,
        body: { detail: 'Display name is required and must be at most 80 characters.' },
      },
    })

    const wrapper = mount(ProfileSettingsPage, {
      global: { plugins: [queryPlugin(testQueryClient())] },
    })
    await settle()

    await wrapper.get('[data-use-browser-timezone]').trigger('click')
    expect(wrapper.get('#profile-timezone').text()).toContain('America/Chicago')

    await wrapper.get('#profile-display-name').setValue('')
    await wrapper.get('form').trigger('submit')
    await settle()

    expect(wrapper.get('[role="alert"]').text()).toContain('Display name is required and must be at most 80 characters.')
    resolvedSpy.mockRestore()
  })
})
