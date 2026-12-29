<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import { signInWays } from '@/features/auth/messages'
import { useSession } from '@/features/auth/store'
import type { PersonSummary } from '@/features/chat/types'
import { ApiError } from '@/shared/api/client'
import { nouns } from '@/shared/nouns'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Field, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { addPerson, deactivatePerson, erasePerson, inviteLink, listPeople, listSignIns, reactivatePerson, reissueInvite, type Role, updatePersonEmail, updatePersonRole } from '../api'
import AdminPage from '../components/AdminPage.vue'
import InviteLink from '../components/InviteLink.vue'

const queryClient = useQueryClient()
const session = useSession()

// The server's answer. When a refetch fails, the stale list stays and the error line above it says why.
const list = useQuery({ queryKey: keys.people.all(), queryFn: listPeople })
const people = computed(() => list.data.value ?? [])
// How each person signs in, by person. While it loads (or if it cannot be read) a row says nothing about it.
const signIns = useQuery({ queryKey: keys.people.signIns(), queryFn: listSignIns })
const rows = computed(() => {
  const byPerson = new Map((signIns.data.value ?? []).map((s) => [s.personId, s]))
  return people.value.map((person) => {
    const signIn = byPerson.get(person.id)
    return {
      person,
      ways: signIn ? signInWays(signIn.passkey, signIn.password) : null,
      signInName: signIn?.name ?? null,
      email: signIn?.email ?? null,
    }
  })
})
const name = ref('')
const role = ref<Role>('Member')
const email = ref('')
const invite = ref<{ personId: string; name: string; link: string; emailSent: boolean } | null>(null)

// Adding a person changes the list, so it is refetched; the invite link is the answer that only the form has.
const addPersonMutation = useMutation({
  mutationFn: (input: { displayName: string; role: Role; email: string | null }) =>
    addPerson(input.displayName, input.role, input.email),
  onSuccess: (result, input) => {
    invite.value = {
      personId: result.personId,
      name: input.displayName,
      link: inviteLink(result.inviteCode),
      emailSent: Boolean(result.emailSent),
    }
    name.value = ''
    email.value = ''
    if (result.emailSent) toast.success(`Invite email sent to ${input.email}.`)
    void queryClient.invalidateQueries({ queryKey: keys.people.root() })
  },
  onError: (e) => toast.error(`${name.value} wasn't added: ${e instanceof Error ? e.message : 'unknown error'}.`),
})
const busy = computed(() => addPersonMutation.isPending.value)

const roleHelp: Record<Role, string> = {
  Admin: 'Can manage members, agents, and rooms.',
  Member: `Standard ${nouns.org} member.`,
}

const error = computed(() =>
  list.error.value ? (list.error.value instanceof ApiError ? list.error.value.message : 'Could not load members.') : null,
)

function add() {
  addPersonMutation.mutate({ displayName: name.value.trim(), role: role.value, email: email.value.trim() || null })
}

async function newLink(person: PersonSummary, sendEmail = false) {
  try {
    const result = await reissueInvite(person.id, sendEmail)
    invite.value = {
      personId: person.id,
      name: person.displayName,
      link: inviteLink(result.inviteCode),
      emailSent: Boolean(result.emailSent),
    }
    if (sendEmail) {
      if (result.emailSent) toast.success(`Invite email sent to ${person.displayName}.`)
      else toast.info('Invite link generated (system email is not configured or failed).')
    }
  } catch (e) {
    toast.error(e instanceof ApiError ? e.message : 'Could not reissue invite.')
  }
}

const editingEmailFor = ref<string | null>(null)
const emailDraft = ref('')

function startEditEmail(personId: string, currentEmail: string | null) {
  editingEmailFor.value = personId
  emailDraft.value = currentEmail ?? ''
}

const emailMutation = useMutation({
  mutationFn: ({ personId, nextEmail }: { personId: string; nextEmail: string | null }) =>
    updatePersonEmail(personId, nextEmail),
  onSuccess: () => {
    editingEmailFor.value = null
    toast.success('Email updated.')
    void queryClient.invalidateQueries({ queryKey: keys.people.root() })
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not update email.'),
})

function saveEmail(personId: string) {
  emailMutation.mutate({ personId, nextEmail: emailDraft.value.trim() || null })
}

const confirmDeactivate = ref<PersonSummary | null>(null)

const roleMutation = useMutation({
  mutationFn: ({ personId, nextRole }: { personId: string; nextRole: Role }) => updatePersonRole(personId, nextRole),
  onSuccess: (_res, { nextRole }) => {
    toast.success(`Role updated to ${nextRole}.`)
    void queryClient.invalidateQueries({ queryKey: keys.people.root() })
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not update role.'),
})

const deactivateMutation = useMutation({
  mutationFn: (personId: string) => deactivatePerson(personId),
  onSuccess: () => {
    confirmDeactivate.value = null
    toast.success('Member deactivated.')
    void queryClient.invalidateQueries({ queryKey: keys.people.root() })
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not deactivate member.'),
})

const confirmDeactivateOpen = computed({
  get: () => confirmDeactivate.value !== null,
  set: (value: boolean) => {
    if (!value && !deactivateMutation.isPending.value) confirmDeactivate.value = null
  },
})

const reactivateMutation = useMutation({
  mutationFn: (personId: string) => reactivatePerson(personId),
  onSuccess: () => {
    toast.success('Member reactivated.')
    void queryClient.invalidateQueries({ queryKey: keys.people.root() })
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not reactivate member.'),
})

const confirmErase = ref<PersonSummary | null>(null)

const eraseMutation = useMutation({
  mutationFn: (personId: string) => erasePerson(personId),
  onSuccess: () => {
    confirmErase.value = null
    toast.success('Erasure started. Private data is being removed.')
    void queryClient.invalidateQueries({ queryKey: keys.people.root() })
    void queryClient.invalidateQueries({ queryKey: keys.groups.all() })
    void queryClient.invalidateQueries({ queryKey: keys.rooms.all() })
    void queryClient.invalidateQueries({ queryKey: keys.adminAudit.root() })
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not erase member data.'),
})

const confirmEraseOpen = computed({
  get: () => confirmErase.value !== null,
  set: (value: boolean) => {
    if (!value && !eraseMutation.isPending.value) confirmErase.value = null
  },
})
</script>

<template>
  <AdminPage title="Members" :description="`Manage ${nouns.org} members and invite links.`">
    <Card>
      <CardHeader>
        <CardTitle>Add member</CardTitle>
        <CardDescription>Creates an invite link to set up a passkey or password.</CardDescription>
      </CardHeader>
      <CardContent>
        <form @submit.prevent="add">
          <FieldGroup>
            <div class="grid gap-4 sm:grid-cols-[1fr_12rem]">
              <Field>
                <FieldLabel for="person-name">Name</FieldLabel>
                <Input id="person-name" v-model="name" maxlength="100" required />
              </Field>
              <Field>
                <FieldLabel for="person-role">Role</FieldLabel>
                <Select v-model="role">
                  <SelectTrigger id="person-role" class="w-full"><SelectValue /></SelectTrigger>
                  <SelectContent>
                    <SelectGroup>
                      <SelectItem value="Member">Member</SelectItem>
                      <SelectItem value="Admin">Admin</SelectItem>
                    </SelectGroup>
                  </SelectContent>
                </Select>
              </Field>
            </div>
            <Field>
              <FieldLabel for="person-email">Email (optional)</FieldLabel>
              <Input
                id="person-email"
                v-model="email"
                type="email"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                placeholder="member@example.com"
              />
            </Field>
            <p class="text-sm text-muted-foreground">{{ roleHelp[role] }}</p>
            <Button type="submit" size="lg" class="self-start" :disabled="busy || !name.trim()">Add and get invite link</Button>
          </FieldGroup>
        </form>
      </CardContent>
    </Card>

    <div v-if="invite" class="flex flex-col gap-2">
      <InviteLink :link="invite.link" :name="invite.name" />
      <p v-if="invite.emailSent" data-invite-email-sent role="status" class="text-sm font-medium text-status-success">
        Invite email sent.
      </p>
    </div>

    <!-- Outside the chain below, so a message can never hide the list next to it. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>

    <section class="flex flex-col gap-3">
      <h2 class="font-serif text-xl font-semibold tracking-[-0.01em]">Members</h2>
      <ul v-if="list.isPending.value" class="flex flex-col divide-y overflow-hidden rounded-2xl border bg-card shadow-soft" aria-busy="true" aria-label="Loading members">
        <li v-for="n in 3" :key="n" class="flex items-center gap-3 px-4 py-3">
          <Skeleton class="size-9 rounded-person" />
          <Skeleton class="h-4" :style="{ width: `${5 + n * 2}rem` }" />
        </li>
      </ul>
      <ul v-else class="flex flex-col divide-y overflow-hidden rounded-2xl border bg-card shadow-soft">
        <li
          v-for="{ person, ways, signInName, email: personEmail } in rows"
          :key="person.id"
          :data-person-row="person.id"
          :class="['flex flex-wrap items-center gap-x-3 gap-y-1 px-4 py-2.5', person.erasedAt ? 'opacity-60' : '']"
        >
          <SpeakerAvatar :name="person.displayName" />
          <span class="flex min-w-0 flex-1 flex-col">
            <span class="truncate font-semibold">{{ person.displayName }}</span>
            <span v-if="ways && !person.erasedAt" class="text-sm text-muted-foreground">
              <span data-sign-in>Signs in with: {{ ways }}</span>
              <template v-if="signInName">
                · <span data-sign-in-name class="font-mono">{{ signInName }}</span>
              </template>
            </span>
            <form v-if="editingEmailFor === person.id && !person.erasedAt" class="mt-1 flex flex-wrap items-center gap-1.5" @submit.prevent="saveEmail(person.id)">
              <Input
                v-model="emailDraft"
                type="email"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                placeholder="member@example.com"
                aria-label="Member email"
                class="h-8 w-52 text-sm"
              />
              <Button type="submit" size="sm" :disabled="emailMutation.isPending.value">Save</Button>
              <Button type="button" variant="ghost" size="sm" @click="editingEmailFor = null">Cancel</Button>
            </form>
            <span v-else-if="personEmail && !person.erasedAt" data-person-email class="text-sm text-muted-foreground">{{ personEmail }}</span>
          </span>
          <Badge :variant="person.role === 'Admin' ? 'default' : 'secondary'">{{ person.role }}</Badge>
          <Badge v-if="person.erasedAt" data-erased-badge variant="outline" class="border-border bg-muted text-muted-foreground">Erased</Badge>
          <Badge v-else-if="person.disabledAt" variant="destructive">Disabled</Badge>
          <div v-if="!person.erasedAt" class="flex flex-wrap items-center gap-1 max-sm:basis-full max-sm:pl-12">
            <Button
              v-if="!person.disabledAt"
              variant="ghost"
              size="sm"
              class="pointer-coarse:min-h-11"
              :disabled="roleMutation.isPending.value"
              @click="roleMutation.mutate({ personId: person.id, nextRole: person.role === 'Admin' ? 'Member' : 'Admin' })"
            >
              {{ person.role === 'Admin' ? 'Make Member' : 'Make Admin' }}
            </Button>
            <Button
              v-if="!person.disabledAt && editingEmailFor !== person.id"
              variant="ghost"
              size="sm"
              class="pointer-coarse:min-h-11"
              @click="startEditEmail(person.id, personEmail)"
            >
              {{ personEmail ? 'Edit email' : 'Add email' }}
            </Button>
            <Button v-if="!person.disabledAt" variant="ghost" size="sm" class="pointer-coarse:min-h-11" @click="newLink(person, false)">New invite link</Button>
            <Button v-if="!person.disabledAt && personEmail" variant="ghost" size="sm" class="pointer-coarse:min-h-11" @click="newLink(person, true)">Send invite email</Button>
            <Button
              v-if="!person.disabledAt"
              variant="ghost"
              size="sm"
              class="text-destructive hover:bg-destructive/10 hover:text-destructive pointer-coarse:min-h-11"
              :disabled="deactivateMutation.isPending.value"
              @click="confirmDeactivate = person"
            >
              Deactivate
            </Button>
            <template v-else>
              <Button
                variant="ghost"
                size="sm"
                class="pointer-coarse:min-h-11"
                :disabled="reactivateMutation.isPending.value"
                @click="reactivateMutation.mutate(person.id)"
              >
                Reactivate
              </Button>
              <Button
                v-if="person.id !== session.me?.personId"
                variant="ghost"
                size="sm"
                data-testid="person-erase"
                class="text-destructive hover:bg-destructive/10 hover:text-destructive pointer-coarse:min-h-11"
                :disabled="eraseMutation.isPending.value"
                @click="confirmErase = person"
              >
                Erase data
              </Button>
            </template>
          </div>
        </li>
      </ul>
    </section>

    <ConfirmDialog
      v-model:open="confirmDeactivateOpen"
      :title="`Deactivate ${confirmDeactivate?.displayName ?? 'member'}?`"
      description="They will be signed out, their personal API keys will be revoked, and they will be removed from shared rooms."
      confirm-label="Deactivate"
      confirming-label="Deactivating…"
      variant="destructive"
      :busy="deactivateMutation.isPending.value"
      confirm-test-id="confirm-deactivate-person"
      @confirm="confirmDeactivate && deactivateMutation.mutate(confirmDeactivate.id)"
    />

    <ConfirmDialog
      v-model:open="confirmEraseOpen"
      :title="`Erase ${confirmErase?.displayName ?? 'member'}'s data?`"
      description="This permanently erases their private 1:1 chats, workspaces, memories, scheduled jobs, personal apps, knowledge collections, personal boards, paired personal devices, and sign-in credentials. In shared rooms, their message text and shared files remain visible to room members with the author shown as &quot;Deleted user&quot;; direct chats with remaining members are kept archived. Database and workspace backups (standard pg_dump and volume archives unless encrypted by your host) retain point-in-time snapshots until backup retention expires. This cannot be undone and the account cannot be reactivated."
      confirm-label="Erase permanently"
      confirming-label="Erasing…"
      variant="destructive"
      :busy="eraseMutation.isPending.value"
      confirm-test-id="confirm-erase-person"
      @confirm="confirmErase && eraseMutation.mutate(confirmErase.id)"
    />
  </AdminPage>
</template>
