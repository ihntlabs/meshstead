import { useQueryClient } from '@tanstack/vue-query'
import { useClipboard } from '@vueuse/core'
import { computed, shallowRef } from 'vue'
import { toast } from 'vue-sonner'
import { problemMessage } from '@/features/auth/messages'
import { ApiError } from '@/shared/api/client'
import { syncPushOnBoot } from '@/shared/push/pushClient'
import { keys } from '@/shared/query/keys'
import {
  confirmTotpSetup,
  disableTotp,
  regenerateTotpRecoveryCodes,
  startTotpSetup,
  type TotpSetupStarted,
} from './signInApi'

export const RECOVERY_CODES_WARNING =
  "Save these recovery codes somewhere safe. Each code works once if you lose your authenticator app, and they won't be shown again."

export function useTotpSettings(options: { onRequireReverify: () => void }) {
  const queryClient = useQueryClient()
  const { copy: copyText, copied: clipboardCopied } = useClipboard({ legacy: true })

  // Transient secrets live only in memory and are cleared immediately on confirm, cancel, or close.
  const pendingSetup = shallowRef<TotpSetupStarted | null>(null)
  const oneTimeRecoveryCodes = shallowRef<string[] | null>(null)

  const setupDialogOpen = shallowRef(false)
  const recoveryCodesDialogOpen = shallowRef(false)
  const regenerateDialogOpen = shallowRef(false)
  const disableDialogOpen = shallowRef(false)

  const setupStarting = shallowRef(false)
  const setupConfirmBusy = shallowRef(false)
  const setupError = shallowRef('')
  const confirmCode = shallowRef('')

  const regenerateBusy = shallowRef(false)
  const regenerateError = shallowRef('')
  const regenerateCode = shallowRef('')

  const disableBusy = shallowRef(false)
  const disableError = shallowRef('')
  const disableCode = shallowRef('')

  const cardError = shallowRef('')
  const isBusy = computed(
    () => setupStarting.value || setupConfirmBusy.value || regenerateBusy.value || disableBusy.value,
  )

  function clearPendingSetup() {
    pendingSetup.value = null
    confirmCode.value = ''
    setupError.value = ''
  }

  function clearRecoveryCodes() {
    oneTimeRecoveryCodes.value = null
  }

  function setSetupDialogOpen(open: boolean) {
    if (!open && setupConfirmBusy.value) return
    setupDialogOpen.value = open
    if (!open) clearPendingSetup()
  }

  function setRecoveryCodesDialogOpen(open: boolean) {
    recoveryCodesDialogOpen.value = open
    if (!open) clearRecoveryCodes()
  }

  function setRegenerateDialogOpen(open: boolean) {
    if (!open && regenerateBusy.value) return
    regenerateDialogOpen.value = open
    if (!open) {
      regenerateCode.value = ''
      regenerateError.value = ''
    }
  }

  function setDisableDialogOpen(open: boolean) {
    if (!open && disableBusy.value) return
    disableDialogOpen.value = open
    if (!open) {
      disableCode.value = ''
      disableError.value = ''
    }
  }

  async function beginSetup() {
    if (setupStarting.value) return
    setupStarting.value = true
    cardError.value = ''
    setupError.value = ''
    try {
      pendingSetup.value = await startTotpSetup()
      confirmCode.value = ''
      setupDialogOpen.value = true
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) {
        clearPendingSetup()
        setupDialogOpen.value = false
        options.onRequireReverify()
        return
      }
      cardError.value = problemMessage(e)
    } finally {
      setupStarting.value = false
    }
  }

  async function submitConfirmSetup() {
    const code = confirmCode.value.trim()
    if (!code || setupConfirmBusy.value) return
    setupConfirmBusy.value = true
    setupError.value = ''
    try {
      const result = await confirmTotpSetup(code)
      clearPendingSetup()
      setupDialogOpen.value = false
      oneTimeRecoveryCodes.value = [...result.recoveryCodes]
      recoveryCodesDialogOpen.value = true
      void syncPushOnBoot()
      await queryClient.invalidateQueries({ queryKey: keys.signIn.root() })
      toast.success('Two-factor authentication enabled.')
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) {
        clearPendingSetup()
        setupDialogOpen.value = false
        options.onRequireReverify()
        return
      }
      setupError.value = problemMessage(e)
    } finally {
      setupConfirmBusy.value = false
    }
  }

  async function submitRegenerate() {
    const code = regenerateCode.value.trim()
    if (!code || regenerateBusy.value) return
    regenerateBusy.value = true
    regenerateError.value = ''
    try {
      const result = await regenerateTotpRecoveryCodes(code)
      regenerateCode.value = ''
      regenerateError.value = ''
      regenerateDialogOpen.value = false
      oneTimeRecoveryCodes.value = [...result.recoveryCodes]
      recoveryCodesDialogOpen.value = true
      await queryClient.invalidateQueries({ queryKey: keys.signIn.root() })
      toast.success('New recovery codes generated.')
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) {
        regenerateCode.value = ''
        regenerateError.value = ''
        regenerateDialogOpen.value = false
        options.onRequireReverify()
        return
      }
      regenerateError.value = problemMessage(e)
    } finally {
      regenerateBusy.value = false
    }
  }

  async function submitDisable() {
    const code = disableCode.value.trim()
    if (!code || disableBusy.value) return
    disableBusy.value = true
    disableError.value = ''
    try {
      await disableTotp(code)
      disableCode.value = ''
      disableError.value = ''
      disableDialogOpen.value = false
      clearPendingSetup()
      clearRecoveryCodes()
      void syncPushOnBoot()
      await queryClient.invalidateQueries({ queryKey: keys.signIn.root() })
      toast.success('Two-factor authentication disabled. You are signed out everywhere else.')
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) {
        disableCode.value = ''
        disableError.value = ''
        disableDialogOpen.value = false
        options.onRequireReverify()
        return
      }
      disableError.value = problemMessage(e)
    } finally {
      disableBusy.value = false
    }
  }

  async function copyRecoveryCodes() {
    if (!oneTimeRecoveryCodes.value?.length) return
    await copyText(oneTimeRecoveryCodes.value.join('\n'))
    toast.success('Recovery codes copied.')
  }

  function downloadRecoveryCodes() {
    if (!oneTimeRecoveryCodes.value?.length) return
    const text = [
      'Meshstead Two-Factor Recovery Codes',
      '',
      RECOVERY_CODES_WARNING,
      '',
      ...oneTimeRecoveryCodes.value,
      '',
    ].join('\n')
    const blob = new Blob([text], { type: 'text/plain;charset=utf-8' })
    const url = URL.createObjectURL(blob)
    const link = document.createElement('a')
    link.href = url
    link.download = 'meshstead-recovery-codes.txt'
    document.body.appendChild(link)
    link.click()
    link.remove()
    URL.revokeObjectURL(url)
  }

  return {
    pendingSetup,
    oneTimeRecoveryCodes,
    setupDialogOpen,
    recoveryCodesDialogOpen,
    regenerateDialogOpen,
    disableDialogOpen,
    setupStarting,
    setupConfirmBusy,
    setupError,
    confirmCode,
    regenerateBusy,
    regenerateError,
    regenerateCode,
    disableBusy,
    disableError,
    disableCode,
    cardError,
    isBusy,
    clipboardCopied,
    setSetupDialogOpen,
    setRecoveryCodesDialogOpen,
    setRegenerateDialogOpen,
    setDisableDialogOpen,
    beginSetup,
    submitConfirmSetup,
    submitRegenerate,
    submitDisable,
    copyRecoveryCodes,
    downloadRecoveryCodes,
    copyText,
  }
}
