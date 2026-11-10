import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory } from 'vue-router'
import { createAppRouter } from '@/app/router'
import { stubApi } from './helpers'

describe('router guard', () => {
  beforeEach(() => setActivePinia(createPinia()))
  afterEach(() => vi.unstubAllGlobals())

  it('guard_redirects_to_setup_when_needed', async () => {
    stubApi({ 'GET /api/setup/status': { status: 200, body: { needsSetup: true } } })
    const router = createAppRouter(createMemoryHistory())
    await router.push('/')
    expect(router.currentRoute.value.path).toBe('/setup')
  })

  it('guard_redirects_to_signin_when_unauthenticated', async () => {
    stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 401 },
    })
    const router = createAppRouter(createMemoryHistory())
    await router.push('/')
    expect(router.currentRoute.value.path).toBe('/signin')
  })

  it('signed_in_person_reaches_home', async () => {
    stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 200, body: { personId: 'p1', displayName: 'Amanda', role: 'Member', circleName: 'Johnsons' } },
    })
    const router = createAppRouter(createMemoryHistory())
    await router.push('/')
    expect(router.currentRoute.value.path).toBe('/')
  })

  it('invite_link_is_reachable_without_signing_in', async () => {
    stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 401 },
    })
    const router = createAppRouter(createMemoryHistory())
    await router.push('/register?code=abc')
    expect(router.currentRoute.value.path).toBe('/register')
  })

  it('setup_is_closed_once_the_circle_exists', async () => {
    stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 401 },
    })
    const router = createAppRouter(createMemoryHistory())
    await router.push('/setup')
    expect(router.currentRoute.value.path).toBe('/signin')
  })
  it('admin_pages_are_hidden_from_members', async () => {
    stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 200, body: { personId: 'p2', displayName: 'Amanda', role: 'Member', circleName: 'Johnsons' } },
    })
    const router = createAppRouter(createMemoryHistory())
    await router.push('/admin/people')
    expect(router.currentRoute.value.path).toBe('/')
  })

  it('admins_reach_admin_pages', async () => {
    stubApi({
      'GET /api/setup/status': { status: 200, body: { needsSetup: false } },
      'GET /api/me': { status: 200, body: { personId: 'p1', displayName: 'Jeff', role: 'Admin', circleName: 'Johnsons' } },
    })
    const router = createAppRouter(createMemoryHistory())
    await router.push('/admin/people')
    expect(router.currentRoute.value.path).toBe('/admin/people')
  })
})
