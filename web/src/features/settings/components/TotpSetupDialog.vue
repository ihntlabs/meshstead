<script setup lang="ts">
import { Check, Copy } from '@lucide/vue'
import { useClipboard } from '@vueuse/core'
import { computed, nextTick, useId, useTemplateRef, watch } from 'vue'
import { Alert, AlertDescription } from '@/shared/ui/alert'
import { Button } from '@/shared/ui/button'
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from '@/shared/ui/dialog'
import { Field, FieldDescription, FieldLabel } from '@/shared/ui/field'
import { Input } from '@/shared/ui/input'
import { Spinner } from '@/shared/ui/spinner'
import { encodeQrMatrix } from '../lib/qrMatrix'
import type { TotpSetupStarted } from '../signInApi'

const props = defineProps<{
  open: boolean
  setup: TotpSetupStarted | null
  busy: boolean
  error: string
}>()

const emit = defineEmits<{
  'update:open': [value: boolean]
  confirm: []
}>()

const code = defineModel<string>('code', { required: true })

const inputId = useId()
const codeInputRef = useTemplateRef<InstanceType<typeof Input>>('codeInput')
const { copy, copied } = useClipboard({ legacy: true })

const qr = computed(() => {
  if (!props.setup?.otpAuthUri) return null
  try {
    return encodeQrMatrix(props.setup.otpAuthUri)
  } catch {
    return null
  }
})

const canConfirm = computed(() => code.value.replace(/[\s-]/g, '').length === 6 && !props.busy)

watch(
  () => props.open,
  async (isOpen) => {
    if (!isOpen) return
    await nextTick()
    if (typeof window === 'undefined' || !window.matchMedia?.('(pointer: fine)').matches) return
    const el = codeInputRef.value?.$el
    const input = el instanceof HTMLInputElement ? el : el?.querySelector?.('input')
    input?.focus()
  },
)
</script>

<template>
  <Dialog :open="open" @update:open="emit('update:open', $event)">
    <DialogContent
      data-totp-setup-dialog
      class="max-h-[90dvh] max-w-[calc(100vw-2rem)] overflow-y-auto sm:max-w-md"
    >
      <DialogHeader>
        <DialogTitle>Set up authenticator app</DialogTitle>
        <DialogDescription>
          Scan this QR code with your authenticator app, or enter the key manually, then confirm with a 6-digit code.
        </DialogDescription>
      </DialogHeader>

      <form v-if="setup" class="flex flex-col gap-5" @submit.prevent="canConfirm && emit('confirm')">
        <div v-if="qr" class="flex justify-center">
          <div class="inline-flex rounded-xl border border-border bg-canvas p-3 text-screen shadow-soft" data-totp-qr>
            <svg
              :viewBox="`0 0 ${qr.svgSize} ${qr.svgSize}`"
              class="size-48 max-w-full sm:size-52"
              role="img"
              aria-label="Authenticator setup QR code"
              shape-rendering="crispEdges"
            >
              <path :d="qr.svgPath" fill="currentColor" />
            </svg>
          </div>
        </div>

        <div class="flex flex-col gap-1.5 rounded-xl border border-border bg-muted/40 p-3">
          <span class="text-xs font-medium text-muted-foreground">Setup key (manual entry)</span>
          <div class="flex flex-wrap items-center justify-between gap-2">
            <code data-totp-manual-secret class="break-all font-mono text-sm text-foreground">
              {{ setup.formattedSecret }}
            </code>
            <Button
              type="button"
              variant="outline"
              size="sm"
              class="min-h-11 shrink-0 sm:min-h-9"
              data-totp-copy-secret
              @click="copy(setup.secret)"
            >
              <Check v-if="copied" data-icon="inline-start" aria-hidden="true" />
              <Copy v-else data-icon="inline-start" aria-hidden="true" />
              {{ copied ? 'Copied' : 'Copy key' }}
            </Button>
          </div>
        </div>

        <Field>
          <FieldLabel :for="inputId">6-digit code</FieldLabel>
          <Input
            :id="inputId"
            ref="codeInput"
            v-model="code"
            data-totp-setup-code-input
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
          <FieldDescription>Enter the current code shown in your app to activate two-factor authentication.</FieldDescription>
        </Field>

        <Alert v-if="error" variant="destructive" data-totp-setup-error role="alert">
          <AlertDescription>{{ error }}</AlertDescription>
        </Alert>

        <DialogFooter>
          <Button
            type="button"
            variant="outline"
            class="min-h-11 sm:min-h-9"
            :disabled="busy"
            @click="emit('update:open', false)"
          >
            Cancel
          </Button>
          <Button
            type="submit"
            class="min-h-11 sm:min-h-9"
            data-totp-confirm-submit
            :disabled="!canConfirm"
          >
            <Spinner v-if="busy" data-icon="inline-start" />
            Verify and enable
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
