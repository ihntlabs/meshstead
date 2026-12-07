import { mount, type VueWrapper } from '@vue/test-utils'
import { afterEach, describe, expect, it } from 'vitest'
import { nextTick } from 'vue'
import DeleteDialog from '@/features/chat/components/DeleteDialog.vue'
import type { Loss } from '@/features/chat/types'

const FIXED = 'Files shared only with other members are not counted or included.'
const URL_OF = (workspace: boolean) => `/download?workspace=${workspace}`

const loss = (over: Partial<Loss> = {}): Loss => ({
  chats: 9, sharedFiles: 12, sharedBytes: 1000, workspace: 'known', workspaceFiles: 214, workspaceBytes: 39_845_888,
  backupDays: 30, offBoxCopy: false, ...over,
})

type Props = InstanceType<typeof DeleteDialog>['$props']
const mounted: VueWrapper[] = []
async function show(props: Partial<Props> = {}) {
  const w = mount(DeleteDialog, {
    props: { kind: 'room', name: 'Garden', loss: loss(), downloadUrl: URL_OF, ...props } as Props,
    attachTo: document.body,
  })
  mounted.push(w)
  await nextTick()
  return w
}

const dialog = () => document.querySelector('[role="dialog"]') as HTMLElement
const text = () => (dialog().textContent ?? '').replace(/\s+/g, ' ')
const button = (label: string) => [...dialog().querySelectorAll('button')].find((b) => b.textContent?.trim() === label) as HTMLButtonElement | undefined
const nameField = () => dialog().querySelector('input[type="text"]') as HTMLInputElement | null
const download = () => [...dialog().querySelectorAll('a')].find((a) => a.textContent?.includes('Download everything')) as HTMLAnchorElement | undefined
async function type(value: string) {
  const f = nameField()!
  f.value = value
  f.dispatchEvent(new Event('input', { bubbles: true }))
  await nextTick()
}

afterEach(() => {
  while (mounted.length) mounted.pop()!.unmount()
  document.body.innerHTML = ''
})

describe('DeleteDialog', () => {
  it('typing_the_name_is_required_only_when_the_workspace_has_files', async () => {
    // A room whose workspace is known and empty: nothing but chats goes, so no field and Delete is ready.
    await show({ loss: loss({ workspace: 'known', workspaceFiles: 0, workspaceBytes: 0 }) })
    expect(nameField()).toBeNull()
    expect(button('Delete')!.disabled).toBe(false)
    mounted.pop()!.unmount()

    // 214 files: the name must be typed exactly.
    await show({ loss: loss() })
    expect(nameField()).not.toBeNull()
    expect(button('Delete')!.disabled).toBe(true)
    await type('garden')
    expect(button('Delete')!.disabled).toBe(true)
    await type('Garden ')
    expect(button('Delete')!.disabled).toBe(true)
    await type('Garden')
    expect(button('Delete')!.disabled).toBe(false)
    mounted.pop()!.unmount()

    // Anything short of "known and empty" asks for the name.
    for (const l of [
      loss({ workspace: 'unknown', workspaceFiles: null, workspaceBytes: null }),
      loss({ workspace: 'hidden', workspaceFiles: null, workspaceBytes: null }),
      loss({ workspace: 'tooLarge' }),
      null,
    ]) {
      await show({ loss: l })
      expect(nameField()).not.toBeNull()
      expect(button('Delete')!.disabled).toBe(true)
      mounted.pop()!.unmount()
    }
  })

  it('a_chat_takes_a_plain_confirm', async () => {
    const w = await show({ kind: 'chat', name: 'Plan the beds', loss: loss({ workspace: 'hidden', workspaceFiles: null, workspaceBytes: null }), canClearWorkspace: false })
    expect(nameField()).toBeNull()
    expect(dialog().querySelector('input')).toBeNull()
    expect(text()).toContain('Delete this thread for everyone?')
    expect(text()).toContain('This cannot be undone. Deleted data is purged from backups within 30 days.')
    expect(text()).not.toContain('Also clear the workspace')
    expect(button('Delete')!.disabled).toBe(false)
    button('Delete')!.click()
    await nextTick()
    expect(w.emitted('confirm')).toEqual([[false]])
  })

  it('the_room_title_names_the_room_and_the_backup_sentence_sits_beneath_it', async () => {
    await show()
    expect(text()).toContain('Delete Garden for everyone?')
    expect(text()).toContain('This cannot be undone. Deleted data is purged from backups within 30 days.')
    expect(text()).not.toContain('Delete this chat')
  })

  it('the_room_sentence_reads_as_the_design_says', async () => {
    await show({ loss: loss({ workspaceFiles: 214, workspaceBytes: 39_845_888, sharedFiles: 12, chats: 9 }) })
    expect(text()).toContain("This room's workspace has 214 files (38.0 MB), and 12 files were shared in its 9 chats.")
    mounted.pop()!.unmount()
    // Without a known workspace the sentence is only about the shared files.
    await show({ loss: loss({ workspace: 'hidden', workspaceFiles: null, workspaceBytes: null }) })
    expect(text()).toContain("12 files were shared in this room's 9 chats.")
    expect(text()).not.toContain("This room's workspace has")
  })

  it('sizes_follow_the_servers_rule', async () => {
    const sentence = (bytes: number) => loss({ workspaceFiles: 3, workspaceBytes: bytes })
    for (const [bytes, size] of [[500, '500 bytes'], [1_023, '1023 bytes'], [1_024, '1 KB'], [86_015, '83 KB'], [1_048_575, '1023 KB'], [1_048_576, '1.0 MB']] as const) {
      await show({ loss: sentence(bytes) })
      expect(text()).toContain(`workspace has 3 files (${size})`)
      mounted.pop()!.unmount()
    }
  })

  it('one_file_and_one_chat_are_singular', async () => {
    await show({ loss: loss({ workspaceFiles: 1, workspaceBytes: 10, sharedFiles: 1, chats: 1 }) })
    expect(text()).toContain("This room's workspace has 1 file (10 bytes), and 1 file was shared in its 1 chat.")
    mounted.pop()!.unmount()

    await show({ loss: loss({ workspace: 'hidden', workspaceFiles: null, workspaceBytes: null, sharedFiles: 1, chats: 1 }) })
    expect(text()).toContain("1 file was shared in this room's 1 chat.")
    mounted.pop()!.unmount()

    await show({ kind: 'chat', name: 'Plan', loss: loss({ workspace: 'hidden', workspaceFiles: null, workspaceBytes: null, sharedFiles: 1, chats: 1 }) })
    expect(text()).toContain('1 file was shared in this chat.')
  })

  it('a_chat_counts_its_shared_files_and_the_workspace_only_when_the_box_is_ticked_and_known', async () => {
    const box = () => dialog().querySelector('button[role="checkbox"]') as HTMLButtonElement
    const none = { workspaceFiles: null, workspaceBytes: null }
    const w = await show({ kind: 'chat', name: 'Plan', canClearWorkspace: true, loss: loss({ workspace: 'hidden', ...none, sharedFiles: 4 }) })
    expect(text()).toContain('4 files were shared in this chat.')
    expect(text()).not.toContain('Workspace contains')
    // The box is there and unticked; ticking it tells the parent, which asks again with the workspace.
    expect(box().getAttribute('aria-checked')).toBe('false')
    expect(text()).toContain('Also clear the workspace')

    // Unticked, even a known workspace is not counted: the person has not asked about it.
    await w.setProps({ loss: loss({ workspace: 'known', workspaceFiles: 214, workspaceBytes: 39_845_888, sharedFiles: 4 }) })
    expect(text()).not.toContain('Workspace contains')

    box().click()
    await nextTick()
    expect(w.emitted('update:clearWorkspace')).toEqual([[true]])
    // Ticked, a workspace the viewer may not read, or could not be measured, is not counted either.
    await w.setProps({ loss: loss({ workspace: 'hidden', ...none, sharedFiles: 4 }) })
    expect(text()).not.toContain('Workspace contains')
    await w.setProps({ loss: loss({ workspace: 'unknown', ...none, sharedFiles: 4 }) })
    expect(text()).not.toContain('Workspace contains')
    // Ticked and known: it is.
    await w.setProps({ loss: loss({ workspace: 'known', workspaceFiles: 214, workspaceBytes: 39_845_888, sharedFiles: 4 }) })
    expect(text()).toContain('Workspace contains 214 files (38.0 MB).')
    button('Delete')!.click()
    await nextTick()
    expect(w.emitted('confirm')).toEqual([[true]])
  })

  it('a_chats_download_includes_the_workspace_only_when_its_box_is_ticked_and_it_fits', async () => {
    const w = await show({ kind: 'chat', name: 'Plan', canClearWorkspace: true, loss: loss({ workspace: 'known' }) })
    expect(download()!.getAttribute('href')).toBe(URL_OF(false))
    dialog().querySelector<HTMLElement>('button[role="checkbox"]')!.click()
    await nextTick()
    expect(download()!.getAttribute('href')).toBe(URL_OF(true))
    // Too large to zip: left out even when the box is ticked.
    await w.setProps({ loss: loss({ workspace: 'tooLarge' }) })
    expect(download()!.getAttribute('href')).toBe(URL_OF(false))
  })

  it('a_chat_is_held_until_what_goes_has_been_read', async () => {
    const w = await show({ kind: 'chat', name: 'Plan', loss: null })
    // Loading: no consequence sentence yet, so no Delete; the reason is said.
    expect(button('Delete')!.disabled).toBe(true)
    expect(text()).toContain('Loading deletion summary…')
    expect(text()).not.toContain('backups within')
    expect(text()).not.toContain("couldn't be read")
    await w.setProps({ loss: loss({ backupDays: 21 }) })
    expect(button('Delete')!.disabled).toBe(false)
    expect(text()).toContain('Delete this thread for everyone?')
    expect(text()).toContain('This cannot be undone. Deleted data is purged from backups within 21 days.')
    expect(text()).not.toContain('Loading deletion summary…')
    // Control: a room with no counts is not held by this rule (it is asked for its name instead).
    mounted.pop()!.unmount()
    await show({ kind: 'room', loss: null })
    expect(button('Delete')!.disabled).toBe(true)
    await type('Garden')
    expect(button('Delete')!.disabled).toBe(false)
  })

  it('a_room_says_after_the_retention_period_while_its_counts_are_still_being_read', async () => {
    // A room's dialog always says it is gone and irreversible, before there is a number of days to give.
    await show({ kind: 'room', name: 'Garden', loss: null })
    expect(text()).toContain('Loading deletion summary…')
    expect(text()).toContain('This cannot be undone. Deleted data is purged from backups after the retention period.')
    expect(text()).not.toContain('backups within')
  })

  it('a_chat_whose_counts_are_withheld_is_not_held_and_gives_no_number', async () => {
    // An admin who is not in the room is refused the counts: there is nothing to wait for, and no number to give.
    await show({ kind: 'chat', name: 'This chat', loss: null, countsWithheld: true })
    expect(button('Delete')!.disabled).toBe(false)
    expect(text()).toContain('You are not a member of this room, so its contents are hidden.')
    expect(text()).toContain('Delete this thread for everyone?')
    expect(text()).toContain('This cannot be undone. Deleted data is purged from backups after the retention period.')
    expect(text()).not.toContain('Loading deletion summary…')
    expect(text()).not.toContain('backups within')
  })

  it('a_failed_read_is_said_and_holds_a_chat', async () => {
    await show({ kind: 'chat', name: 'Plan', loss: null, lossError: true })
    expect(text()).toContain('Could not load deletion summary.')
    expect(text()).not.toContain('Loading deletion summary…')
    expect(button('Delete')!.disabled).toBe(true)
    mounted.pop()!.unmount()
    // Control: no failure, no failure line.
    await show({ kind: 'chat', name: 'Plan', loss: loss() })
    expect(text()).not.toContain("couldn't be read")
  })

  it('the_fixed_line_is_always_there', async () => {
    const states: Array<Loss | null> = [
      loss({ workspace: 'known' }),
      loss({ workspace: 'tooLarge' }),
      loss({ workspace: 'unknown', workspaceFiles: null, workspaceBytes: null }),
      loss({ workspace: 'hidden', workspaceFiles: null, workspaceBytes: null }),
      null,
    ]
    for (const kind of ['room', 'chat'] as const) {
      for (const l of states) {
        await show({ kind, loss: l })
        expect(text(), `${kind} ${l?.workspace ?? 'null'}`).toContain(FIXED)
        mounted.pop()!.unmount()
      }
    }
  })

  it('with_no_loss_there_is_no_count_line_and_no_download', async () => {
    await show({ loss: null })
    expect(text()).not.toContain('were shared')
    expect(text()).not.toContain('workspace has')
    expect(text()).not.toContain('backups within')
    expect(download()).toBeUndefined()
  })

  it('the_backup_sentence_uses_the_servers_days', async () => {
    await show({ kind: 'chat', name: 'Plan', loss: loss({ backupDays: 21 }) })
    expect(text()).toContain('purged from backups within 21 days.')
    expect(text()).not.toContain('30 days')
    mounted.pop()!.unmount()
    await show({ loss: loss({ backupDays: 21 }) })
    expect(text()).toContain('This cannot be undone. Deleted data is purged from backups within 21 days.')
  })

  it('the_off_box_sentence_shows_only_when_configured', async () => {
    const sentence = 'External copies must be removed separately.'
    await show({ loss: loss({ offBoxCopy: true }) })
    expect(text()).toContain(sentence)
    mounted.pop()!.unmount()
    await show({ loss: loss({ offBoxCopy: false }) })
    expect(text()).not.toContain(sentence)
  })

  it('too_large_offers_the_shared_files_alone', async () => {
    await show({ loss: loss({ workspace: 'tooLarge' }) })
    expect(text()).toContain('The workspace is too large to download here. You can still download the shared files.')
    const link = download()!
    expect(link.getAttribute('href')).toBe(URL_OF(false))
    expect(link.hasAttribute('download')).toBe(true)
    mounted.pop()!.unmount()

    // Control: a known workspace is downloaded with it, and says nothing of being too large.
    await show({ loss: loss({ workspace: 'known' }) })
    expect(download()!.getAttribute('href')).toBe(URL_OF(true))
    expect(text()).not.toContain('too large to download')
  })

  it('an_unreadable_workspace_says_so', async () => {
    await show({ loss: loss({ workspace: 'unknown', workspaceFiles: null, workspaceBytes: null }) })
    expect(text()).toContain('Could not determine workspace size.')
    mounted.pop()!.unmount()
    // Control: a workspace that was measured, or one the viewer may not read, does not say it couldn't be read.
    for (const l of [loss({ workspace: 'known' }), loss({ workspace: 'hidden', workspaceFiles: null, workspaceBytes: null })]) {
      await show({ loss: l })
      expect(text()).not.toContain("determine workspace size")
      mounted.pop()!.unmount()
    }
  })

  it('archive_instead_emits_archive', async () => {
    const w = await show({ canArchive: true })
    button('Archive instead')!.click()
    await nextTick()
    expect(w.emitted('archive')).toHaveLength(1)
    expect(w.emitted('confirm')).toBeUndefined()
    mounted.pop()!.unmount()
    await show({ canArchive: false })
    expect(button('Archive instead')).toBeUndefined()
  })

  it('cancel_emits_cancel_and_busy_holds_delete', async () => {
    const w = await show({ kind: 'chat', name: 'Plan', busy: true })
    expect(button('Delete')!.disabled).toBe(true)
    button('Cancel')!.click()
    await nextTick()
    expect(w.emitted('cancel')).toHaveLength(1)
  })

  it('says_learned_memories_go_with_the_chat_or_room', async () => {
    const w = await show({ kind: 'chat', name: 'Plans', loss: loss({ workspace: 'known', workspaceFiles: 0, workspaceBytes: 0 }) })
    expect(text()).toContain('Memories learned from this thread are deleted with it.')
    expect(dialog().querySelector('[data-forget-learned]')).toBeNull()
    button('Delete')!.click()
    await nextTick()
    expect(w.emitted('confirm')?.[0]).toEqual([false])
    mounted.pop()!.unmount()

    await show({ kind: 'room', name: 'Garden' })
    expect(text()).toContain('Room memories and pinned notes are deleted with the room and excluded from downloads.')
  })
})
