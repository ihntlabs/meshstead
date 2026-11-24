import { mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'
import type { Room } from '@/features/chat/types'
import type { NetworkActivity, NetworkActivityBlock, NetworkActivityGitUse, NetworkActivityRow } from '@/features/settings/networkActivityApi'
import NetworkActivityPage from '@/features/settings/pages/NetworkActivityPage.vue'
import { flush, queryPlugin, type Route, stubApi, testQueryClient } from './helpers'

// The suite runs with TZ=UTC, so these are the viewer's own days and clocks.
const NOW = new Date('2030-11-27T12:00:00Z')

const row = (over: Partial<NetworkActivityRow> = {}): NetworkActivityRow => ({
  host: 'pypi.org',
  port: 443,
  count: 2,
  up: 9_000,
  down: 3_100_000,
  refused: null,
  cut: null,
  ...over,
})

const gitUse = (over: Partial<NetworkActivityGitUse> = {}): NetworkActivityGitUse => ({
  kind: 'github',
  account: 'jeffcj',
  repository: 'octocat/hello',
  operation: 'push',
  requests: 2,
  ...over,
})

const block = (over: Partial<NetworkActivityBlock> = {}): NetworkActivityBlock => ({
  id: 'b1',
  closedAt: '2030-11-27T14:02:00Z',
  agent: 'helper',
  private: true,
  roomId: 'r1',
  threadId: 't1',
  refused: 0,
  rows: [row()],
  more: 0,
  moreUp: 0,
  moreDown: 0,
  gitUses: [],
  moreGitUses: 0,
  ...over,
})

const designRoom: Room = {
  id: 'r1',
  kind: 'Shared',
  name: 'Design',
  agents: ['helper'],
  people: ['p1'],
  owner: null,
  canManage: false,
  archivedAt: null,
  archivedBy: null,
}

const mounted: VueWrapper[] = []

async function mountPage(data: NetworkActivity, extra: Record<string, Route> = {}) {
  const stub = stubApi({
    'GET /api/network-activity': { status: 200, body: data },
    // The page sits inside the app shell, which loads the room directory the page names rooms from.
    'GET /api/rooms': { status: 200, body: [designRoom] },
    'GET /api/people': { status: 200, body: [] },
    'GET /api/agents': { status: 200, body: [{ id: 'helper', displayName: 'Helper', provider: 'echo', tools: [] }] },
    ...extra,
  } satisfies Record<string, Route>)
  const pinia = createPinia()
  setActivePinia(pinia)
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
  await router.push('/settings/network')
  const wrapper = mount(NetworkActivityPage, { global: { plugins: [pinia, router, queryPlugin(testQueryClient())] }, attachTo: document.body })
  mounted.push(wrapper)
  for (let i = 0; i < 4; i++) await flush()
  return { wrapper, router, ...stub }
}

/** A line's own words, with the markup's newlines folded away. */
const norm = (s: string) => s.replace(/\s+/g, ' ').trim()
const blocksOf = (wrapper: VueWrapper) => wrapper.findAll('[data-block]')
const rowsOf = (wrapper: VueWrapper) => wrapper.findAll('[data-row]')

describe('NetworkActivityPage', () => {
  beforeEach(() => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(NOW)
  })
  afterEach(() => {
    while (mounted.length) mounted.pop()!.unmount()
    document.body.innerHTML = ''
    vi.useRealTimers()
    vi.unstubAllGlobals()
  })

  it('a_private_block_shows_when_the_command_ran_its_agent_and_what_it_connected_to', async () => {
    const { wrapper } = await mountPage({ blocks: [block()], capped: false })

    const head = norm(blocksOf(wrapper)[0]!.text())
    expect(head).toContain('Today 14:02')
    expect(head).toContain('Helper')
    expect(head).toContain('Private')

    expect(norm(rowsOf(wrapper)[0]!.text())).toBe('pypi.org:443 · 2 connections · sent 9 KB · received 3.1 MB')
  })

  it('the_time_says_yesterday_or_the_date_as_it_gets_older', async () => {
    const { wrapper } = await mountPage({
      blocks: [block({ id: 'y', closedAt: '2030-11-26T14:02:00Z' }), block({ id: 'd', closedAt: '2030-11-12T14:02:00Z' })],
      capped: false,
    })

    expect(norm(blocksOf(wrapper)[0]!.text())).toContain('Yesterday 14:02')
    expect(norm(blocksOf(wrapper)[1]!.text())).toContain('Nov 12 14:02')
  })

  it('a_shared_block_names_its_room_and_says_a_room_when_it_does_not_know_it', async () => {
    const { wrapper } = await mountPage({
      blocks: [block({ id: 'known', private: false, roomId: 'r1' }), block({ id: 'unknown', private: false, roomId: 'gone' })],
      capped: false,
    })

    expect(norm(blocksOf(wrapper)[0]!.text())).toContain('· Design ·')
    expect(norm(blocksOf(wrapper)[0]!.text())).not.toContain('Private')
    // An id would mean nothing to a person, so an unknown room is simply "A room".
    expect(norm(blocksOf(wrapper)[1]!.text())).toContain('· A room ·')
    expect(norm(blocksOf(wrapper)[1]!.text())).not.toContain('gone')
  })

  it('a_refused_row_shows_the_servers_sentence_and_no_sizes', async () => {
    const { wrapper } = await mountPage({
      blocks: [block({ rows: [row({ host: '192.168.1.20', count: 7, refused: 'not on the list of addresses this room may reach.' })] })],
      capped: false,
    })

    const line = norm(rowsOf(wrapper)[0]!.text())
    expect(line).toBe('192.168.1.20:443 · refused: not on the list of addresses this room may reach.')
    expect(line).not.toContain('sent')
    expect(line).not.toContain('received')
    expect(line).not.toContain('7 connections')
  })

  it('a_connection_cut_while_it_was_relayed_shows_the_note_after_its_row', async () => {
    const { wrapper } = await mountPage({
      blocks: [block({ rows: [row({ cut: 'cut after 30 seconds because the command ran out of time.' })] })],
      capped: false,
    })

    expect(norm(rowsOf(wrapper)[0]!.text())).toBe(
      'pypi.org:443 · 2 connections · sent 9 KB · received 3.1 MB · cut after 30 seconds because the command ran out of time.',
    )
  })

  it('one_connection_is_said_as_one', async () => {
    const { wrapper } = await mountPage({ blocks: [block({ rows: [row({ count: 1 })] })], capped: false })

    expect(norm(rowsOf(wrapper)[0]!.text())).toContain('1 connection ·')
  })

  it('a_host_that_carried_a_key_is_written_exactly_as_the_server_sent_it', async () => {
    const { wrapper } = await mountPage({
      blocks: [block({ rows: [row({ host: '(a name carrying a key)', port: 80, count: 1 })] })],
      capped: false,
    })

    expect(norm(rowsOf(wrapper)[0]!.text())).toBe('(a name carrying a key):80 · 1 connection · sent 9 KB · received 3.1 MB')
    // Nothing was made of it: no link, and no other host text.
    expect(rowsOf(wrapper)[0]!.find('a').exists()).toBe(false)
  })

  it('a_host_or_sentence_with_markup_in_it_is_shown_as_text_and_never_as_elements', async () => {
    const { wrapper } = await mountPage({
      blocks: [
        block({
          rows: [
            row({ host: '<b>evil</b>.example', count: 1 }),
            row({ host: 'plain.example', refused: 'not allowed <img src=x onerror=alert(1)>.' }),
          ],
        }),
      ],
      capped: false,
    })

    expect(norm(rowsOf(wrapper)[0]!.text())).toBe('<b>evil</b>.example:443 · 1 connection · sent 9 KB · received 3.1 MB')
    expect(norm(rowsOf(wrapper)[1]!.text())).toBe('plain.example:443 · refused: not allowed <img src=x onerror=alert(1)>.')
    // The text is only text: no element was made from either string.
    expect(wrapper.find('[data-block] b').exists()).toBe(false)
    expect(wrapper.find('[data-block] img').exists()).toBe(false)
  })

  it('the_rows_left_out_are_counted_with_their_bytes', async () => {
    const { wrapper } = await mountPage({
      blocks: [block({ more: 12, moreUp: 48_000_000, moreDown: 2_000 }), block({ id: 'b2', rows: [], more: 1, moreUp: 1_000, moreDown: 0 })],
      capped: false,
    })

    const more = wrapper.findAll('[data-more]')
    expect(norm(more[0]!.text())).toBe('and 12 more hosts · sent 48 MB · received 2 KB')
    expect(norm(more[1]!.text())).toBe('and 1 more host · sent 1 KB · received 0 B')
  })

  it('a_block_with_refusals_says_how_many', async () => {
    const { wrapper } = await mountPage({
      blocks: [block({ refused: 1, rows: [row({ host: '10.0.0.1', refused: 'not allowed.' })] }), block({ id: 'b2', refused: 0 })],
      capped: false,
    })

    expect(norm(blocksOf(wrapper)[0]!.get('[data-refused]').text())).toBe('1 refused')
    expect(blocksOf(wrapper)[1]!.find('[data-refused]').exists()).toBe(false)
  })

  it('opens_the_chat_the_command_ran_in', async () => {
    const { wrapper } = await mountPage({ blocks: [block({ roomId: 'r9', threadId: 't7' })], capped: false })

    const link = blocksOf(wrapper)[0]!.get('a')
    expect(link.text()).toBe('Open chat')
    expect(link.attributes('href')).toBe('/rooms/r9/threads/t7')
  })

  it('says_it_is_showing_the_newest_200_only_when_the_answer_is_capped', async () => {
    const capped = await mountPage({ blocks: [block()], capped: true })
    expect(norm(capped.wrapper.get('[data-capped]').text())).toBe('Showing the newest 200.')
    mounted.pop()!.unmount()

    const uncapped = await mountPage({ blocks: [block()], capped: false })
    expect(uncapped.wrapper.find('[data-capped]').exists()).toBe(false)
  })

  it('says_there_is_no_activity_and_shows_no_block', async () => {
    const { wrapper } = await mountPage({ blocks: [], capped: false })

    expect(norm(wrapper.get('[data-empty]').text())).toContain('No network activity in the last 30 days.')
    expect(blocksOf(wrapper)).toHaveLength(0)
  })

  it('a_failed_first_load_shows_why_and_no_empty_state', async () => {
    const { wrapper } = await mountPage({ blocks: [], capped: false }, { 'GET /api/network-activity': { status: 500, body: { title: 'Server Error' } } })

    expect(wrapper.get('[data-error]').text()).toBe('Server Error')
    expect(wrapper.find('[data-empty]').exists()).toBe(false)
    expect(wrapper.find('[data-block]').exists()).toBe(false)
  })

  it('a_git_use_line_names_the_kind_account_operation_and_repository_with_the_request_count', async () => {
    const { wrapper } = await mountPage({
      blocks: [block({ gitUses: [gitUse(), gitUse({ operation: 'fetch', requests: 1 })] })],
      capped: false,
    })

    const lines = wrapper.findAll('[data-git-use]')
    expect(norm(lines[0]!.text())).toBe('github · jeffcj · push · octocat/hello · 2 brokered requests')
    expect(norm(lines[1]!.text())).toBe('github · jeffcj · fetch · octocat/hello · 1 brokered request')
  })

  it('a_git_use_with_no_repository_leaves_out_that_part_and_its_separator', async () => {
    const { wrapper } = await mountPage({
      blocks: [block({ gitUses: [gitUse({ repository: '', operation: 'GraphQL', requests: 3 }), gitUse({ operation: 'API write', requests: 1 })] })],
      capped: false,
    })

    const lines = wrapper.findAll('[data-git-use]')
    expect(norm(lines[0]!.text())).toBe('github · jeffcj · GraphQL · 3 brokered requests')
    expect(norm(lines[1]!.text())).toBe('github · jeffcj · API write · octocat/hello · 1 brokered request')
  })

  it('one_brokered_request_is_said_as_one', async () => {
    const { wrapper } = await mountPage({ blocks: [block({ gitUses: [gitUse({ requests: 1 })] })], capped: false })

    const line = norm(wrapper.get('[data-git-use]').text())
    expect(line).toContain(' · 1 brokered request')
    expect(line).not.toContain('brokered requests')
  })

  it('the_git_uses_left_out_are_counted_with_an_explicit_line', async () => {
    const { wrapper } = await mountPage({
      blocks: [block({ moreGitUses: 3 }), block({ id: 'b2', moreGitUses: 1 })],
      capped: false,
    })

    const more = wrapper.findAll('[data-more-git-uses]')
    expect(norm(more[0]!.text())).toBe('and 3 more Git uses not listed')
    expect(norm(more[1]!.text())).toBe('and 1 more Git use not listed')
  })

  it('a_block_with_no_git_use_shows_no_git_lines', async () => {
    const { wrapper } = await mountPage({ blocks: [block()], capped: false })

    expect(wrapper.find('[data-git-use]').exists()).toBe(false)
    expect(wrapper.find('[data-more-git-uses]').exists()).toBe(false)
  })

  it('git_use_text_with_markup_in_it_is_shown_as_text_and_never_as_elements', async () => {
    const { wrapper } = await mountPage({
      blocks: [block({ gitUses: [gitUse({ account: '<b>evil</b>', repository: 'octo/<img src=x onerror=alert(1)>' })] })],
      capped: false,
    })

    expect(norm(wrapper.get('[data-git-use]').text())).toBe(
      'github · <b>evil</b> · push · octo/<img src=x onerror=alert(1)> · 2 brokered requests',
    )
    expect(wrapper.find('[data-block] b').exists()).toBe(false)
    expect(wrapper.find('[data-block] img').exists()).toBe(false)
  })

  it('the_page_says_git_credential_use_is_kept_under_the_same_rules', async () => {
    const { wrapper } = await mountPage({ blocks: [block()], capped: false })

    const text = norm(wrapper.text())
    expect(text).toContain(
      'a credentialed Git provider attempt also names the provider, account, repository when there is one, and operation, under the same visibility. Kept for 30 days.',
    )
  })

  it('keeps_the_blocks_in_the_order_the_server_sent_them', async () => {
    const { wrapper } = await mountPage({
      blocks: [block({ id: 'first', rows: [row({ host: 'a.example' })] }), block({ id: 'second', rows: [row({ host: 'b.example' })] }), block({ id: 'third', rows: [row({ host: 'c.example' })] })],
      capped: false,
    })

    // Newest first, as sent: the page neither sorts nor groups them.
    expect(blocksOf(wrapper).map((b) => norm(b.text()).match(/[abc]\.example/)?.[0])).toEqual(['a.example', 'b.example', 'c.example'])
    expect(rowsOf(wrapper).map((r) => norm(r.text()))).toEqual([
      'a.example:443 · 2 connections · sent 9 KB · received 3.1 MB',
      'b.example:443 · 2 connections · sent 9 KB · received 3.1 MB',
      'c.example:443 · 2 connections · sent 9 KB · received 3.1 MB',
    ])
  })
})
