<script setup lang="ts">
import { BookOpen, Download, Upload } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { listAgents } from '@/features/admin/api'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { listRooms } from '@/features/chat/api'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import { Textarea } from '@/shared/ui/textarea'
import { deleteSkill, editSkill, exportSkillUrl, getSkill, getSkillVersion, importSkill, listSkillChanges, listSkills, markSkillsSeen, type RecentSkillChange, shareSkill, type SkillChange, type SkillRow, type SkillVersion, undoSkillChange } from '../skillsApi'

const queryClient = useQueryClient()
const agents = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents })
const agent = ref('')
watch(agents.data, (list) => {
  if (!agent.value && list?.length) agent.value = list[0]!.id
}, { immediate: true })

const list = useQuery({ queryKey: computed(() => keys.skills.of(agent.value)), queryFn: () => listSkills(agent.value), enabled: computed(() => agent.value !== '') })

// What changed lately, and, once it has been shown, that the person has seen it (as far as it was shown: what came since stays new).
const recent = useQuery({ queryKey: computed(() => keys.skills.changes(agent.value)), queryFn: async () => ({ of: agent.value, ...(await listSkillChanges(agent.value)) }), enabled: computed(() => agent.value !== '') })
watch(recent.data, async (now) => {
  if (!now?.newest || now.unread === 0) return
  await markSkillsSeen(now.of, now.newest).catch(() => {}) // it stays new until a read of the page is marked
  void queryClient.invalidateQueries({ queryKey: keys.skills.unread() })
}, { flush: 'post' })
const did = (c: RecentSkillChange) =>
  ({ Deleted: 'Removed', Shared: 'Shared', Restored: 'Restored', Created: 'Saved', Imported: 'Saved', Forked: 'Saved' })[c.kind] ?? 'Updated'
/** Undo puts back what was there before a change, so only a skill's newest change offers it. */
const newestOf = (c: RecentSkillChange) => (recent.data.value?.changes ?? []).every((o) => o.skillId !== c.skillId || o.number <= c.number)

const openId = ref<string | null>(null)
const step = ref<'read' | 'share' | 'delete' | 'edit'>('read')
const open = useQuery({ queryKey: computed(() => keys.skills.one(openId.value ?? '')), queryFn: () => getSkill(openId.value!), enabled: computed(() => openId.value !== null) })
const shown = computed(() => (openId.value ? open.data.value : undefined))

// What a share copies, in full: the person sees every word before it goes to the agent's other chats.
const sharing = useQuery({
  queryKey: computed(() => keys.skills.version(openId.value ?? '', shown.value?.row.version ?? 0)),
  queryFn: () => getSkillVersion(openId.value!, shown.value!.row.version),
  enabled: computed(() => step.value === 'share' && shown.value !== undefined),
})

// What is being edited: the version as it was opened and a copy to type in, so reading the skill again changes neither.
const draft = ref<{ id: string; was: SkillVersion; now: SkillVersion } | null>(null)
const opening = useMutation({
  mutationFn: async ({ id, version }: { id: string; version: number }) => ({ id, was: await getSkillVersion(id, version) }),
  onSuccess: ({ id, was }) => {
    if (openId.value !== id || step.value !== 'read') return // another skill was opened, or another step taken, meanwhile
    draft.value = { id, was, now: { ...was, files: was.files.map((f) => ({ ...f })) } }
    step.value = 'edit'
  },
})
function edited({ was, now }: { was: SkillVersion; now: SkillVersion }) {
  const files = now.files.filter((f, i) => f.text !== was.files[i]!.text)
  return {
    version: was.number,
    ...(now.description !== was.description && { description: now.description }),
    ...(now.body !== was.body && { body: now.body }),
    ...(files.length > 0 && { files }),
  }
}

type Draft = NonNullable<typeof draft.value>
function save(d: Draft) {
  const edit = edited(d)
  act.mutate({ run: () => editSkill(d.id, edit), saves: d })
}

function show(id: string) {
  act.reset()
  opening.reset()
  step.value = 'read'
  openId.value = id
}
function share(id: string) {
  show(id)
  step.value = 'share'
}
function close() {
  openId.value = null
  step.value = 'read'
  draft.value = null
}

// One act at a time. Each reads the list and the open skill again; one that removed the skill, or a reader who may no longer see it, closes it.
const act = useMutation({
  mutationFn: ({ run }: { run: () => Promise<unknown>; closes?: boolean; saves?: unknown }) => run(),
  onSuccess: (_data, { closes, saves }) => {
    if (closes) close()
    else if (draft.value === null || draft.value === saves) { // a save that answers late leaves a newer draft alone
      step.value = 'read'
      draft.value = null
    }
  },
  onSettled: () => queryClient.invalidateQueries({ queryKey: keys.skills.root() }),
})
watch(open.error, (e) => {
  if (e instanceof ApiError && (e.status === 403 || e.status === 404)) close()
})

const undoable = (c: SkillChange, all: SkillChange[]) =>
  c.canUndo && !c.undone && c.kind !== 'Deleted' && (c.number === 1 || all.some((o) => o.number === c.number - 1))

const agentName = computed(() => agents.data.value?.find((a) => a.id === agent.value)?.displayName ?? 'this agent')
const allChats = computed(() => `all of ${agentName.value}'s chats`)
// A copy is there; whether it is the same is not said (an admin may have edited it, or another chat shared one of the name).
const copied = (row: SkillRow) =>
  row.sharedVersion === null ? '' : ` · a copy is in ${allChats.value}${row.sharedVersion < row.version ? ' · changed since' : ''}`
const where = (row: SkillRow) =>
  row.reach === 'agent' ? `In ${allChats.value}` : `${row.private ? 'Your private chat' : `In ${row.roomName ?? 'a room'}`}${copied(row)}`
const copyOf = (row: SkillRow) =>
  row.reach === 'room' && row.sharedVersion !== null ? list.data.value?.skills.find((s) => s.reach === 'agent' && s.name === row.name) : undefined
const isCopy = computed(() => shown.value?.row.reach === 'agent')
const describes = computed(() => {
  switch (step.value) {
    case 'share':
      return `Everyone who talks with ${agentName.value} gets it, in their private chats and in shared rooms, and people in the organization can read it here. Other agents never get it. It replaces a copy already there, and later changes here need this again. This is all of what is copied:`
    case 'delete':
      return isCopy.value
        ? `It and its history are gone from ${allChats.value} for good. Chats with their own copy keep it.`
        : 'It and its history are removed. This cannot be undone.'
    case 'edit':
      return 'The agent has what you save the next time it reads this skill. You can undo it.'
    default:
      return shown.value?.row.description
  }
})
const who = (c: SkillChange) => c.personName ?? (c.by === 'Person' ? 'Someone' : c.by === 'Reviewer' ? 'the reviewer' : c.by)
const date = (iso: string) => new Date(iso).toLocaleDateString('en-US')
const message = (e: unknown) => (e instanceof ApiError ? e.message : 'Something went wrong. Try again.')
const error = computed(() => (list.error.value ? message(list.error.value) : null))

// Import skill pack (.md or .zip)
const importOpen = ref(false)
const importFile = ref<File | null>(null)
const importScope = ref<'agent' | 'room'>('agent')
const importRoomId = ref('')
const importPreview = ref<{ kind: 'md' | 'zip'; name?: string; description?: string; body?: string; fileName: string; bytes: number } | null>(null)
const rooms = useQuery({ queryKey: keys.rooms.all(), queryFn: listRooms, enabled: computed(() => importOpen.value) })
const agentRooms = computed(() => (rooms.data.value ?? []).filter((r) => !r.archivedAt && r.agents.includes(agent.value)))

function openImport() {
  importer.reset()
  importFile.value = null
  importPreview.value = null
  importScope.value = 'agent'
  importRoomId.value = ''
  importOpen.value = true
}

function closeImport() {
  importOpen.value = false
  importFile.value = null
  importPreview.value = null
}

function parseMarkdownPreview(text: string) {
  const normalized = text.replace(/^\uFEFF/, '').replace(/\r\n/g, '\n')
  if (!normalized.startsWith('---\n')) return {}
  const end = normalized.indexOf('\n---\n', 4)
  if (end < 0) return {}
  const fm = normalized.slice(4, end)
  const name = fm.match(/^name:\s*(.+)$/m)?.[1]?.trim().replace(/^['"]|['"]$/g, '')
  const description = fm.match(/^description:\s*(.+)$/m)?.[1]?.trim().replace(/^['"]|['"]$/g, '')
  const body = normalized.slice(end + 5).trim()
  return { name, description, body }
}

async function onImportFileChange(e: Event) {
  const input = e.target as HTMLInputElement
  const file = input.files?.[0] ?? null
  importFile.value = file
  importer.reset()
  if (!file) {
    importPreview.value = null
    return
  }
  if (file.name.toLowerCase().endsWith('.zip')) {
    importPreview.value = { kind: 'zip', fileName: file.name, bytes: file.size }
    return
  }
  const text = await file.text()
  const parsed = parseMarkdownPreview(text)
  importPreview.value = { kind: 'md', fileName: file.name, bytes: file.size, ...parsed }
}

const importer = useMutation({
  mutationFn: () => importSkill(agent.value, importFile.value!, {
    scope: importScope.value,
    ...(importScope.value === 'room' && importRoomId.value ? { roomId: importRoomId.value } : {}),
  }),
  onSuccess: () => {
    closeImport()
    void queryClient.invalidateQueries({ queryKey: keys.skills.root() })
  },
})
</script>

<template>
  <AdminPage title="Skills" description="What each agent has learned to do. You see the skills used in your conversations.">
    <div class="flex flex-wrap items-end justify-between gap-3">
      <label class="flex w-full max-w-xs flex-col gap-1.5 text-sm font-semibold">
        Agent
        <select v-model="agent" data-agent class="h-10 rounded-xl border bg-card px-3 text-sm font-normal" @change="close">
          <option v-for="a in agents.data.value ?? []" :key="a.id" :value="a.id">{{ a.displayName }}</option>
        </select>
      </label>
      <Button variant="outline" size="sm" data-import-open :disabled="!agent" @click="openImport">
        <Upload class="mr-1.5 size-4" />
        Import skill
      </Button>
    </div>

    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>

    <div v-if="list.isLoading.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading skills">
      <Skeleton v-for="n in 3" :key="n" class="h-5" :style="{ width: `${100 - n * 9}%` }" />
    </div>

    <template v-else-if="list.data.value">
      <Empty v-if="!list.data.value.skills.length && !list.data.value.bundled.length" data-empty>
        <EmptyHeader>
          <EmptyMedia variant="icon"><BookOpen /></EmptyMedia>
          <EmptyTitle>No skills yet</EmptyTitle>
          <EmptyDescription>When this agent works something out, it can save it as a skill.</EmptyDescription>
        </EmptyHeader>
      </Empty>
      <ul class="flex flex-col gap-3">
        <li v-for="row in list.data.value.skills" :key="row.id" data-skill>
          <button type="button" class="flex w-full flex-col gap-0.5 rounded-2xl border bg-card p-4 text-left shadow-soft" @click="show(row.id)">
            <span class="text-[0.9375rem] font-semibold break-words text-foreground">{{ row.name }}</span>
            <span class="text-sm break-words text-muted-foreground">{{ row.description }}</span>
            <span data-where class="text-sm text-muted-foreground">{{ where(row) }} · changed {{ date(row.lastChangeAt) }}</span>
          </button>
        </li>
        <li v-for="b in list.data.value.bundled" :key="b.name" data-bundled class="rounded-2xl border bg-card p-4 shadow-soft">
          <p class="text-[0.9375rem] font-semibold">{{ b.name }}</p>
          <p class="text-sm text-muted-foreground">{{ b.description }} · comes with Meshstead</p>
        </li>
      </ul>
      <p v-if="list.data.value.hiddenCount" data-hidden class="text-sm text-muted-foreground">{{ list.data.value.hiddenCount }} more room skills you can't see.</p>
    </template>

    <section v-if="recent.data.value && (recent.data.value.changes.length || recent.data.value.ready.length)" data-recent class="flex flex-col gap-2">
      <h2 class="font-serif text-xl font-semibold tracking-[-0.01em]">Recent changes</h2>
      <p v-for="r in recent.data.value.ready" :key="`ready-${r.skillId}`" data-ready class="flex items-center justify-between gap-3 text-sm">
        <span class="min-w-0 break-words">{{ r.name }} looks safe to use in {{ allChats }}.</span>
        <Button variant="outline" size="sm" @click="share(r.skillId)">Use in {{ allChats }}</Button>
      </p>
      <p v-for="c in recent.data.value.changes" :key="c.changeId" data-recent-change class="flex items-center justify-between gap-3 text-sm">
        <span class="min-w-0 break-words">
          {{ c.name }}: {{ did(c) }} by {{ who(c) }}, {{ date(c.at) }}{{ c.undone ? ' · undone' : '' }}<template v-if="c.evidence === 'PersonCorrection'">, citing a person's message</template><template v-if="c.replacedCorrection">, replacing a person's correction</template>
          <span v-if="c.citedLine" class="block text-muted-foreground">“{{ c.citedLine }}”</span>
        </span>
        <Button v-if="c.canUndo && !c.undone && newestOf(c)" variant="outline" size="sm" data-recent-undo :disabled="act.isPending.value" @click="act.mutate({ run: () => undoSkillChange(c.changeId) })">Undo</Button>
      </p>
      <p v-if="act.error.value && openId === null" data-recent-error role="alert" class="text-sm font-semibold text-destructive">{{ message(act.error.value) }}</p>
    </section>

    <Dialog :open="openId !== null" @update:open="(value) => { if (!value) close() }">
      <DialogContent class="max-h-[85dvh] overflow-y-auto sm:max-w-2xl" @interact-outside="(e) => { if (step === 'edit') e.preventDefault() }">
        <DialogHeader>
          <DialogTitle>{{ step === 'share' ? `Use it in ${allChats}?` : step === 'delete' ? 'Delete this skill?' : step === 'edit' ? `Edit ${draft?.was.name}` : (shown?.row.name ?? 'Skill') }}</DialogTitle>
          <DialogDescription>
            {{ describes }}
          </DialogDescription>
        </DialogHeader>
        <p v-if="act.error.value" data-act-error role="alert" class="text-sm font-semibold text-destructive">{{ message(act.error.value) }}</p>

        <template v-if="shown && step === 'read'">
          <pre data-body class="rounded-xl border bg-secondary/40 p-3 text-sm break-words whitespace-pre-wrap">{{ shown.body }}</pre>
          <p v-if="copied(shown.row)" data-copied class="flex items-center justify-between gap-3 text-sm text-muted-foreground">
            <span class="min-w-0 break-words">{{ where(shown.row) }}</span>
            <Button v-if="copyOf(shown.row)" variant="outline" size="sm" data-view-copy @click="show(copyOf(shown.row)!.id)">View the shared copy</Button>
          </p>
          <p v-if="opening.error.value" role="alert" class="text-sm font-semibold text-destructive">{{ message(opening.error.value) }}</p>
          <ul v-if="shown.files.length" class="text-sm text-muted-foreground">
            <li v-for="file in shown.files" :key="file.path">{{ file.path }} · {{ file.bytes }} bytes</li>
          </ul>
          <ul class="flex flex-col gap-2">
            <li v-for="c in shown.history" :key="c.changeId" data-change class="flex items-center justify-between gap-3 text-sm">
              <span>{{ c.kind }} by {{ who(c) }} · {{ date(c.at) }}{{ c.undone ? ' · undone' : '' }}</span>
              <Button v-if="undoable(c, shown.history)" variant="outline" size="sm" data-undo :disabled="act.isPending.value" @click="act.mutate({ run: () => undoSkillChange(c.changeId) })">Undo</Button>
            </li>
          </ul>
          <DialogFooter class="flex-wrap gap-2">
            <Button as="a" :href="exportSkillUrl(shown.row.id, 'md')" download variant="outline" data-export-md>
              <Download class="mr-1.5 size-4" />
              Export .md
            </Button>
            <Button as="a" :href="exportSkillUrl(shown.row.id, 'zip')" download variant="outline" data-export-zip>
              <Download class="mr-1.5 size-4" />
              Export .zip
            </Button>
            <Button v-if="shown.row.canDelete" variant="outline" data-delete :disabled="act.isPending.value" @click="step = 'delete'">{{ isCopy ? 'Delete the shared copy' : 'Delete' }}</Button>
            <Button v-if="shown.row.canEdit" variant="outline" data-edit :disabled="act.isPending.value || opening.isPending.value" @click="act.reset(); opening.mutate({ id: shown.row.id, version: shown.row.version })">Edit</Button>
            <Button v-if="shown.row.canShare" data-share :disabled="act.isPending.value" @click="step = 'share'">Use in {{ allChats }}</Button>
          </DialogFooter>
        </template>

        <form v-else-if="shown && step === 'edit' && draft" class="flex flex-col gap-4" @submit.prevent="save(draft)">
          <fieldset data-edit-fields class="flex min-w-0 flex-col gap-4" :disabled="act.isPending.value">
          <label class="flex flex-col gap-1.5 text-sm font-semibold">Description
            <Input v-model="draft.now.description" data-edit-description maxlength="200" required />
          </label>
          <label class="flex flex-col gap-1.5 text-sm font-semibold">Steps
            <Textarea v-model="draft.now.body" data-edit-body class="min-h-60 font-mono text-sm" required />
          </label>
          <label v-for="file in draft.now.files" :key="file.path" class="flex flex-col gap-1.5 text-sm font-semibold">{{ file.path }}
            <Textarea v-model="file.text" :data-edit-file="file.path" class="min-h-32 font-mono text-sm" />
          </label>
          </fieldset>
          <DialogFooter>
            <Button type="button" variant="outline" data-edit-cancel @click="step = 'read'; draft = null; act.reset()">Cancel</Button>
            <Button type="submit" data-edit-save :disabled="act.isPending.value || !draft.now.body.trim() || !draft.now.description.trim()">Save</Button>
          </DialogFooter>
        </form>

        <template v-else-if="shown && step === 'share'">
          <template v-if="sharing.data.value">
            <p class="text-sm font-semibold break-words">{{ sharing.data.value.name }}</p>
            <p class="text-sm break-words">{{ sharing.data.value.description }}</p>
            <pre class="rounded-xl border bg-secondary/40 p-3 text-sm break-words whitespace-pre-wrap">{{ sharing.data.value.body }}</pre>
            <div v-for="file in sharing.data.value.files" :key="file.path" data-share-file>
              <p class="text-sm font-semibold">{{ file.path }}</p>
              <pre class="rounded-xl border bg-secondary/40 p-3 text-sm break-words whitespace-pre-wrap">{{ file.text }}</pre>
            </div>
          </template>
          <p v-if="sharing.error.value" role="alert" class="text-sm font-semibold text-destructive">{{ message(sharing.error.value) }}</p>
          <DialogFooter>
            <Button variant="outline" @click="step = 'read'">Back</Button>
            <Button data-share-confirm :disabled="!sharing.data.value || act.isPending.value" @click="sharing.data.value && act.mutate({ run: () => shareSkill(openId!, sharing.data.value!.number) })">Use in {{ allChats }}</Button>
          </DialogFooter>
        </template>

        <DialogFooter v-else-if="shown">
          <Button variant="outline" @click="step = 'read'">Keep it</Button>
          <Button variant="destructive" data-delete-confirm :disabled="act.isPending.value" @click="act.mutate({ run: () => deleteSkill(openId!), closes: true })">Delete</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <Dialog :open="importOpen" @update:open="(value) => { if (!value) closeImport() }">
      <DialogContent class="max-h-[85dvh] overflow-y-auto sm:max-w-lg">
        <DialogHeader>
          <DialogTitle>Import skill pack</DialogTitle>
          <DialogDescription>Upload an agentskills.io SKILL.md file or .zip skill pack for {{ agentName }}.</DialogDescription>
        </DialogHeader>
        <form class="flex flex-col gap-4" @submit.prevent="importer.mutate()">
          <label class="flex flex-col gap-1.5 text-sm font-semibold">
            Skill file (.md or .zip)
            <input type="file" accept=".md,.zip,text/markdown,application/zip" data-import-file class="text-sm font-normal" @change="onImportFileChange" />
          </label>
          <div v-if="importPreview" data-import-preview class="rounded-xl border bg-secondary/40 p-3 text-sm">
            <p class="font-semibold">{{ importPreview.name ?? importPreview.fileName }}</p>
            <p v-if="importPreview.description" class="text-muted-foreground">{{ importPreview.description }}</p>
            <p class="text-xs text-muted-foreground">{{ importPreview.kind.toUpperCase() }} · {{ importPreview.bytes }} bytes</p>
            <pre v-if="importPreview.body" class="mt-2 max-h-32 overflow-y-auto text-xs break-words whitespace-pre-wrap">{{ importPreview.body }}</pre>
          </div>
          <label class="flex flex-col gap-1.5 text-sm font-semibold">
            Scope
            <select v-model="importScope" data-import-scope class="h-10 rounded-xl border bg-card px-3 text-sm font-normal">
              <option value="agent">All of {{ agentName }}'s chats (admin only)</option>
              <option value="room">A specific conversation</option>
            </select>
          </label>
          <label v-if="importScope === 'room'" class="flex flex-col gap-1.5 text-sm font-semibold">
            Conversation
            <select v-model="importRoomId" data-import-room class="h-10 rounded-xl border bg-card px-3 text-sm font-normal" required>
              <option value="" disabled>Select a conversation</option>
              <option v-for="r in agentRooms" :key="r.id" :value="r.id">{{ r.name || 'Private chat' }}</option>
            </select>
          </label>
          <p v-if="importer.error.value" data-import-error role="alert" class="text-sm font-semibold text-destructive">{{ message(importer.error.value) }}</p>
          <DialogFooter>
            <Button type="button" variant="outline" @click="closeImport">Cancel</Button>
            <Button type="submit" data-import-submit :disabled="!importFile || (importScope === 'room' && !importRoomId) || importer.isPending.value">Import</Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  </AdminPage>
</template>
