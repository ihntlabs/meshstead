import { createPinia, setActivePinia } from 'pinia'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { nextTick } from 'vue'
import { useSession } from '@/features/auth/store'
import { useChat } from '@/features/chat/store'
import { createHub } from '@/shared/realtime/hub'

/** Every hub the store builds is its own stand-in, so a test can tell whose connection was stopped and whose started. */
const hubs = vi.hoisted(() => [] as Array<{ start: () => Promise<void>; join: () => Promise<void>; leave: () => Promise<void>; stop: () => Promise<void> }>)
vi.mock('@/shared/realtime/hub', () => ({
  createHub: vi.fn(() => {
    const hub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
    hubs.push(hub)
    return hub
  }),
}))

const jeff = { personId: 'p1', displayName: 'Jeff', role: 'Admin' as const, circleName: 'Johnsons' }
const amanda = { personId: 'p2', displayName: 'Amanda', role: 'Member' as const, circleName: 'Johnsons' }

describe("the chat hub follows the signed-in person's connection", () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    vi.mocked(createHub).mockClear()
    hubs.length = 0
  })

  it('a_second_person_on_the_same_tab_gets_a_new_hub_and_the_first_persons_is_stopped', async () => {
    const session = useSession()
    session.me = jeff
    useChat()
    expect(createHub).toHaveBeenCalledTimes(1)
    expect(hubs[0].start).toHaveBeenCalledTimes(1)

    session.me = amanda
    await nextTick()

    expect(createHub).toHaveBeenCalledTimes(2)
    expect(hubs[0].stop).toHaveBeenCalledTimes(1) // the connection her predecessor's cookie opened
    expect(hubs[1].start).toHaveBeenCalledTimes(1)
    expect(hubs[1].stop).not.toHaveBeenCalled()
  })

  it('signing_out_stops_the_hub_and_builds_no_new_one', async () => {
    const session = useSession()
    session.me = jeff
    useChat()

    session.me = null
    await nextTick()

    expect(hubs[0].stop).toHaveBeenCalledTimes(1)
    expect(createHub).toHaveBeenCalledTimes(1)
  })
})
