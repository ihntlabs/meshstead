<script setup lang="ts">
import { useMutation, useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref } from 'vue'
import { toast } from 'vue-sonner'
import { signInWays } from '@/features/auth/messages'
import type { PersonSummary } from '@/features/chat/types'
import { ApiError } from '@/shared/api/client'
import { nouns } from '@/shared/nouns'
import { keys } from '@/shared/query/keys'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Field, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { addPerson, deactivatePerson, inviteLink, listPeople, listSignIns, reactivatePerson, reissueInvite, type Role, updatePersonRole } from '../api'
import AdminPage from '../components/AdminPage.vue'
import InviteLink from '../components/InviteLink.vue'

const queryClient = useQueryClient()

// The server's answer. When a refetch fails, the stale list stays and the error line above it says why.
const list = useQuery({ queryKey: keys.people.all(), queryFn: listPeople })
const people = computed(() => list.data.value ?? [])
// How each person signs in, by person. While it loads (or if it cannot be read) a row says nothing about it.
const signIns = useQuery({ queryKey: keys.people.signIns(), queryFn: listSignIns })
const rows = computed(() => {
  const byPerson = new Map((signIns.data.value ?? []).map((s) => [s.personId, s]))
  return people.value.map((person) => {
    const signIn = byPerson.get(person.id)
    return { person, ways: signIn ? signInWays(signIn.passkey, signIn.password) : null, signInName: signIn?.name ?? null }
  })
})
const name = ref('')
const role = ref<Role>('Member')
const invite = ref<{ personId: string; name: string; link: string } | null>(null)

// Adding a person changes the list, so it is refetched; the invite link is the answer that only the form has.
const addPersonMutation = useMutation({
  mutationFn: (input: { displayName: string; role: Role }) => addPerson(input.displayName, input.role),
  onSuccess: (result, input) => {
    invite.value = { personId: result.personId, name: input.displayName, link: inviteLink(result.inviteCode) }
    name.value = ''
    void queryClient.invalidateQueries({ queryKey: keys.people.root() })
  },
  onError: (e) => toast.error(`${name.value} wasn't added: ${e instanceof Error ? e.message : 'unknown error'}.`),
})
const busy = computed(() => addPersonMutation.isPending.value)

const roleHelp: Record<Role, string> = {
  Admin: 'Can add people, agents and rooms.',
  Member: `A full part of the ${nouns.org}.`,
}

const error = computed(() =>
  list.error.value ? (list.error.value instanceof ApiError ? list.error.value.message : 'It could not be loaded.') : null,
)

function add() {
  addPersonMutation.mutate({ displayName: name.value.trim(), role: role.value })
}

async function newLink(person: PersonSummary) {
  const result = await reissueInvite(person.id)
  invite.value = { personId: person.id, name: person.displayName, link: inviteLink(result.inviteCode) }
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
    toast.success('Person deactivated.')
    void queryClient.invalidateQueries({ queryKey: keys.people.root() })
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not deactivate person.'),
})

const reactivateMutation = useMutation({
  mutationFn: (personId: string) => reactivatePerson(personId),
  onSuccess: () => {
    toast.success('Person reactivated.')
    void queryClient.invalidateQueries({ queryKey: keys.people.root() })
  },
  onError: (e) => toast.error(e instanceof ApiError ? e.message : 'Could not reactivate person.'),
})
</script>

<template>
  <AdminPage title="People" :description="`Everyone in your ${nouns.org}, and invite links for newcomers.`">
    <Card>
      <CardHeader>
        <CardTitle>Add a person</CardTitle>
        <CardDescription>They get an invite link to set up a passkey or a password on their own device.</CardDescription>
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
            <p class="text-sm text-muted-foreground">{{ roleHelp[role] }}</p>
            <Button type="submit" size="lg" class="self-start" :disabled="busy || !name.trim()">Add and get invite link</Button>
          </FieldGroup>
        </form>
      </CardContent>
    </Card>

    <InviteLink v-if="invite" :link="invite.link" :name="invite.name" />

    <!-- Outside the chain below, so a message can never hide the list next to it. -->
    <p v-if="error" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ error }}</p>

    <section class="flex flex-col gap-3">
      <h2 class="font-serif text-xl font-semibold tracking-[-0.01em]">In the {{ nouns.org }}</h2>
      <ul v-if="list.isPending.value" class="flex flex-col divide-y overflow-hidden rounded-2xl border bg-card shadow-soft" aria-busy="true" aria-label="Loading people">
        <li v-for="n in 3" :key="n" class="flex items-center gap-3 px-4 py-3">
          <Skeleton class="size-9 rounded-person" />
          <Skeleton class="h-4" :style="{ width: `${5 + n * 2}rem` }" />
        </li>
      </ul>
      <ul v-else class="flex flex-col divide-y overflow-hidden rounded-2xl border bg-card shadow-soft">
        <li v-for="{ person, ways, signInName } in rows" :key="person.id" class="flex flex-wrap items-center gap-x-3 gap-y-1 px-4 py-2.5">
          <SpeakerAvatar :name="person.displayName" />
          <span class="flex min-w-0 flex-1 flex-col">
            <span class="truncate font-semibold">{{ person.displayName }}</span>
            <span class="text-sm text-muted-foreground">{{ roleHelp[person.role] }}</span>
            <span v-if="ways" class="text-sm text-muted-foreground">
              <span data-sign-in>Signs in with: {{ ways }}</span>
              <template v-if="signInName">
                · <span data-sign-in-name class="font-mono">{{ signInName }}</span>
              </template>
            </span>
          </span>
          <Badge :variant="person.role === 'Admin' ? 'default' : 'secondary'">{{ person.role }}</Badge>
          <Badge v-if="person.disabledAt" variant="destructive">Disabled</Badge>
          <div class="flex flex-wrap items-center gap-1 max-sm:basis-full max-sm:pl-12">
            <Button
              v-if="!person.disabledAt"
              variant="ghost"
              size="sm"
              :disabled="roleMutation.isPending.value"
              @click="roleMutation.mutate({ personId: person.id, nextRole: person.role === 'Admin' ? 'Member' : 'Admin' })"
            >
              {{ person.role === 'Admin' ? 'Make Member' : 'Make Admin' }}
            </Button>
            <Button v-if="!person.disabledAt" variant="ghost" size="sm" @click="newLink(person)">New sign-in link</Button>
            <Button
              v-if="!person.disabledAt"
              variant="ghost"
              size="sm"
              class="text-destructive hover:text-destructive"
              :disabled="deactivateMutation.isPending.value"
              @click="confirmDeactivate = person"
            >
              Deactivate
            </Button>
            <Button
              v-else
              variant="ghost"
              size="sm"
              :disabled="reactivateMutation.isPending.value"
              @click="reactivateMutation.mutate(person.id)"
            >
              Reactivate
            </Button>
          </div>
        </li>
      </ul>
    </section>

    <Dialog :open="confirmDeactivate !== null" @update:open="(now) => { if (!now) confirmDeactivate = null }">
      <DialogContent class="sm:max-w-md">
        <DialogHeader>
          <DialogTitle>Deactivate {{ confirmDeactivate?.displayName }}?</DialogTitle>
          <DialogDescription>
            They will be signed out, their personal API keys will be revoked, and they will be removed from shared rooms.
          </DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button type="button" variant="outline" @click="confirmDeactivate = null">Cancel</Button>
          <Button
            type="button"
            variant="destructive"
            data-confirm-deactivate
            :disabled="deactivateMutation.isPending.value"
            @click="confirmDeactivate && deactivateMutation.mutate(confirmDeactivate.id)"
          >
            Deactivate
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </AdminPage>
</template>
