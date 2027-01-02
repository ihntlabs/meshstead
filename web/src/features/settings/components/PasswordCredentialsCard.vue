<script setup lang="ts">
import { shallowRef } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import SecretInput from '@/shared/ui/SecretInput.vue'
import type { MySignIn } from '../signInApi'

type PasswordForm = 'change' | 'rename' | 'add' | 'removePassword'

defineProps<{
  info: MySignIn
  passwordBusy: PasswordForm | null
  reverifyBusy: boolean
  passwordErrors: Partial<Record<PasswordForm, string>>
  submitChangePassword: () => Promise<void>
  submitRenameSignIn: () => Promise<void>
  submitAddPassword: () => Promise<void>
}>()

const emit = defineEmits<{
  requestRemovePassword: []
}>()

const currentPassword = defineModel<string>('currentPassword', { required: true })
const nextPassword = defineModel<string>('nextPassword', { required: true })
const renameTo = defineModel<string>('renameTo', { required: true })
const renamePassword = defineModel<string>('renamePassword', { required: true })
const addName = defineModel<string>('addName', { required: true })
const addPasswordText = defineModel<string>('addPasswordText', { required: true })

const activePasswordPanel = shallowRef<'change' | 'rename' | null>(null)

function togglePasswordPanel(panel: 'change' | 'rename') {
  activePasswordPanel.value = activePasswordPanel.value === panel ? null : panel
}

async function handleSubmitChangePassword(submit: () => Promise<void>, errors: Partial<Record<PasswordForm, string>>) {
  await submit()
  if (!errors.change) activePasswordPanel.value = null
}

async function handleSubmitRename(submit: () => Promise<void>, errors: Partial<Record<PasswordForm, string>>) {
  await submit()
  if (!errors.rename) activePasswordPanel.value = null
}
</script>

<template>
  <Card v-if="info.password && (!info.ssoOnly || info.canRemovePassword)" data-card="password-credentials">
    <CardHeader class="flex flex-row flex-wrap items-start justify-between gap-3">
      <div class="flex flex-col gap-1">
        <div class="flex flex-wrap items-center gap-2">
          <CardTitle>Password &amp; username</CardTitle>
          <Badge variant="outline" class="border-status-success/40 bg-status-success/10 text-status-success">Active</Badge>
        </div>
        <CardDescription>
          <template v-if="info.name">
            Signed in locally as <span class="font-mono text-foreground">{{ info.name }}</span>.
          </template>
          <template v-else>
            Password sign-in is enabled on your account.
          </template>
        </CardDescription>
      </div>
      <div class="flex flex-wrap gap-2">
        <template v-if="!info.ssoOnly">
          <Button
            type="button"
            variant="outline"
            size="sm"
            class="min-h-11 sm:min-h-9"
            data-open-change-password
            :disabled="passwordBusy !== null"
            @click="togglePasswordPanel('change')"
          >
            {{ activePasswordPanel === 'change' ? 'Close' : 'Change password' }}
          </Button>
          <Button
            type="button"
            variant="outline"
            size="sm"
            class="min-h-11 sm:min-h-9"
            data-open-rename
            :disabled="passwordBusy !== null"
            @click="togglePasswordPanel('rename')"
          >
            {{ activePasswordPanel === 'rename' ? 'Close' : 'Change username' }}
          </Button>
        </template>
        <Button
          v-if="info.canRemovePassword"
          type="button"
          variant="outline"
          size="sm"
          class="min-h-11 text-destructive hover:bg-destructive/10 sm:min-h-9"
          data-remove-password
          :disabled="passwordBusy !== null"
          @click="emit('requestRemovePassword')"
        >
          Remove password
        </Button>
      </div>
    </CardHeader>

    <CardContent v-if="activePasswordPanel || passwordErrors.removePassword" class="flex flex-col gap-4">
      <form
        v-if="activePasswordPanel === 'change' && !info.ssoOnly"
        data-form="change"
        class="flex flex-col gap-4 rounded-xl border border-border bg-secondary/30 p-3.5"
        @submit.prevent="handleSubmitChangePassword(submitChangePassword, passwordErrors)"
      >
        <!-- So a browser saves the new password under this sign-in name, not another saved one. -->
        <input type="text" autocomplete="username" :value="info.name" hidden readonly />
        <FieldGroup>
          <Field>
            <FieldLabel for="current-password">Current password</FieldLabel>
            <SecretInput id="current-password" v-model="currentPassword" autocomplete="current-password" required />
          </Field>
          <Field>
            <FieldLabel for="new-password">New password</FieldLabel>
            <SecretInput id="new-password" v-model="nextPassword" autocomplete="new-password" maxlength="128" required />
            <FieldDescription>At least 10 characters.</FieldDescription>
          </Field>
        </FieldGroup>
        <p v-if="passwordErrors.change" data-error role="alert" class="text-sm font-semibold text-destructive">{{ passwordErrors.change }}</p>
        <div class="flex flex-wrap gap-2">
          <Button type="submit" size="sm" class="min-h-11 sm:min-h-9" :disabled="passwordBusy !== null">Change password</Button>
          <Button type="button" variant="ghost" size="sm" class="min-h-11 sm:min-h-9" :disabled="passwordBusy !== null" @click="activePasswordPanel = null">Cancel</Button>
        </div>
      </form>

      <form
        v-if="activePasswordPanel === 'rename' && !info.ssoOnly"
        data-form="rename"
        class="flex flex-col gap-4 rounded-xl border border-border bg-secondary/30 p-3.5"
        @submit.prevent="handleSubmitRename(submitRenameSignIn, passwordErrors)"
      >
        <FieldGroup>
          <Field>
            <FieldLabel for="rename-name">New username</FieldLabel>
            <Input id="rename-name" v-model="renameTo" autocomplete="username" autocorrect="off" autocapitalize="none" spellcheck="false" maxlength="32" required />
          </Field>
          <Field>
            <FieldLabel for="rename-password">Current password</FieldLabel>
            <SecretInput id="rename-password" v-model="renamePassword" autocomplete="current-password" required />
          </Field>
        </FieldGroup>
        <p v-if="passwordErrors.rename" data-error role="alert" class="text-sm font-semibold text-destructive">{{ passwordErrors.rename }}</p>
        <div class="flex flex-wrap gap-2">
          <Button type="submit" size="sm" class="min-h-11 sm:min-h-9" :disabled="passwordBusy !== null">Change username</Button>
          <Button type="button" variant="ghost" size="sm" class="min-h-11 sm:min-h-9" :disabled="passwordBusy !== null" @click="activePasswordPanel = null">Cancel</Button>
        </div>
      </form>

      <p v-if="passwordErrors.removePassword" data-error role="alert" class="text-sm font-semibold text-destructive">
        {{ passwordErrors.removePassword }}
      </p>
    </CardContent>
  </Card>

  <Card v-else-if="!info.password && !info.ssoOnly">
    <CardHeader><CardTitle>Add username and password</CardTitle></CardHeader>
    <CardContent>
      <form data-form="add" class="flex flex-col gap-4" @submit.prevent="submitAddPassword">
        <FieldGroup>
          <Field>
            <FieldLabel for="add-name">Username</FieldLabel>
            <Input id="add-name" v-model="addName" autocomplete="username" autocorrect="off" autocapitalize="none" spellcheck="false" maxlength="32" required />
          </Field>
          <Field>
            <FieldLabel for="add-password">Password</FieldLabel>
            <SecretInput id="add-password" v-model="addPasswordText" autocomplete="new-password" maxlength="128" required />
            <FieldDescription>At least 10 characters.</FieldDescription>
          </Field>
        </FieldGroup>
        <p v-if="passwordErrors.add" data-error role="alert" class="text-sm font-semibold text-destructive">{{ passwordErrors.add }}</p>
        <Button type="submit" class="self-start min-h-11 sm:min-h-9" :disabled="passwordBusy !== null || reverifyBusy">Add a password</Button>
      </form>
    </CardContent>
  </Card>
</template>
