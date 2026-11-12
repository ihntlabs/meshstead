import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { useSession } from '@/features/auth/store'
import { queryClient } from '@/shared/query/client'
import { keys } from '@/shared/query/keys'
import { flush, stubApi, stubApiDeferred } from './helpers'

const jeff = { personId: 'p1', displayName: 'Jeff', role: 'Admin' as const, circleName: 'Johnsons' }
const amanda = { personId: 'p2', displayName: 'Amanda', role: 'Member' as const, circleName: 'Johnsons' }

/** What the signed-in person's pages would have cached: their own rules, and (an admin's) everyone's. */
function cacheJeffsAnswers() {
  queryClient.setQueryData(keys.standingApprovals.mine(), { active: [{ id: 'r1' }], takenBack: [] })
  queryClient.setQueryData(keys.standingApprovals.all(), [{ id: 'r1', ownerName: 'Jeff' }])
}
const cached = () => [queryClient.getQueryData(keys.standingApprovals.mine()), queryClient.getQueryData(keys.standingApprovals.all())]

describe('cached server answers follow the signed-in person', () => {
  beforeEach(() => setActivePinia(createPinia()))
  afterEach(() => {
    vi.unstubAllGlobals()
    queryClient.clear()
  })

  it('signing_out_forgets_every_cached_answer_so_the_next_person_never_sees_them', async () => {
    stubApi({ 'POST /api/auth/signout': { status: 204 } })
    const session = useSession()
    session.me = jeff
    cacheJeffsAnswers()

    await session.signOut()

    expect(cached()).toEqual([undefined, undefined])
  })

  it('signing_out_forgets_them_before_the_request_goes_out_so_nothing_refetches_on_the_old_session', async () => {
    const { release } = stubApiDeferred({}, 'POST /api/auth/signout')
    const session = useSession()
    session.me = jeff
    cacheJeffsAnswers()

    const signingOut = session.signOut()
    await flush()

    expect(cached()).toEqual([undefined, undefined]) // the request has not answered yet
    release({ status: 204 })
    await signingOut
  })

  it('another_person_signing_in_on_the_same_tab_starts_with_nothing_cached', async () => {
    const session = useSession()
    session.me = jeff
    cacheJeffsAnswers()

    session.me = amanda // what session.load(true) does after a passkey sign-in, with no sign-out between

    expect(cached()).toEqual([undefined, undefined]) // at once, before any page of hers renders
  })

  it('a_reload_of_the_same_person_keeps_what_is_cached', async () => {
    stubApi({ 'GET /api/me': { status: 200, body: jeff } })
    const session = useSession()
    await session.load(true)
    cacheJeffsAnswers()

    await session.load(true)

    expect(cached()).not.toContain(undefined)
  })

  it('the_first_sign_in_of_a_tab_does_not_break_a_query_that_is_already_cached', async () => {
    // Nothing is cached for a person who has not signed in; going from nobody to somebody just clears the empty cache.
    stubApi({ 'GET /api/me': { status: 200, body: jeff } })
    const session = useSession()

    await session.load(true)

    expect(session.me).toEqual(jeff)
    expect(cached()).toEqual([undefined, undefined])
  })
})
