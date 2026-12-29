<script setup lang="ts">
import { Mail, Plus } from '@lucide/vue'
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, onMounted, reactive, ref, shallowRef } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { listAgents } from '@/features/admin/api'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useSession } from '@/features/auth/store'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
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
  setAdminMailCalAccessMode,
  setMailCalAccessMode,
  setMailCalSharedRoomApproval,
} from '../mailCalApi'
import type { AdminMailCalAccountInput, MailAccessMode, MailCalAccountInput, MailCalAccountView, MailCalCheckView } from '../mailCalTypes'
import { getMyOAuthAvailability, startAdminGoogleMailCalOAuth, startGoogleMailCalOAuth } from '../oauthApi'

const route = useRoute()
const router = useRouter()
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
const oauthQuery = useQuery({ queryKey: keys.oauthClients.availability(), queryFn: getMyOAuthAvailability, retry: false })
const googleOAuthEnabled = computed(() => oauthQuery.data.value?.google ?? false)

const accounts = computed(() => query.data.value ?? [])
const sharedAccounts = computed(() => sharedQuery.data.value ?? [])
const agents = computed(() => agentsQuery.data.value ?? [])
const agentName = (id: string | null) => (id ? agents.value.find((a) => a.id === id)?.displayName ?? id : null)

const showPersonalForm = shallowRef(false)
const showAdminForm = shallowRef(false)
const editing = ref<MailCalAccountView | null>(null)
const deleting = ref<MailCalAccountView | null>(null)
const deleteDialogOpen = computed({
  get: () => deleting.value !== null,
  set: (open: boolean) => { if (!open) deleting.value = null },
})
const formResetSeq = shallowRef(0)
const checkingId = shallowRef<string | null>(null)
const togglingSharedId = shallowRef<string | null>(null)
const togglingAccessId = shallowRef<string | null>(null)
const startingGoogleOAuth = shallowRef(false)
const checkResults = reactive<Record<string, MailCalCheckView | null>>({})
const checkErrors = reactive<Record<string, string | null>>({})

const adminEditing = ref<MailCalAccountView | null>(null)
const adminDeleting = ref<MailCalAccountView | null>(null)
const adminDeleteDialogOpen = computed({
  get: () => adminDeleting.value !== null,
  set: (open: boolean) => { if (!open) adminDeleting.value = null },
})
const adminFormResetSeq = shallowRef(0)

const personalFormVisible = computed(() =>
  editing.value !== null || showPersonalForm.value || (!query.isPending.value && accounts.value.length === 0),
)
const adminFormVisible = computed(() =>
  adminEditing.value !== null || showAdminForm.value || (!sharedQuery.isPending.value && sharedAccounts.value.length === 0),
)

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
    showPersonalForm.value = false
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
  onMutate: ({ id }) => { togglingSharedId.value = id },
  onSuccess: async (updated) => {
    toast.success(
      updated.allowInSharedRoomsWithApproval
        ? `'${updated.label}' can now be used in shared rooms with your approval.`
        : `'${updated.label}' is now private-chat only.`,
    )
    await queryClient.invalidateQueries({ queryKey: keys.mailCal.root() })
  },
  onSettled: () => { togglingSharedId.value = null },
})

const changeAccessMode = useMutation({
  mutationFn: ({ id, mode, isShared }: { id: string; mode: MailAccessMode; isShared: boolean }) =>
    isShared ? setAdminMailCalAccessMode(id, mode) : setMailCalAccessMode(id, mode),
  onMutate: ({ id }) => { togglingAccessId.value = id },
  onSuccess: async (updated) => {
    toast.success(`Updated '${updated.label}' mail access mode.`)
    await queryClient.invalidateQueries({ queryKey: keys.mailCal.root() })
  },
  onSettled: () => { togglingAccessId.value = null },
})

async function handleStartGoogleOAuth(payload: {
  scope: 'personal' | 'org' | 'agent'
  agentId?: string | null
  label?: string | null
  mailAccessMode: MailAccessMode
  includeMail: boolean
  includeCalendar: boolean
  allowInSharedRoomsWithApproval: boolean
  defaultCalendarId?: string | null
}) {
  startingGoogleOAuth.value = true
  try {
    const returnUrl = '/settings/integrations?tab=mail-cal'
    const res = payload.scope === 'personal'
      ? await startGoogleMailCalOAuth({ ...payload, returnUrl })
      : await startAdminGoogleMailCalOAuth({
          scope: payload.scope,
          agentId: payload.agentId,
          label: payload.label,
          mailAccessMode: payload.mailAccessMode,
          includeMail: payload.includeMail,
          includeCalendar: payload.includeCalendar,
          defaultCalendarId: payload.defaultCalendarId,
          returnUrl,
        })
    window.location.assign(res.authorizeUrl)
  } catch (err) {
    toast.error(err instanceof ApiError ? err.message : 'Could not start Google OAuth flow.')
    startingGoogleOAuth.value = false
  }
}

onMounted(async () => {
  const connected = typeof route.query.oauth_connected === 'string' ? route.query.oauth_connected : null
  const oauthErr = typeof route.query.oauth_error === 'string' ? route.query.oauth_error : null
  if (!connected && !oauthErr) return
  if (connected === 'google') {
    toast.success('Connected Google Mail & Calendar account.')
    await queryClient.invalidateQueries({ queryKey: keys.mailCal.root() })
  } else if (oauthErr) {
    toast.error(`Google OAuth failed (${oauthErr}).`)
  }
  const nextQuery = { ...route.query }
  delete nextQuery.oauth_connected
  delete nextQuery.oauth_error
  delete nextQuery.label
  await router.replace({ query: nextQuery })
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
  onSettled: () => { checkingId.value = null },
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
  onError: () => { deleting.value = null },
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
    showAdminForm.value = false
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
  onError: () => { adminDeleting.value = null },
})

const busy = computed(() => save.isPending.value || remove.isPending.value)
const adminBusy = computed(() => saveAdmin.isPending.value || removeAdmin.isPending.value)
const loadError = computed(() => {
  const e = query.error.value
  return e ? (e instanceof ApiError ? e.message : 'Mail and calendar accounts could not be loaded.') : null
})
const formError = computed(() => {
  const e = save.error.value ?? remove.error.value ?? toggleShared.error.value
  return e ? (e instanceof ApiError ? e.message : 'Could not save account.') : null
})
const adminFormError = computed(() => {
  const e = saveAdmin.error.value ?? removeAdmin.error.value
  return e ? (e instanceof ApiError ? e.message : 'Could not save account.') : null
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

function handleCancelEdit() {
  editing.value = null
  showPersonalForm.value = false
  save.reset()
}

function startAdminEdit(acct: MailCalAccountView) {
  saveAdmin.reset()
  removeAdmin.reset()
  adminEditing.value = acct
}

function handleCancelAdminEdit() {
  adminEditing.value = null
  showAdminForm.value = false
  saveAdmin.reset()
}
const deleteDialogDescription = computed(() =>
  deleting.value?.supportsUpstreamRevocation
    ? 'Saved credentials will be deleted, Meshstead will revoke this Google OAuth grant, and agents and arrival jobs referencing this account will no longer be able to read or send mail or calendar events with it.'
    : 'Saved credentials will be deleted and agents and arrival jobs referencing this account will no longer be able to read or send mail or calendar events with it.',
)
const adminDeleteDialogDescription = computed(() =>
  adminDeleting.value?.supportsUpstreamRevocation
    ? 'Saved credentials will be deleted, Meshstead will revoke this Google OAuth grant, and agents and shared arrival jobs referencing this organization or agent account will no longer be able to use it.'
    : 'Saved credentials will be deleted and agents and shared arrival jobs referencing this organization or agent account will no longer be able to use it.',
)
</script>

<template>
  <AdminPage
    title="Mail & Calendar"
    description="Connect personal accounts, organization shared accounts, or agent mailboxes for chats and arrival-triggered jobs."
  >
    <p v-if="loadError" data-mail-cal-load-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ loadError }}
    </p>
    <p v-if="formError && !personalFormVisible" data-mail-cal-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">
      {{ formError }}
    </p>

    <div v-if="query.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading mail and calendar accounts">
      <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${90 - n * 15}%` }" />
    </div>

    <template v-else-if="accounts.length">
      <div class="flex flex-wrap items-center justify-between gap-2">
        <h2 class="font-serif text-base font-semibold text-foreground">Your accounts</h2>
        <Button type="button" variant="outline" size="sm" data-mail-cal-add-toggle class="pointer-coarse:min-h-11" @click="editing ? handleCancelEdit() : (showPersonalForm = !showPersonalForm)">
          <Plus v-if="!personalFormVisible" data-icon="inline-start" />
          {{ personalFormVisible ? 'Hide form' : 'Add account' }}
        </Button>
      </div>
      <ul class="flex flex-col gap-3">
        <MailCalAccountCard
          v-for="acct in accounts"
          :key="acct.id"
          :account="acct"
          :busy="busy"
          :checking="checkingId === acct.id"
          :toggling-shared="togglingSharedId === acct.id"
          :toggling-access-mode="togglingAccessId === acct.id"
          :check-result="checkResults[acct.id] ?? null"
          :check-error="checkErrors[acct.id] ?? null"
          @edit="startEdit(acct)"
          @check="check.mutate({ id: acct.id, isShared: false })"
          @remove="remove.reset(); deleting = acct"
          @toggle-shared-rooms="(allow) => toggleShared.mutate({ id: acct.id, allow })"
          @change-access-mode="(mode) => changeAccessMode.mutate({ id: acct.id, mode, isShared: false })"
        />
      </ul>
    </template>

    <Empty v-else-if="query.data.value && !accounts.length" data-empty class="rounded-2xl border border-solid bg-card py-10 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><Mail class="size-5" /></EmptyMedia>
        <EmptyTitle class="font-serif text-lg font-semibold text-foreground">No mail or calendar accounts connected</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">
          Connect Google, Fastmail, iCloud, Outlook, or a custom IMAP/CalDAV/JMAP account below so agents can read mail, check schedules, or react to arrivals.
        </EmptyDescription>
      </EmptyHeader>
    </Empty>

    <MailCalAccountForm
      v-if="personalFormVisible"
      :editing="editing"
      :busy="busy || startingGoogleOAuth"
      :error="formError"
      :reset-seq="formResetSeq"
      :google-o-auth-enabled="googleOAuthEnabled"
      :is-admin="isAdmin"
      @save="handleSave"
      @start-google-o-auth="handleStartGoogleOAuth"
      @cancel="handleCancelEdit"
    />

    <section v-if="isAdmin || sharedAccounts.length" data-mail-cal-shared-section class="mt-4 flex flex-col gap-4 border-t pt-6">
      <div class="flex flex-wrap items-start justify-between gap-2">
        <div class="flex flex-col gap-1">
          <h2 class="font-serif text-lg font-semibold text-foreground">Organization &amp; agent accounts</h2>
          <p class="text-sm text-muted-foreground">
            {{ isAdmin
              ? 'Organization accounts are shared across members; agent mailboxes belong exclusively to the selected agent.'
              : "Organization and agent-owned mail & calendar accounts managed by your organization's admins." }}
          </p>
        </div>
        <Button v-if="isAdmin && sharedAccounts.length" type="button" variant="outline" size="sm" data-mail-cal-admin-add-toggle class="pointer-coarse:min-h-11" @click="adminEditing ? handleCancelAdminEdit() : (showAdminForm = !showAdminForm)">
          <Plus v-if="!adminFormVisible" data-icon="inline-start" />
          {{ adminFormVisible ? 'Hide form' : 'Add account' }}
        </Button>
      </div>

      <ul v-if="sharedAccounts.length" class="flex flex-col gap-3" data-mail-cal-shared-list>
        <MailCalAccountCard
          v-for="acct in sharedAccounts"
          :key="acct.id"
          :account="acct"
          :agent-name="agentName(acct.agentId)"
          :readonly="!isAdmin"
          :busy="adminBusy"
          :checking="checkingId === acct.id"
          :toggling-access-mode="togglingAccessId === acct.id"
          :check-result="checkResults[acct.id] ?? null"
          :check-error="checkErrors[acct.id] ?? null"
          @edit="startAdminEdit(acct)"
          @check="check.mutate({ id: acct.id, isShared: true })"
          @remove="removeAdmin.reset(); adminDeleting = acct"
          @change-access-mode="(mode) => changeAccessMode.mutate({ id: acct.id, mode, isShared: true })"
        />
      </ul>

      <MailCalAccountForm
        v-if="isAdmin && adminFormVisible"
        mode="admin"
        :agents="agents"
        :editing="adminEditing"
        :busy="adminBusy || startingGoogleOAuth"
        :error="adminFormError"
        :reset-seq="adminFormResetSeq"
        :google-o-auth-enabled="googleOAuthEnabled"
        :is-admin="isAdmin"
        @save-admin="handleAdminSave"
        @start-google-o-auth="handleStartGoogleOAuth"
        @cancel="handleCancelAdminEdit"
      />
    </section>

    <ConfirmDialog
      v-model:open="deleteDialogOpen"
      :title="`Delete '${deleting?.label ?? ''}'?`"
      :description="deleteDialogDescription"
      confirm-label="Delete account"
      confirming-label="Deleting…"
      confirm-test-id="mail-cal-confirm-delete"
      variant="destructive"
      :busy="remove.isPending.value"
      @confirm="deleting && remove.mutate(deleting.id)"
    />
    <ConfirmDialog
      v-model:open="adminDeleteDialogOpen"
      :title="`Delete '${adminDeleting?.label ?? ''}'?`"
      :description="adminDeleteDialogDescription"
      confirm-label="Delete account"
      confirming-label="Deleting…"
      confirm-test-id="mail-cal-admin-confirm-delete"
      variant="destructive"
      :busy="removeAdmin.isPending.value"
      @confirm="adminDeleting && removeAdmin.mutate(adminDeleting.id)"
    />
  </AdminPage>
</template>
