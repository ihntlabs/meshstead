<script setup lang="ts">
import { Mail } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, reactive, ref, shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import { listAgents } from '@/features/admin/api'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { Skeleton } from '@/shared/ui/skeleton'
import MailCalAccountCard from '../components/MailCalAccountCard.vue'
import MailCalAccountForm from '../components/MailCalAccountForm.vue'
import {
  checkAdminMailCalAccount,
  checkMailCalAccount,
  deleteAdminMailCalAccount,
  deleteMailCalAccount,
  listAdminMailCalAccounts,
  listMailCalAccounts,
  listSharedMailCalAccounts,
  putAdminMailCalAccount,
  putMailCalAccount,
  setMailCalSharedRoomApproval,
} from '../mailCalApi'
import type { AdminMailCalAccountInput, MailCalAccountInput, MailCalAccountView, MailCalCheckView } from '../mailCalTypes'

const session = useSession()
const isAdmin = computed(() => session.me?.role === 'Admin')
const queryClient = useQueryClient()

const query = useQuery({ queryKey: keys.mailCal.mine(), queryFn: listMailCalAccounts })
const sharedQuery = useQuery({
  queryKey: computed(() => (isAdmin.value ? keys.mailCal.admin() : keys.mailCal.shared())),
  queryFn: () => (isAdmin.value ? listAdminMailCalAccounts() : listSharedMailCalAccounts()),
  retry: false,
})
const agentsQuery = useQuery({ queryKey: keys.agents.all(), queryFn: listAgents, retry: false })

const accounts = computed(() => query.data.value ?? [])
const sharedAccounts = computed(() => sharedQuery.data.value ?? [])
const agents = computed(() => agentsQuery.data.value ?? [])
const agentName = (id: string | null) => (id ? agents.value.find((a) => a.id === id)?.displayName ?? id : null)

const editing = ref<MailCalAccountView | null>(null)
const deleting = ref<MailCalAccountView | null>(null)
const formResetSeq = shallowRef(0)
const checkingId = shallowRef<string | null>(null)
const togglingSharedId = shallowRef<string | null>(null)
const checkResults = reactive<Record<string, MailCalCheckView | null>>({})
const checkErrors = reactive<Record<string, string | null>>({})

const adminEditing = ref<MailCalAccountView | null>(null)
const adminDeleting = ref<MailCalAccountView | null>(null)
const adminFormResetSeq = shallowRef(0)

// Keep write-only credentials outside TanStack mutation variables.
let pendingSave: { label: string; input: MailCalAccountInput } | null = null
let pendingAdminSave: { label: string; input: AdminMailCalAccountInput } | null = null

const save = useMutation({
  mutationFn: () => {
    const payload = pendingSave
    pendingSave = null
    if (!payload) throw new Error('Missing account payload')
    return putMailCalAccount(payload.label, payload.input)
  },
  onSuccess: async (saved) => {
    toast.success(editing.value ? `Updated '${saved.label}'.` : `Connected '${saved.label}'.`)
    editing.value = null
    formResetSeq.value += 1
    delete checkResults[saved.id]
    delete checkErrors[saved.id]
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: keys.mailCal.root() }),
      queryClient.invalidateQueries({ queryKey: keys.network.root() }),
    ])
  },
})

const toggleShared = useMutation({
  mutationFn: ({ id, allow }: { id: string; allow: boolean }) => setMailCalSharedRoomApproval(id, allow),
  onMutate: ({ id }) => {
    togglingSharedId.value = id
  },
  onSuccess: async (updated) => {
    toast.success(
      updated.allowInSharedRoomsWithApproval
        ? `'${updated.label}' can now be used in shared rooms with your approval.`
        : `'${updated.label}' is now private-chat only.`,
    )
    await queryClient.invalidateQueries({ queryKey: keys.mailCal.root() })
  },
  onSettled: () => {
    togglingSharedId.value = null
  },
})

const check = useMutation({
  mutationFn: ({ id, isShared }: { id: string; isShared: boolean }) =>
    isShared ? checkAdminMailCalAccount(id) : checkMailCalAccount(id),
  onMutate: ({ id }) => {
    checkingId.value = id
    checkResults[id] = null
    checkErrors[id] = null
  },
  onSuccess: (result, { id }) => {
    checkResults[id] = result
    if (result.ok) toast.success('Connection verified.')
  },
  onError: (err, { id }) => {
    checkErrors[id] = err instanceof ApiError ? err.message : 'Connection test could not run.'
  },
  onSettled: () => {
    checkingId.value = null
  },
})

const remove = useMutation({
  mutationFn: (id: string) => deleteMailCalAccount(id),
  onSuccess: async (_res, id) => {
    const removedLabel = deleting.value?.label ?? 'account'
    deleting.value = null
    if (editing.value?.id === id) {
      editing.value = null
      formResetSeq.value += 1
    }
    delete checkResults[id]
    delete checkErrors[id]
    toast.success(`Removed '${removedLabel}'.`)
    await queryClient.invalidateQueries({ queryKey: keys.mailCal.root() })
  },
  onError: () => {
    deleting.value = null
  },
})

const saveAdmin = useMutation({
  mutationFn: () => {
    const payload = pendingAdminSave
    pendingAdminSave = null
    if (!payload) throw new Error('Missing admin account payload')
    return putAdminMailCalAccount(payload.label, payload.input)
  },
  onSuccess: async (saved) => {
    toast.success(adminEditing.value ? `Updated '${saved.label}'.` : `Connected '${saved.label}'.`)
    adminEditing.value = null
    adminFormResetSeq.value += 1
    delete checkResults[saved.id]
    delete checkErrors[saved.id]
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: keys.mailCal.root() }),
      queryClient.invalidateQueries({ queryKey: keys.network.root() }),
    ])
  },
})

const removeAdmin = useMutation({
  mutationFn: (id: string) => deleteAdminMailCalAccount(id),
  onSuccess: async (_res, id) => {
    const removedLabel = adminDeleting.value?.label ?? 'account'
    adminDeleting.value = null
    if (adminEditing.value?.id === id) {
      adminEditing.value = null
      adminFormResetSeq.value += 1
    }
    delete checkResults[id]
    delete checkErrors[id]
    toast.success(`Removed '${removedLabel}'.`)
    await queryClient.invalidateQueries({ queryKey: keys.mailCal.root() })
  },
  onError: () => {
    adminDeleting.value = null
  },
})

const busy = computed(() => save.isPending.value || remove.isPending.value)
const adminBusy = computed(() => saveAdmin.isPending.value || removeAdmin.isPending.value)

const loadError = computed(() => {
  const e = query.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'Mail and calendar accounts could not be loaded.'
})

const formError = computed(() => {
  const e = save.error.value ?? remove.error.value ?? toggleShared.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'That could not be saved.'
})

const adminFormError = computed(() => {
  const e = saveAdmin.error.value ?? removeAdmin.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'That could not be saved.'
})

function handleSave(payload: { label: string; input: MailCalAccountInput }) {
  remove.reset()
  pendingSave = payload
  save.mutate()
}

function handleAdminSave(payload: { label: string; input: AdminMailCalAccountInput }) {
  removeAdmin.reset()
  pendingAdminSave = payload
  saveAdmin.mutate()
}

function startEdit(acct: MailCalAccountView) {
  save.reset()
  remove.reset()
  editing.value = acct
}

function startDelete(acct: MailCalAccountView) {
  remove.reset()
  deleting.value = acct
}

function handleCancelEdit() {
  editing.value = null
  save.reset()
}

function startAdminEdit(acct: MailCalAccountView) {
  saveAdmin.reset()
  removeAdmin.reset()
  adminEditing.value = acct
}

function startAdminDelete(acct: MailCalAccountView) {
  removeAdmin.reset()
  adminDeleting.value = acct
}

function handleCancelAdminEdit() {
  adminEditing.value = null
  saveAdmin.reset()
}
</script>

<template>
  <AdminPage
    title="Mail & Calendar"
    description="Connect personal accounts, organization/family shared accounts, or agent mailboxes for chats and arrival-triggered jobs."
  >
    <p
      v-if="loadError"
      data-mail-cal-load-error
      role="alert"
      class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive"
    >
      {{ loadError }}
    </p>

    <MailCalAccountForm
      :editing="editing"
      :busy="busy"
      :error="formError"
      :reset-seq="formResetSeq"
      @save="handleSave"
      @cancel="handleCancelEdit"
    />

    <div
      v-if="query.isPending.value"
      class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft"
      aria-busy="true"
      aria-label="Loading mail and calendar accounts"
    >
      <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${90 - n * 15}%` }" />
    </div>

    <Empty v-else-if="query.data.value && !accounts.length" data-empty class="rounded-2xl border border-solid bg-card py-10 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><Mail class="size-5" /></EmptyMedia>
        <EmptyTitle class="font-serif text-lg font-semibold text-foreground">No mail or calendar accounts connected yet.</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">
          Connect a JMAP, IMAP/SMTP, CalDAV, or Google account above so agents can read mail, check schedules, or react to arrivals in your private chats and jobs.
        </EmptyDescription>
      </EmptyHeader>
    </Empty>

    <ul v-else-if="accounts.length" class="flex flex-col gap-3">
      <MailCalAccountCard
        v-for="acct in accounts"
        :key="acct.id"
        :account="acct"
        :busy="busy"
        :checking="checkingId === acct.id"
        :toggling-shared="togglingSharedId === acct.id"
        :check-result="checkResults[acct.id] ?? null"
        :check-error="checkErrors[acct.id] ?? null"
        @edit="startEdit(acct)"
        @check="check.mutate({ id: acct.id, isShared: false })"
        @remove="startDelete(acct)"
        @toggle-shared-rooms="(allow) => toggleShared.mutate({ id: acct.id, allow })"
      />
    </ul>

    <section v-if="isAdmin || sharedAccounts.length" data-mail-cal-shared-section class="mt-4 flex flex-col gap-4 border-t pt-6">
      <div class="flex flex-col gap-1">
        <h2 class="font-serif text-lg font-semibold text-foreground">Organization &amp; Agent accounts</h2>
        <p class="text-sm text-muted-foreground">
          <template v-if="isAdmin">
            Organization accounts are shared across members; agent mailboxes belong exclusively to the selected agent.
          </template>
          <template v-else>
            Organization and agent-owned mail &amp; calendar accounts managed by your organization's admins.
          </template>
        </p>
      </div>

      <MailCalAccountForm
        v-if="isAdmin"
        mode="admin"
        :agents="agents"
        :editing="adminEditing"
        :busy="adminBusy"
        :error="adminFormError"
        :reset-seq="adminFormResetSeq"
        @save-admin="handleAdminSave"
        @cancel="handleCancelAdminEdit"
      />

      <ul v-if="sharedAccounts.length" class="flex flex-col gap-3" data-mail-cal-shared-list>
        <MailCalAccountCard
          v-for="acct in sharedAccounts"
          :key="acct.id"
          :account="acct"
          :agent-name="agentName(acct.agentId)"
          :readonly="!isAdmin"
          :busy="adminBusy"
          :checking="checkingId === acct.id"
          :check-result="checkResults[acct.id] ?? null"
          :check-error="checkErrors[acct.id] ?? null"
          @edit="startAdminEdit(acct)"
          @check="check.mutate({ id: acct.id, isShared: true })"
          @remove="startAdminDelete(acct)"
        />
      </ul>
    </section>

    <Dialog :open="deleting !== null" @update:open="(open) => { if (!open) deleting = null }">
      <DialogContent class="sm:max-w-md" :show-close-button="false">
        <DialogHeader>
          <DialogTitle>Delete '{{ deleting?.label }}'?</DialogTitle>
          <DialogDescription>
            Agents and arrival jobs referencing this account will no longer be able to read or send mail or calendar events with it.
          </DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button type="button" variant="outline" @click="deleting = null">Cancel</Button>
          <Button
            type="button"
            variant="destructive"
            data-mail-cal-confirm-delete
            :disabled="remove.isPending.value"
            @click="deleting && remove.mutate(deleting.id)"
          >
            Delete account
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <Dialog :open="adminDeleting !== null" @update:open="(open) => { if (!open) adminDeleting = null }">
      <DialogContent class="sm:max-w-md" :show-close-button="false">
        <DialogHeader>
          <DialogTitle>Delete '{{ adminDeleting?.label }}'?</DialogTitle>
          <DialogDescription>
            Agents and shared arrival jobs referencing this organization or agent account will no longer be able to use it.
          </DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button type="button" variant="outline" @click="adminDeleting = null">Cancel</Button>
          <Button
            type="button"
            variant="destructive"
            data-mail-cal-admin-confirm-delete
            :disabled="removeAdmin.isPending.value"
            @click="adminDeleting && removeAdmin.mutate(adminDeleting.id)"
          >
            Delete account
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </AdminPage>
</template>
