<script setup lang="ts">
import type { PersonSummary } from '@/features/chat/types'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Input } from '@/shared/ui/input'
import SpeakerAvatar from '@/shared/ui/SpeakerAvatar.vue'
import type { Role } from '../api'

defineProps<{
  person: PersonSummary
  ways: string | null
  signInName: string | null
  email: string | null
  totpEnabled: boolean
  isSelf: boolean
  editingEmail: boolean
  roleBusy: boolean
  emailBusy: boolean
  deactivateBusy: boolean
  reactivateBusy: boolean
  eraseBusy: boolean
  resetTotpBusy: boolean
}>()

const emit = defineEmits<{
  changeRole: [nextRole: Role]
  startEditEmail: []
  saveEmail: []
  cancelEditEmail: []
  newInvite: [sendEmail: boolean]
  deactivate: []
  reactivate: []
  erase: []
  resetTotp: []
}>()

const emailDraft = defineModel<string>('emailDraft', { required: true })
</script>

<template>
  <li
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
      <form v-if="editingEmail && !person.erasedAt" class="mt-1 flex flex-wrap items-center gap-1.5" @submit.prevent="emit('saveEmail')">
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
        <Button type="submit" size="sm" class="pointer-coarse:min-h-11" :disabled="emailBusy">Save</Button>
        <Button type="button" variant="ghost" size="sm" class="pointer-coarse:min-h-11" @click="emit('cancelEditEmail')">Cancel</Button>
      </form>
      <span v-else-if="email && !person.erasedAt" data-person-email class="text-sm text-muted-foreground">{{ email }}</span>
    </span>
    <Badge :variant="person.role === 'Admin' ? 'default' : 'secondary'">{{ person.role }}</Badge>
    <Badge
      v-if="totpEnabled && !person.erasedAt"
      data-person-2fa-badge
      variant="outline"
      class="border-status-success/40 bg-status-success/10 text-status-success"
    >
      2FA
    </Badge>
    <Badge v-if="person.erasedAt" data-erased-badge variant="outline" class="border-border bg-muted text-muted-foreground">Erased</Badge>
    <Badge v-else-if="person.disabledAt" variant="destructive">Disabled</Badge>
    <div v-if="!person.erasedAt" class="flex flex-wrap items-center gap-1 max-sm:basis-full max-sm:pl-12">
      <Button
        v-if="!person.disabledAt"
        variant="ghost"
        size="sm"
        class="pointer-coarse:min-h-11"
        :disabled="roleBusy"
        @click="emit('changeRole', person.role === 'Admin' ? 'Member' : 'Admin')"
      >
        {{ person.role === 'Admin' ? 'Make Member' : 'Make Admin' }}
      </Button>
      <Button
        v-if="!person.disabledAt && !editingEmail"
        variant="ghost"
        size="sm"
        class="pointer-coarse:min-h-11"
        @click="emit('startEditEmail')"
      >
        {{ email ? 'Edit email' : 'Add email' }}
      </Button>
      <Button v-if="!person.disabledAt" variant="ghost" size="sm" class="pointer-coarse:min-h-11" @click="emit('newInvite', false)">
        New invite link
      </Button>
      <Button v-if="!person.disabledAt && email" variant="ghost" size="sm" class="pointer-coarse:min-h-11" @click="emit('newInvite', true)">
        Send invite email
      </Button>
      <Button
        v-if="totpEnabled && !isSelf"
        variant="ghost"
        size="sm"
        data-testid="person-reset-totp"
        class="text-destructive hover:bg-destructive/10 hover:text-destructive pointer-coarse:min-h-11"
        :disabled="resetTotpBusy"
        @click="emit('resetTotp')"
      >
        Reset 2FA
      </Button>
      <Button
        v-if="!person.disabledAt"
        variant="ghost"
        size="sm"
        class="text-destructive hover:bg-destructive/10 hover:text-destructive pointer-coarse:min-h-11"
        :disabled="deactivateBusy"
        @click="emit('deactivate')"
      >
        Deactivate
      </Button>
      <template v-else>
        <Button
          variant="ghost"
          size="sm"
          class="pointer-coarse:min-h-11"
          :disabled="reactivateBusy"
          @click="emit('reactivate')"
        >
          Reactivate
        </Button>
        <Button
          v-if="!isSelf"
          variant="ghost"
          size="sm"
          data-testid="person-erase"
          class="text-destructive hover:bg-destructive/10 hover:text-destructive pointer-coarse:min-h-11"
          :disabled="eraseBusy"
          @click="emit('erase')"
        >
          Erase data
        </Button>
      </template>
    </div>
  </li>
</template>
