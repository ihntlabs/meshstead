<script setup lang="ts">
import { ShieldCheck } from '@lucide/vue'
import { computed, useId } from 'vue'
import { Badge } from '@/shared/ui/badge'
import { Button } from '@/shared/ui/button'
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from '@/shared/ui/card'
import ConfirmDialog from '@/shared/ui/ConfirmDialog.vue'
import { Field, FieldDescription, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Spinner } from '@/shared/ui/spinner'
import { useTotpSettings } from '../useTotpSettings'
import TotpRecoveryCodesDialog from './TotpRecoveryCodesDialog.vue'
import TotpSetupDialog from './TotpSetupDialog.vue'

const props = defineProps<{
  totpEnabled: boolean
  recoveryCodesRemaining: number
  totpEnabledAt: string | null
  ssoOnly: boolean
  recentSignIn: boolean
}>()

const emit = defineEmits<{
  requireReverify: []
}>()

const totp = useTotpSettings({
  onRequireReverify: () => emit('requireReverify'),
})

const regenInputId = useId()
const disableInputId = useId()

const enabledDateText = computed(() => {
  if (!props.totpEnabledAt) return null
  const date = new Date(props.totpEnabledAt)
  if (Number.isNaN(date.getTime())) return null
  return date.toLocaleDateString(undefined, { dateStyle: 'medium' })
})

const codesSummary = computed(() => {
  const n = props.recoveryCodesRemaining
  return `${n} recovery ${n === 1 ? 'code' : 'codes'} remaining`
})

function openSetup() {
  if (!props.recentSignIn) {
    emit('requireReverify')
    return
  }
  void totp.beginSetup()
}

function openRegenerate() {
  if (!props.recentSignIn) {
    emit('requireReverify')
    return
  }
  totp.setRegenerateDialogOpen(true)
}

function openDisable() {
  if (!props.recentSignIn) {
    emit('requireReverify')
    return
  }
  totp.setDisableDialogOpen(true)
}
</script>

<template>
  <Card data-card="totp">
    <CardHeader class="flex flex-row flex-wrap items-start justify-between gap-3">
      <div class="flex flex-col gap-1">
        <div class="flex flex-wrap items-center gap-2">
          <ShieldCheck class="size-4 shrink-0 text-primary" aria-hidden="true" />
          <CardTitle>Two-factor authentication</CardTitle>
          <Badge
            v-if="totpEnabled"
            variant="outline"
            data-totp-status-badge
            class="border-status-success/40 bg-status-success/10 text-status-success"
          >
            Active
          </Badge>
          <Badge v-else variant="secondary" data-totp-status-badge>Not enabled</Badge>
        </div>
        <CardDescription>
          <template v-if="totpEnabled">
            Password sign-in requires a 6-digit code from your authenticator app.
            <span class="block pt-0.5 text-foreground" data-totp-recovery-count>
              {{ codesSummary }}<template v-if="enabledDateText"> · Enabled {{ enabledDateText }}</template>
            </span>
          </template>
          <template v-else>
            Add a 6-digit authenticator app code as a second step when signing in with your password.
          </template>
        </CardDescription>
      </div>

      <div class="flex flex-wrap gap-2">
        <Button
          v-if="!totpEnabled && !ssoOnly"
          type="button"
          variant="outline"
          size="sm"
          class="min-h-11 sm:min-h-9"
          data-totp-setup-open
          :disabled="totp.isBusy.value"
          @click="openSetup"
        >
          <Spinner v-if="totp.setupStarting.value" data-icon="inline-start" />
          Set up authenticator
        </Button>

        <template v-if="totpEnabled">
          <Button
            v-if="!ssoOnly"
            type="button"
            variant="outline"
            size="sm"
            class="min-h-11 sm:min-h-9"
            data-totp-regenerate-open
            :disabled="totp.isBusy.value"
            @click="openRegenerate"
          >
            Regenerate recovery codes
          </Button>
          <Button
            type="button"
            variant="outline"
            size="sm"
            class="min-h-11 text-destructive hover:bg-destructive/10 sm:min-h-9"
            data-totp-disable-open
            :disabled="totp.isBusy.value"
            @click="openDisable"
          >
            Disable two-factor
          </Button>
        </template>
      </div>
    </CardHeader>

    <CardContent v-if="totp.cardError.value">
      <p data-totp-card-error role="alert" class="text-sm font-semibold text-destructive">
        {{ totp.cardError.value }}
      </p>
    </CardContent>
  </Card>

  <TotpSetupDialog
    :open="totp.setupDialogOpen.value"
    :setup="totp.pendingSetup.value"
    :busy="totp.setupConfirmBusy.value"
    :error="totp.setupError.value"
    :code="totp.confirmCode.value"
    @update:open="totp.setSetupDialogOpen"
    @update:code="totp.confirmCode.value = $event"
    @confirm="totp.submitConfirmSetup"
  />

  <TotpRecoveryCodesDialog
    :open="totp.recoveryCodesDialogOpen.value"
    :codes="totp.oneTimeRecoveryCodes.value"
    :copied="totp.clipboardCopied.value"
    @update:open="totp.setRecoveryCodesDialogOpen"
    @copy="totp.copyRecoveryCodes"
    @download="totp.downloadRecoveryCodes"
  />

  <ConfirmDialog
    :open="totp.regenerateDialogOpen.value"
    title="Regenerate recovery codes"
    description="This replaces all existing recovery codes. Any unused old codes will stop working right away."
    variant="default"
    confirm-label="Generate new codes"
    confirming-label="Generating…"
    confirm-test-id="confirm-regenerate-totp"
    :busy="totp.regenerateBusy.value"
    :confirm-disabled="!totp.regenerateCode.value.trim()"
    @update:open="totp.setRegenerateDialogOpen"
    @confirm="totp.submitRegenerate"
  >
    <div class="flex flex-col gap-3">
      <Field>
        <FieldLabel :for="regenInputId">6-digit authenticator code</FieldLabel>
        <Input
          :id="regenInputId"
          v-model="totp.regenerateCode.value"
          data-totp-regenerate-input
          class="font-mono tracking-widest"
          inputmode="numeric"
          autocomplete="one-time-code"
          autocorrect="off"
          autocapitalize="off"
          spellcheck="false"
          maxlength="7"
          placeholder="123456"
          required
        />
        <FieldDescription>Enter a current code from your authenticator app (recovery codes cannot be used here).</FieldDescription>
      </Field>
      <p v-if="totp.regenerateError.value" data-totp-regenerate-error role="alert" class="text-sm font-semibold text-destructive">
        {{ totp.regenerateError.value }}
      </p>
    </div>
  </ConfirmDialog>

  <ConfirmDialog
    :open="totp.disableDialogOpen.value"
    title="Disable two-factor authentication"
    description="Password sign-in will no longer ask for a second code, and you will be signed out everywhere else."
    confirm-label="Disable two-factor"
    confirming-label="Disabling…"
    confirm-test-id="confirm-disable-totp"
    :busy="totp.disableBusy.value"
    :confirm-disabled="!totp.disableCode.value.trim()"
    @update:open="totp.setDisableDialogOpen"
    @confirm="totp.submitDisable"
  >
    <div class="flex flex-col gap-3">
      <Field>
        <FieldLabel :for="disableInputId">Authenticator or recovery code</FieldLabel>
        <Input
          :id="disableInputId"
          v-model="totp.disableCode.value"
          data-totp-disable-input
          class="font-mono"
          autocorrect="off"
          autocapitalize="characters"
          spellcheck="false"
          maxlength="15"
          placeholder="123456 or XXXXX-XXXXX"
          required
        />
      </Field>
      <p v-if="totp.disableError.value" data-totp-disable-error role="alert" class="text-sm font-semibold text-destructive">
        {{ totp.disableError.value }}
      </p>
    </div>
  </ConfirmDialog>
</template>
