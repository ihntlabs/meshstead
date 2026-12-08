import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { useSession } from '@/features/auth/store'
import RoomList from '@/features/chat/components/RoomList.vue'
import { useChat } from '@/features/chat/store'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'

vi.mock('vue-sonner', () => ({
  toast: { success: vi.fn(), error: vi.fn(), info: vi.fn() },
}))

vi.mock('@/shared/realtime/hub', () => ({
  createHub: () => ({
    start: vi.fn().mockResolvedValue(undefined),
    join: vi.fn().mockResolvedValue(undefined),
    leave: vi.fn().mockResolvedValue(undefined),
    stop: vi.fn().mockResolvedValue(undefined),
  }),
}))

describe('People presence', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
  })

  it('SpeakerAvatar renders online/away dot only for people and omits for offline or agents', () => {
    const online = mount(SpeakerAvatar, { props: { name: 'Jeff', presence: 'online' } })
    expect(online.find('.presence-dot[data-presence="online"]').exists()).toBe(true)

    const away = mount(SpeakerAvatar, { props: { name: 'Jeff', presence: 'away' } })
    expect(away.find('.presence-dot[data-presence="away"]').exists()).toBe(true)

    const offline = mount(SpeakerAvatar, { props: { name: 'Jeff', presence: 'offline' } })
    expect(offline.find('.presence-dot').exists()).toBe(false)

    const agent = mount(SpeakerAvatar, { props: { name: 'Bot', agent: true, presence: 'online' } })
    expect(agent.find('.presence-dot').exists()).toBe(false)
  })

  it('useChat store tracks presenceSnapshot, presenceChanged, and clears on reset', () => {
    const chat = useChat()
    expect(chat.presenceOf('p2')).toBe('offline')

    chat.onPresenceSnapshot({
      people: [
        { personId: 'p2', status: 'online' },
        { personId: 'p3', status: 'away' },
      ],
    })
    expect(chat.presenceOf('p2')).toBe('online')
    expect(chat.presenceOf('p3')).toBe('away')

    chat.onPresenceChanged({ personId: 'p2', status: 'away' })
    expect(chat.presenceOf('p2')).toBe('away')

    chat.onPresenceChanged({ personId: 'p2', status: 'offline' })
    expect(chat.presenceOf('p2')).toBe('offline')

    chat.reset()
    expect(chat.presenceOf('p3')).toBe('offline')
  })

  it('RoomList displays presence indicator for direct message peers', () => {
    const session = useSession()
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgId: 'org-1', orgName: 'Org' } as never

    const chat = useChat()
    chat.people = [
      { id: 'p1', displayName: 'Jeff', role: 'Admin' },
      { id: 'p2', displayName: 'Amanda', role: 'Member' },
    ]
    chat.rooms = [
      { id: 'dm-1', kind: 'Direct', name: 'Amanda', agents: [], people: ['p1', 'p2'], owner: null, canManage: false, archivedAt: null, archivedBy: null },
    ]
    chat.onPresenceSnapshot({ people: [{ personId: 'p2', status: 'online' }] })

    const wrapper = mount(RoomList)
    expect(wrapper.find('.presence-dot[data-presence="online"]').exists()).toBe(true)
    expect(wrapper.text()).toContain('Online')
  })
})
