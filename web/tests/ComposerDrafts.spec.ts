import { mount } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { computed, ref } from 'vue'
import { useSession } from '@/features/auth/store'
import Conversation from '@/features/chat/components/Conversation.vue'
import { clearStoredChatDrafts, useChatDrafts } from '@/features/chat/composables/useChatDrafts'
import { useChat } from '@/features/chat/store'
import { keys } from '@/shared/query/keys'
import { flush, queryPlugin, stubApi, testQueryClient } from './helpers'

vi.mock('vue-sonner', () => ({ toast: { info: vi.fn(), error: vi.fn(), success: vi.fn() } }))
const fakeHub = { start: vi.fn(async () => {}), join: vi.fn(async () => {}), leave: vi.fn(async () => {}), stop: vi.fn(async () => {}) }
vi.mock('@/shared/realtime/hub', () => ({ createHub: vi.fn(() => fakeHub) }))
vi.mock('@/shared/push/pushClient', () => ({
  syncPushOnBoot: vi.fn(async () => {}),
  unsubscribePushOnSignOut: vi.fn(async () => {}),
}))

Object.defineProperty(HTMLElement.prototype, 'scrollTo', { value: () => {}, writable: true, configurable: true })

function seededQueryClient() {
  const qc = testQueryClient()
  qc.setQueryData(keys.voice.status(), { sttEnabled: false, ttsEnabled: false, maxAudioBytes: 25 * 1024 * 1024 })
  qc.setQueryData(keys.chat.previewConfig(), { enabled: false, wildcard: false })
  qc.setQueryData(keys.gifs.status(), { enabled: false })
  return qc
}

describe('useChatDrafts & Composer failed-send preservation', () => {
  beforeEach(() => {
    localStorage.clear()
  })

  afterEach(() => {
    vi.useRealTimers()
    localStorage.clear()
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('isolates drafts per room/thread, persists per personId, and caps at 50 entries', async () => {
    vi.useFakeTimers()
    const personId = ref<string | null>('p1')
    const roomId = ref<string | null>('r1')
    const threadId = ref<string | null>('t1')
    const offRecord = ref(false)

    const { draft, activeDraftKey, setDraft, getDraft } = useChatDrafts({
      personId,
      roomId,
      threadId,
      offRecord,
    })

    expect(activeDraftKey.value).toBe('thread:t1')
    draft.value = 'Draft in t1'

    threadId.value = 't2'
    expect(activeDraftKey.value).toBe('thread:t2')
    expect(draft.value).toBe('')
    draft.value = 'Draft in t2'

    threadId.value = null
    expect(activeDraftKey.value).toBe('room:r1:new')
    expect(draft.value).toBe('')
    draft.value = 'New thread in r1'

    // Delete empty key
    draft.value = ''
    expect(getDraft('room:r1:new')).toBe('')
    vi.advanceTimersByTime(200)
    const storedP1 = JSON.parse(localStorage.getItem('meshstead:chat-drafts:v1:p1')!)
    expect(storedP1).toEqual({ 'thread:t1': 'Draft in t1', 'thread:t2': 'Draft in t2' })

    // Switch person: isolated storage
    personId.value = 'p2'
    threadId.value = 't1'
    expect(draft.value).toBe('')
    draft.value = 'P2 draft'
    vi.advanceTimersByTime(200)
    expect(JSON.parse(localStorage.getItem('meshstead:chat-drafts:v1:p2')!)).toEqual({ 'thread:t1': 'P2 draft' })

    // Cap at 50 entries
    for (let i = 0; i < 55; i++) {
      setDraft(`thread:bulk-${i}`, `val-${i}`)
    }
    expect(getDraft('thread:bulk-54')).toBe('val-54')
    vi.advanceTimersByTime(500)
    await flush()
    const storedP2 = JSON.parse(localStorage.getItem('meshstead:chat-drafts:v1:p2')!)
    expect(Object.keys(storedP2)).toHaveLength(50)
    expect(storedP2['thread:bulk-54']).toBe('val-54')
  })

  it('never persists off-the-record drafts to localStorage and deletes prior persisted entry', () => {
    localStorage.setItem('meshstead:chat-drafts:v1:p1', JSON.stringify({ 'thread:t1': 'persisted earlier' }))
    const personId = ref<string | null>('p1')
    const roomId = ref<string | null>('r1')
    const threadId = ref<string | null>('t1')
    const offRecord = ref(false)

    const { draft } = useChatDrafts({ personId, roomId, threadId, offRecord })
    expect(draft.value).toBe('persisted earlier')

    // Toggling offRecord removes the persisted entry from localStorage while keeping memory draft
    offRecord.value = true
    expect(draft.value).toBe('persisted earlier')
    expect(localStorage.getItem('meshstead:chat-drafts:v1:p1')).toBeNull()

    draft.value = 'Secret off-record text'
    expect(draft.value).toBe('Secret off-record text')
    expect(localStorage.getItem('meshstead:chat-drafts:v1:p1')).toBeNull()
  })

  it('clears stored chat drafts on sign-out and person switch', async () => {
    stubApi({
      'POST /api/auth/signout': { status: 204 },
    })
    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession()
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Org' }
    localStorage.setItem('meshstead:chat-drafts:v1:p1', JSON.stringify({ 'thread:t1': 'hello' }))

    await session.signOut()
    expect(localStorage.getItem('meshstead:chat-drafts:v1:p1')).toBeNull()

    // Session expiry (personId -> null) preserves stored drafts for that person
    session.me = { personId: 'p2', displayName: 'Ada', role: 'Member', orgName: 'Org' }
    localStorage.setItem('meshstead:chat-drafts:v1:p2', JSON.stringify({ 'thread:t2': 'ada draft' }))
    session.me = null
    expect(localStorage.getItem('meshstead:chat-drafts:v1:p2')).toBe(JSON.stringify({ 'thread:t2': 'ada draft' }))

    // Person switch without signOut (p2 -> p3) clears p2's drafts
    session.me = { personId: 'p2', displayName: 'Ada', role: 'Member', orgName: 'Org' }
    session.me = { personId: 'p3', displayName: 'Bob', role: 'Member', orgName: 'Org' }
    expect(localStorage.getItem('meshstead:chat-drafts:v1:p2')).toBeNull()

    clearStoredChatDrafts()
  })

  it('restores text into originKey and attachments on failed send on same thread, and revokes on success or thread change', async () => {
    stubApi({
      'POST /api/threads/t1/attachments': {
        status: 200,
        body: { attachmentId: 'att-1', fileName: 'photo.png', mediaType: 'image/png', kind: 'Image', size: 12 },
      },
    })
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:preview-1')
    const revokeObjectURL = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})

    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession()
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Org' }
    const chat = useChat()
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'

    const wrapper = mount(Conversation, {
      global: { plugins: [pinia, queryPlugin(seededQueryClient())] },
      attachTo: document.body,
    })

    const file = new File(['hello-bytes!'], 'photo.png', { type: 'image/png' })
    const fileInput = wrapper.get('input[type="file"]').element as HTMLInputElement
    Object.defineProperty(fileInput, 'files', { value: [file], configurable: true })
    await wrapper.get('input[type="file"]').trigger('change')
    await flush()

    expect(wrapper.findAll('[data-composer-attachment]')).toHaveLength(1)

    const textarea = wrapper.get('textarea')
    await textarea.setValue('Hello world')
    await wrapper.get('form').trigger('submit')
    await flush()

    expect(wrapper.emitted('send')).toHaveLength(1)
    expect((textarea.element as HTMLTextAreaElement).value).toBe('')
    expect(wrapper.findAll('[data-composer-attachment]')).toHaveLength(0)
    expect(revokeObjectURL).not.toHaveBeenCalled()

    // Failed send on same thread restores both text and attachment
    const vm = wrapper.vm as unknown as { settleSend: (ok: boolean) => void }
    vm.settleSend(false)
    await flush()

    expect((textarea.element as HTMLTextAreaElement).value).toBe('Hello world')
    expect(wrapper.findAll('[data-composer-attachment]')).toHaveLength(1)
    expect(revokeObjectURL).not.toHaveBeenCalled()

    // Re-send and switch thread before failure settles: text restores to originKey (t1), attachment revoked
    await wrapper.get('form').trigger('submit')
    await flush()
    chat.currentThreadId = 't2'
    await flush()

    vm.settleSend(false)
    await flush()

    expect((textarea.element as HTMLTextAreaElement).value).toBe('')
    expect(wrapper.findAll('[data-composer-attachment]')).toHaveLength(0)
    expect(revokeObjectURL).toHaveBeenCalledWith('blob:preview-1')

    chat.currentThreadId = 't1'
    await flush()
    expect((textarea.element as HTMLTextAreaElement).value).toBe('Hello world')

    // Successful send revokes previewUrl and keeps draft empty
    revokeObjectURL.mockClear()
    const file2 = new File(['hello-bytes!'], 'photo2.png', { type: 'image/png' })
    const fileInput2 = wrapper.get('input[type="file"]').element as HTMLInputElement
    Object.defineProperty(fileInput2, 'files', { value: [file2], configurable: true })
    await wrapper.get('input[type="file"]').trigger('change')
    await flush()

    await wrapper.get('form').trigger('submit')
    await flush()
    vm.settleSend(true)
    await flush()

    expect(revokeObjectURL).toHaveBeenCalledWith('blob:preview-1')
    expect((textarea.element as HTMLTextAreaElement).value).toBe('')
    expect(computed(() => localStorage.getItem('meshstead:chat-drafts:v1:p1')).value).toBeNull()
  })

  it('matches settleSend to exact send when /steer overlaps a failed normal message', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession()
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Org' }
    const chat = useChat()
    chat.currentRoomId = 'r1'
    chat.currentThreadId = 't1'

    const wrapper = mount(Conversation, {
      global: { plugins: [pinia, queryPlugin(seededQueryClient())] },
      attachTo: document.body,
    })

    const textarea = wrapper.get('textarea')
    await textarea.setValue('Important message')
    await wrapper.get('form').trigger('submit')
    await flush()

    await textarea.setValue('/steer be brief')
    await wrapper.get('form').trigger('submit')
    await flush()

    const vm = wrapper.vm as unknown as {
      settleSend: (ok: boolean, text?: string, attachments?: unknown[]) => void
    }
    // /steer succeeds first, then Important message fails
    vm.settleSend(true, '/steer be brief')
    vm.settleSend(false, 'Important message')
    await flush()

    expect((textarea.element as HTMLTextAreaElement).value).toBe('Important message')
  })

  it('restores first new-thread message and attachments into newly created thread when send fails', async () => {
    vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:new-thread-preview')
    const revokeObjectURL = vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => {})

    const pinia = createPinia()
    setActivePinia(pinia)
    const session = useSession()
    session.me = { personId: 'p1', displayName: 'Jeff', role: 'Admin', orgName: 'Org' }
    const chat = useChat()
    chat.currentRoomId = 'r1'
    chat.currentThreadId = null

    const wrapper = mount(Conversation, {
      global: { plugins: [pinia, queryPlugin(seededQueryClient())] },
      attachTo: document.body,
    })

    const file = new File(['hello-bytes!'], 'draft.png', { type: 'image/png' })
    const fileInput = wrapper.get('input[type="file"]').element as HTMLInputElement
    Object.defineProperty(fileInput, 'files', { value: [file], configurable: true })
    await wrapper.get('input[type="file"]').trigger('change')
    await flush()

    const textarea = wrapper.get('textarea')
    await textarea.setValue('First message in new thread')
    await wrapper.get('form').trigger('submit')
    await flush()

    // chat.send creates thread t-new and switches currentThreadId before failing
    chat.currentThreadId = 't-new'
    await flush()

    const vm = wrapper.vm as unknown as {
      settleSend: (ok: boolean, text?: string, attachments?: unknown[]) => void
    }
    const emitted = wrapper.emitted('send')!
    const sentAttachments = emitted[0]?.[1] as unknown[]
    vm.settleSend(false, 'First message in new thread', sentAttachments)
    await flush()

    expect((textarea.element as HTMLTextAreaElement).value).toBe('First message in new thread')
    expect(wrapper.findAll('[data-composer-attachment]')).toHaveLength(1)
    expect(revokeObjectURL).not.toHaveBeenCalled()
  })
})
