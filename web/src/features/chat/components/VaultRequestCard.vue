<script setup lang="ts">
import { Check, Eye, EyeOff, KeyRound, Lock, X } from '@lucide/vue'
import { computed, ref, useId, watch } from 'vue'
import { Alert } from '@/shared/ui/alert'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Input } from '@/shared/ui/input'
import { Label } from '@/shared/ui/label'
import type { VaultRequest, VaultSubmitPayload } from '../types'

const props = defineProps<{
  vaultRequest: VaultRequest
  agentName: string
  busy?: boolean
  error?: string | null
}>()

const emit = defineEmits<{
  submit: [payload: VaultSubmitPayload]
  cancel: []
}>()

const id = useId()
const usernameId = `${id}-username`
const passwordId = `${id}-password`
const tokenId = `${id}-token`

const username = ref('')
const password = ref('')
const token = ref('')
const showSecret = ref(false)
const localError = ref<string | null>(null)

const hasUsername = computed(() => props.vaultRequest.fields.includes('username'))
const hasPassword = computed(() => props.vaultRequest.fields.includes('password'))
const hasToken = computed(() => props.vaultRequest.fields.includes('token'))

const heading = computed(() =>
  hasToken.value && !hasUsername.value && !hasPassword.value
    ? `Credentials for ${props.vaultRequest.serviceName}`
    : `Sign in to ${props.vaultRequest.serviceName}`,
)

const trustNote = computed(
  () =>
    props.vaultRequest.description ||
    `Your credentials get stored encrypted and are only filled when needed, so ${props.agentName} never sees them.`,
)

const displayedError = computed(() => localError.value || props.error || null)

watch(
  () => props.vaultRequest.status,
  (status) => {
    if (status !== 'pending') {
      username.value = ''
      password.value = ''
      token.value = ''
      showSecret.value = false
      localError.value = null
    }
  },
)

function onSubmit() {
  localError.value = null
  if (hasToken.value) {
    if (!token.value) {
      localError.value = 'Enter the token value.'
      return
    }
    emit('submit', { token: token.value })
    return
  }

  const trimmedUser = username.value.trim()
  if (hasUsername.value && !trimmedUser) {
    localError.value = 'Enter a username.'
    return
  }
  if (!password.value) {
    localError.value = 'Enter a password.'
    return
  }
  emit('submit', {
    ...(hasUsername.value ? { username: trimmedUser } : {}),
    password: password.value,
  })
}
</script>

<template>
  <Alert
    data-vault-card
    :data-vault-status="vaultRequest.status"
    class="vault-card flex min-w-0 flex-col gap-3 rounded-2xl border-notice-border bg-notice p-4 text-notice-foreground shadow-soft sm:p-5"
  >
    <div class="flex items-start gap-3">
      <span
        class="grid size-10 shrink-0 place-items-center rounded-xl bg-notice-strong/15 text-notice-strong"
        aria-hidden="true"
      >
        <Check v-if="vaultRequest.status === 'submitted'" class="size-5" />
        <KeyRound v-else class="size-5" />
      </span>
      <div class="flex min-w-0 flex-1 flex-col gap-1 pt-0.5">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <span class="inline-flex items-center gap-1.5 text-xs font-medium text-notice-foreground/75">
            <Lock class="size-3.5" aria-hidden="true" />
            <span data-vault-eyebrow>Vault · Secure form</span>
          </span>
          <Badge
            v-if="vaultRequest.status === 'submitted'"
            data-vault-badge="submitted"
            variant="outline"
            class="border-emerald-600/30 bg-emerald-500/15 text-emerald-800 dark:text-emerald-200"
          >
            ✓ Submitted
          </Badge>
          <Badge
            v-else-if="vaultRequest.status === 'cancelled'"
            data-vault-badge="cancelled"
            variant="outline"
            class="border-muted-foreground/30 bg-muted/60 text-muted-foreground"
          >
            Cancelled
          </Badge>
          <Badge
            v-else
            data-vault-badge="pending"
            variant="outline"
            class="border-notice-border bg-card/70 text-notice-foreground"
          >
            Pending
          </Badge>
        </div>
        <p data-vault-title class="text-[1.0625rem] leading-snug font-semibold break-words">{{ heading }}</p>
        <p data-vault-description class="text-sm leading-relaxed break-words text-notice-foreground/85">{{ trustNote }}</p>
      </div>
    </div>

    <div
      data-vault-origins
      class="flex flex-wrap items-center gap-1.5 rounded-xl border border-notice-border/70 bg-card/70 px-3 py-2 text-xs text-card-foreground"
    >
      <span class="font-medium text-muted-foreground">Allowed origins:</span>
      <code
        v-for="origin in vaultRequest.allowedOrigins"
        :key="origin"
        data-vault-origin
        class="rounded-md bg-notice-strong/10 px-1.5 py-0.5 font-mono text-[0.85em] break-all"
      >{{ origin }}</code>
      <span class="ml-auto font-mono text-[0.85em] text-muted-foreground" data-vault-secret-name>
        {{ vaultRequest.secretName }}
      </span>
    </div>

    <form
      v-if="vaultRequest.status === 'pending' && vaultRequest.canSubmit"
      data-vault-form
      class="flex flex-col gap-3"
      @submit.prevent="onSubmit"
    >
      <div v-if="hasUsername" class="flex flex-col gap-1.5">
        <Label :for="usernameId">Username</Label>
        <Input
          :id="usernameId"
          v-model="username"
          data-vault-input="username"
          type="text"
          autocomplete="username"
          placeholder="Enter username"
          :disabled="busy"
        />
      </div>

      <div v-if="hasPassword" class="flex flex-col gap-1.5">
        <Label :for="passwordId">Password</Label>
        <div class="relative flex items-center">
          <Input
            :id="passwordId"
            v-model="password"
            data-vault-input="password"
            :type="showSecret ? 'text' : 'password'"
            autocomplete="current-password"
            placeholder="Enter password"
            class="pr-11"
            :disabled="busy"
          />
          <Button
            type="button"
            variant="ghost"
            size="icon"
            data-vault-toggle-visibility
            class="absolute right-1 size-9 text-muted-foreground"
            :aria-label="showSecret ? 'Hide password' : 'Show password'"
            :disabled="busy"
            @click="showSecret = !showSecret"
          >
            <EyeOff v-if="showSecret" class="size-4" aria-hidden="true" />
            <Eye v-else class="size-4" aria-hidden="true" />
          </Button>
        </div>
      </div>

      <div v-if="hasToken" class="flex flex-col gap-1.5">
        <Label :for="tokenId">Token</Label>
        <div class="relative flex items-center">
          <Input
            :id="tokenId"
            v-model="token"
            data-vault-input="token"
            :type="showSecret ? 'text' : 'password'"
            autocomplete="off"
            placeholder="Enter API token or secret"
            class="pr-11"
            :disabled="busy"
          />
          <Button
            type="button"
            variant="ghost"
            size="icon"
            data-vault-toggle-visibility
            class="absolute right-1 size-9 text-muted-foreground"
            :aria-label="showSecret ? 'Hide token' : 'Show token'"
            :disabled="busy"
            @click="showSecret = !showSecret"
          >
            <EyeOff v-if="showSecret" class="size-4" aria-hidden="true" />
            <Eye v-else class="size-4" aria-hidden="true" />
          </Button>
        </div>
      </div>

      <p
        v-if="displayedError"
        data-vault-error
        role="alert"
        class="text-sm font-medium text-destructive"
      >
        {{ displayedError }}
      </p>

      <div class="flex flex-wrap items-center gap-2 pt-0.5">
        <Button data-vault-submit type="submit" size="lg" :disabled="busy">
          {{ busy ? 'Saving…' : 'Save & continue' }}
        </Button>
        <Button
          v-if="vaultRequest.canCancel"
          data-vault-cancel
          type="button"
          size="lg"
          variant="outline"
          :disabled="busy"
          @click="$emit('cancel')"
        >
          Cancel
        </Button>
      </div>
    </form>

    <div v-else-if="vaultRequest.status === 'pending'" class="flex flex-wrap items-center justify-between gap-2 text-sm text-notice-foreground/80">
      <p data-vault-waiting>Only {{ vaultRequest.targetPersonName }} can submit credentials here.</p>
      <Button
        v-if="vaultRequest.canCancel"
        data-vault-cancel
        type="button"
        size="sm"
        variant="outline"
        :disabled="busy"
        @click="$emit('cancel')"
      >
        Cancel
      </Button>
    </div>

    <p v-else-if="vaultRequest.status === 'submitted'" data-vault-outcome class="text-sm font-medium text-emerald-800 dark:text-emerald-200">
      ✓ Submitted — encrypted in your vault as <code class="font-mono">{{ vaultRequest.secretName }}</code>.
    </p>

    <p v-else data-vault-outcome class="flex items-center gap-1.5 text-sm text-muted-foreground">
      <X class="size-4 shrink-0" aria-hidden="true" />
      Request cancelled — no credentials were saved.
    </p>
  </Alert>
</template>
