<script setup lang="ts">
import { ArrowLeft, ShieldCheck } from '@lucide/vue'
import { computed, nextTick, onMounted, shallowRef, useId, useTemplateRef } from 'vue'
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { Button } from '@/shared/ui/button'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Spinner } from '@/shared/ui/spinner'
import { type TotpSignInVerified, verifyTotpSignIn } from '../api'
import { problemMessage } from '../messages'

const props = withDefaults(
  defineProps<{
    heading?: string
    description?: string
    cancelLabel?: string
  }>(),
  {
    heading: 'Two-factor verification',
    description: 'Enter the 6-digit code from your authenticator app.',
    cancelLabel: 'Back to sign in',
  },
)

const emit = defineEmits<{
  verified: [result: TotpSignInVerified]
  cancel: []
}>()

const inputId = useId()
const inputRef = useTemplateRef<InstanceType<typeof Input>>('codeInput')
const useRecovery = shallowRef(false)
const code = shallowRef('')
const busy = shallowRef(false)
const error = shallowRef('')

const activeDescription = computed(() =>
  useRecovery.value
    ? 'Enter one of your single-use recovery codes.'
    : props.description,
)

const canSubmit = computed(() => code.value.trim().length > 0 && !busy.value)

function focusIfFinePointer() {
  if (typeof window === 'undefined' || !window.matchMedia?.('(pointer: fine)').matches) return
  const el = inputRef.value?.$el
  const input = el instanceof HTMLInputElement ? el : el?.querySelector?.('input')
  input?.focus()
}

onMounted(() => {
  void nextTick(focusIfFinePointer)
})

function toggleMode() {
  useRecovery.value = !useRecovery.value
  code.value = ''
  error.value = ''
  void nextTick(focusIfFinePointer)
}

async function submit() {
  const trimmed = code.value.trim()
  if (!trimmed || busy.value) return
  busy.value = true
  error.value = ''
  try {
    const result = await verifyTotpSignIn(trimmed)
    code.value = ''
    emit('verified', result)
  } catch (e) {
    error.value = problemMessage(e)
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <form data-totp-verify-form class="flex flex-col gap-5" @submit.prevent="submit">
    <div class="flex flex-col gap-2">
      <div class="flex items-center gap-2">
        <ShieldCheck class="size-5 shrink-0 text-primary" aria-hidden="true" />
        <h2 class="font-serif text-xl font-semibold tracking-[-0.01em]">{{ heading }}</h2>
      </div>
      <p class="text-sm text-muted-foreground">{{ activeDescription }}</p>
    </div>

    <Alert v-if="error" variant="destructive" data-totp-verify-error role="alert">
      <AlertDescription>{{ error }}</AlertDescription>
    </Alert>

    <FieldGroup>
      <Field>
        <FieldLabel :for="inputId">
          {{ useRecovery ? 'Recovery code' : 'Authenticator code' }}
        </FieldLabel>
        <Input
          v-if="!useRecovery"
          :id="inputId"
          ref="codeInput"
          v-model="code"
          data-totp-code-input
          class="font-mono tracking-widest"
          inputmode="numeric"
          autocomplete="one-time-code"
          autocorrect="off"
          autocapitalize="off"
          spellcheck="false"
          maxlength="7"
          placeholder="123456"
          required
          @input="error = ''"
        />
        <Input
          v-else
          :id="inputId"
          ref="codeInput"
          v-model="code"
          data-totp-recovery-input
          class="font-mono uppercase tracking-wider"
          autocorrect="off"
          autocapitalize="characters"
          spellcheck="false"
          maxlength="15"
          placeholder="XXXXX-XXXXX"
          required
          @input="error = ''"
        />
        <FieldDescription v-if="!useRecovery">
          Codes refresh every 30 seconds.
        </FieldDescription>
      </Field>
    </FieldGroup>

    <Button type="submit" size="lg" class="min-h-11 sm:min-h-9" data-totp-verify-submit :disabled="!canSubmit">
      <Spinner v-if="busy" data-icon="inline-start" />
      Verify
    </Button>

    <div class="flex flex-col items-start gap-1 sm:flex-row sm:items-center sm:justify-between">
      <Button
        type="button"
        variant="link"
        class="h-auto min-h-11 justify-start px-0 text-sm text-muted-foreground sm:min-h-9"
        data-totp-mode-toggle
        :disabled="busy"
        @click="toggleMode"
      >
        {{ useRecovery ? 'Use an authenticator code instead' : 'Use a recovery code instead' }}
      </Button>
      <Button
        type="button"
        variant="ghost"
        size="sm"
        class="min-h-11 sm:min-h-9"
        data-totp-cancel
        :disabled="busy"
        @click="emit('cancel')"
      >
        <ArrowLeft data-icon="inline-start" aria-hidden="true" />
        {{ cancelLabel }}
      </Button>
    </div>
  </form>
</template>
