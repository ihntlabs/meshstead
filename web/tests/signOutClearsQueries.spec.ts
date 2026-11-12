import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useSession } from '@/features/auth/store'
import { queryClient } from '@/shared/query/client'
import { keys } from '@/shared/query/keys'
import { stubApi } from './helpers'

describe('signing out', () => {
  beforeEach(() => setActivePinia(createPinia()))
  afterEach(() => {
    vi.unstubAllGlobals()
    queryClient.clear()
  })

  it('signing_out_forgets_every_cached_answer_so_the_next_person_never_sees_them', async () => {
    stubApi({ 'POST /api/auth/signout': { status: 204 } })
    queryClient.setQueryData(keys.standingApprovals.mine(), { active: [{ id: 'r1' }], takenBack: [] })
    queryClient.setQueryData(keys.standingApprovals.all(), [{ id: 'r1', ownerName: 'Jules' }])

    await useSession().signOut()

    expect(queryClient.getQueryData(keys.standingApprovals.mine())).toBeUndefined()
    expect(queryClient.getQueryData(keys.standingApprovals.all())).toBeUndefined()
  })
})
