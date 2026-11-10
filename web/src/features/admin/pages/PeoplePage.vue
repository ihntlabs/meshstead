<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { toast } from 'vue-sonner'
import type { PersonSummary } from '@/features/chat/types'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Field, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Select, SelectContent, SelectGroup, SelectItem, SelectTrigger, SelectValue } from '@/shared/ui/select'
import { addPerson, inviteLink, listPeople, reissueInvite, type Role } from '../api'
import AdminPage from '../components/AdminPage.vue'
import InviteLink from '../components/InviteLink.vue'

const people = ref<PersonSummary[]>([])
const name = ref('')
const role = ref<Role>('Member')
const busy = ref(false)
const invite = ref<{ personId: string; name: string; link: string } | null>(null)

const roleHelp: Record<Role, string> = {
  Admin: 'Can add people, agents and rooms.',
  Member: 'A full part of the circle.',
  Guest: "Sees only what's marked for guests.",
}

onMounted(async () => (people.value = await listPeople()))

async function add() {
  busy.value = true
  try {
    const result = await addPerson(name.value.trim(), role.value)
    invite.value = { personId: result.personId, name: name.value.trim(), link: inviteLink(result.inviteCode) }
    name.value = ''
    people.value = await listPeople()
  } catch (e) {
    toast.error(`${name.value} wasn't added: ${e instanceof Error ? e.message : 'unknown error'}.`)
  } finally {
    busy.value = false
  }
}

async function newLink(person: PersonSummary) {
  const result = await reissueInvite(person.id)
  invite.value = { personId: person.id, name: person.displayName, link: inviteLink(result.inviteCode) }
}
</script>

<template>
  <AdminPage title="People" description="Everyone in your circle, and invite links for newcomers.">
    <Card>
      <CardHeader>
        <CardTitle>Add a person</CardTitle>
        <CardDescription>They get an invite link to set up a passkey on their own device.</CardDescription>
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
                      <SelectItem value="Guest">Guest</SelectItem>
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

    <section class="flex flex-col gap-2">
      <h2 class="font-serif text-xl font-semibold">In the circle</h2>
      <ul class="flex flex-col divide-y rounded-xl border bg-card">
        <li v-for="person in people" :key="person.id" class="flex items-center gap-3 px-4 py-3">
          <span class="min-w-0 flex-1 truncate font-semibold">{{ person.displayName }}</span>
          <Badge :variant="person.role === 'Admin' ? 'default' : 'secondary'">{{ person.role }}</Badge>
          <Button variant="ghost" size="sm" @click="newLink(person)">New invite link</Button>
        </li>
      </ul>
    </section>
  </AdminPage>
</template>
