<script setup lang="ts">
import { KeyRound } from '@lucide/vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, ref, watch } from 'vue'
import { toast } from 'vue-sonner'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { signInWithPasskey } from '@/features/auth/api'
import { passkeyErrorMessage, problemMessage, signInWays } from '@/features/auth/messages'
import { ApiError } from '@/shared/api/client'
import { keys } from '@/shared/query/keys'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardHeader, CardTitle } from '@/shared/ui/card'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Skeleton } from '@/shared/ui/skeleton'
import { Spinner } from '@/shared/ui/spinner'
import { addPassword, changePassword, getMySignIn, renameSignIn } from '../signInApi'
import { getMyOidcStatus, startLinkOidc, unlinkOidc } from '@/features/auth/oidcApi'
import { syncPushOnBoot } from '@/shared/push/pushClient'

const queryClient = useQueryClient()
const mine = useQuery({ queryKey: keys.signIn.mine(), queryFn: getMySignIn })
const info = computed(() => mine.data.value)
const oidcQuery = useQuery({ queryKey: keys.signIn.oidc(), queryFn: getMyOidcStatus, retry: false })
const oidcInfo = computed(() => oidcQuery.data.value)
const oidcBusy = ref(false)
const oidcError = ref('')

const loadError = computed(() => {
  const e = mine.error.value
  if (!e) return null
  return e instanceof ApiError ? e.message : 'How you sign in could not be loaded.'
})

// The typed passwords live only in these page-local refs: never in a query key, a mutation's cached variables or the query cache, and
// cleared after every try.
const current = ref('')
const next = ref('')
const renameTo = ref('')
const renamePassword = ref('')
const addName = ref('')
const addPasswordText = ref('')

// The name a passkey-only person is offered, once it is known; their own edits are not overwritten by a refetch.
watch(
  info,
  (now, before) => {
    if (now && !before && !addName.value) addName.value = now.suggested
  },
  { immediate: true },
)

type Form = 'change' | 'rename' | 'add'
const busy = ref<Form | null>(null)
const verifying = ref(false)
const needsPasskeyVerify = ref(false)
const errors = ref<Partial<Record<Form, string>>>({})

const showPasskeyVerify = computed(() =>
  Boolean(info.value?.passkey && !info.value?.password && (info.value?.recentSignIn === false || needsPasskeyVerify.value)),
)

async function send(form: Form, step: () => Promise<void>, done: string, clear: () => void) {
  if (busy.value || verifying.value) return
  busy.value = form
  errors.value = {}
  try {
    await step()
    toast.success(done)
    void syncPushOnBoot()
    await queryClient.invalidateQueries({ queryKey: keys.signIn.root() })
  } catch (e) {
    if (e instanceof ApiError && e.status === 403 && form === 'add' && info.value?.passkey) {
      needsPasskeyVerify.value = true
    }
    errors.value = { [form]: problemMessage(e) }
  } finally {
    clear()
    busy.value = null
  }
}

async function verifyPasskey() {
  if (busy.value || verifying.value) return
  verifying.value = true
  errors.value = {}
  try {
    await signInWithPasskey()
    void syncPushOnBoot()
    await queryClient.invalidateQueries({ queryKey: keys.signIn.root() })
    needsPasskeyVerify.value = false
    toast.success('Passkey verified. You can now add a password.')
  } catch (e) {
    errors.value = { add: passkeyErrorMessage(e, 'use') }
  } finally {
    verifying.value = false
  }
}

const change = () =>
  send('change', () => changePassword(current.value, next.value), 'Password changed. You are signed out everywhere else.', () => {
    current.value = ''
    next.value = ''
  })

const rename = () =>
  send('rename', () => renameSignIn(renameTo.value.trim(), renamePassword.value), 'Sign-in name changed. You are signed out everywhere else.', () => {
    renamePassword.value = ''
  })

const add = () =>
  send('add', () => addPassword(addName.value.trim(), addPasswordText.value), 'Password added. You are signed out everywhere else.', () => {
    addPasswordText.value = ''
  })

async function linkOidc() {
  if (oidcBusy.value) return
  oidcBusy.value = true
  oidcError.value = ''
  try {
    const { authorizeUrl } = await startLinkOidc('/settings/sign-in')
    window.location.assign(authorizeUrl)
  } catch (e) {
    oidcError.value = problemMessage(e)
    oidcBusy.value = false
  }
}

async function doUnlinkOidc() {
  if (oidcBusy.value) return
  oidcBusy.value = true
  oidcError.value = ''
  try {
    await unlinkOidc()
    toast.success('Single sign-on unlinked.')
    await queryClient.invalidateQueries({ queryKey: keys.signIn.root() })
  } catch (e) {
    oidcError.value = problemMessage(e)
  } finally {
    oidcBusy.value = false
  }
}
</script>

<template>
  <AdminPage title="Sign-in" description="How you sign in to Meshstead, and your sign-in name and password.">
    <p v-if="loadError" data-error role="alert" class="rounded-2xl border border-destructive/40 bg-destructive/10 px-4 py-3 text-sm font-semibold text-destructive">{{ loadError }}</p>

    <div v-if="mine.isPending.value" class="flex flex-col gap-3 rounded-2xl border bg-card p-4 shadow-soft" aria-busy="true" aria-label="Loading how you sign in">
      <Skeleton v-for="n in 2" :key="n" class="h-5" :style="{ width: `${100 - n * 20}%` }" />
    </div>

    <template v-else-if="info">
      <div class="flex flex-col gap-1 rounded-2xl border bg-card p-4 shadow-soft sm:p-5">
        <p class="text-[0.9375rem]">You sign in with: {{ signInWays(info.passkey, info.password, Boolean(oidcInfo?.linked)) }}</p>
        <p v-if="info.name" class="text-sm text-muted-foreground">Sign-in name: <span class="font-mono">{{ info.name }}</span></p>
      </div>

      <template v-if="info.password">
        <Card>
          <CardHeader><CardTitle>Change your password</CardTitle></CardHeader>
          <CardContent>
            <form data-form="change" class="flex flex-col gap-4" @submit.prevent="change">
              <!-- So a browser saves the new password under this sign-in name, not another saved one. -->
              <input type="text" autocomplete="username" :value="info.name" hidden readonly />
              <FieldGroup>
                <Field>
                  <FieldLabel for="current-password">Current password</FieldLabel>
                  <Input id="current-password" v-model="current" type="password" autocomplete="current-password" required />
                </Field>
                <Field>
                  <FieldLabel for="new-password">New password</FieldLabel>
                  <Input id="new-password" v-model="next" type="password" autocomplete="new-password" maxlength="128" required />
                  <FieldDescription>At least 10 characters. A few words together works well.</FieldDescription>
                </Field>
              </FieldGroup>
              <p v-if="errors.change" data-error role="alert" class="text-sm font-semibold text-destructive">{{ errors.change }}</p>
              <Button type="submit" class="self-start" :disabled="busy !== null">Change password</Button>
            </form>
          </CardContent>
        </Card>

        <Card>
          <CardHeader><CardTitle>Change your sign-in name</CardTitle></CardHeader>
          <CardContent>
            <form data-form="rename" class="flex flex-col gap-4" @submit.prevent="rename">
              <FieldGroup>
                <Field>
                  <FieldLabel for="rename-name">New sign-in name</FieldLabel>
                  <Input id="rename-name" v-model="renameTo" autocomplete="username" autocapitalize="none" spellcheck="false" maxlength="32" required />
                </Field>
                <Field>
                  <FieldLabel for="rename-password">Current password</FieldLabel>
                  <Input id="rename-password" v-model="renamePassword" type="password" autocomplete="current-password" required />
                </Field>
              </FieldGroup>
              <p v-if="errors.rename" data-error role="alert" class="text-sm font-semibold text-destructive">{{ errors.rename }}</p>
              <Button type="submit" class="self-start" :disabled="busy !== null">Change sign-in name</Button>
            </form>
          </CardContent>
        </Card>
      </template>

      <Card v-else>
        <CardHeader><CardTitle>Add a name and password</CardTitle></CardHeader>
        <CardContent>
          <form data-form="add" class="flex flex-col gap-4" @submit.prevent="add">
            <FieldGroup>
              <Field>
                <FieldLabel for="add-name">Sign-in name</FieldLabel>
                <Input id="add-name" v-model="addName" autocomplete="username" autocapitalize="none" spellcheck="false" maxlength="32" required />
              </Field>
              <Field>
                <FieldLabel for="add-password">Password</FieldLabel>
                <Input id="add-password" v-model="addPasswordText" type="password" autocomplete="new-password" maxlength="128" required />
                <FieldDescription>At least 10 characters. A few words together works well.</FieldDescription>
              </Field>
            </FieldGroup>
            <div
              v-if="showPasskeyVerify"
              data-passkey-verify
              class="flex flex-col gap-3 rounded-xl border border-border bg-secondary/40 px-3.5 py-3 sm:flex-row sm:items-center sm:justify-between"
            >
              <p class="text-sm leading-relaxed text-muted-foreground">Confirm your passkey before adding a password.</p>
              <Button
                type="button"
                variant="outline"
                data-verify-passkey
                class="shrink-0"
                :disabled="busy !== null || verifying"
                @click="verifyPasskey"
              >
                <Spinner v-if="verifying" data-icon="inline-start" />
                <KeyRound v-else data-icon="inline-start" />
                Verify with passkey
              </Button>
            </div>
            <p v-if="errors.add" data-error role="alert" class="text-sm font-semibold text-destructive">{{ errors.add }}</p>
            <Button type="submit" class="self-start" :disabled="busy !== null || verifying">Add a password</Button>
          </form>
        </CardContent>
      </Card>

      <Card v-if="oidcInfo && (oidcInfo.providerEnabled || oidcInfo.linked)" data-card="oidc">
        <CardHeader><CardTitle>{{ oidcInfo.providerDisplayName || 'Single sign-on' }}</CardTitle></CardHeader>
        <CardContent class="flex flex-col gap-3">
          <template v-if="oidcInfo.linked">
            <p class="text-sm text-muted-foreground">
              Linked account:
              <span class="font-medium text-foreground">{{ oidcInfo.email || oidcInfo.displayName || 'Connected' }}</span>
            </p>
            <p v-if="!oidcInfo.canUnlink" class="text-xs text-muted-foreground">
              Add a password or passkey before unlinking single sign-on.
            </p>
            <p v-if="oidcError" data-error role="alert" class="text-sm font-semibold text-destructive">{{ oidcError }}</p>
            <Button
              type="button"
              variant="outline"
              class="self-start"
              data-oidc-unlink
              :disabled="!oidcInfo.canUnlink || oidcBusy"
              @click="doUnlinkOidc"
            >
              Unlink single sign-on
            </Button>
          </template>
          <template v-else>
            <p class="text-sm text-muted-foreground">
              Link your {{ oidcInfo.providerDisplayName || 'SSO' }} account so you can sign in with it.
            </p>
            <p v-if="oidcError" data-error role="alert" class="text-sm font-semibold text-destructive">{{ oidcError }}</p>
            <Button
              type="button"
              variant="outline"
              class="self-start"
              data-oidc-link
              :disabled="oidcBusy"
              @click="linkOidc"
            >
              Link {{ oidcInfo.providerDisplayName || 'Single sign-on' }}
            </Button>
          </template>
        </CardContent>
      </Card>
    </template>
  </AdminPage>
</template>
