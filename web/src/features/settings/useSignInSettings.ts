import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, shallowRef, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import { oidcErrorMessage, passkeyErrorMessage, problemMessage } from '@/features/auth/messages'
import { getMyOidcStatus, startLinkOidc, startOidcReverify, unlinkOidc } from '@/features/auth/oidcApi'
import { ApiError } from '@/shared/api/client'
import { syncPushOnBoot } from '@/shared/push/pushClient'
import { keys } from '@/shared/query/keys'
import {
  addPasskey,
  addPassword,
  changePassword,
  deletePasskey,
  getMySignIn,
  listPasskeys,
  listSessions,
  removePassword,
  renamePasskey,
  renameSignIn,
  reverifyPasskey,
  reverifyPassword,
  revokeSession,
  signOutOtherSessions,
} from './signInApi'

export function useSignInSettings() {
  const route = useRoute()
  const router = useRouter()
  const queryClient = useQueryClient()

  const mineQuery = useQuery({ queryKey: keys.signIn.mine(), queryFn: getMySignIn })
  const passkeysQuery = useQuery({ queryKey: keys.signIn.passkeys(), queryFn: listPasskeys, retry: false })
  const sessionsQuery = useQuery({ queryKey: keys.signIn.sessions(), queryFn: listSessions, retry: false })
  const oidcQuery = useQuery({ queryKey: keys.signIn.oidc(), queryFn: getMyOidcStatus, retry: false })

  const info = computed(() => mineQuery.data.value)
  const passkeysData = computed(() => passkeysQuery.data.value)
  const sessions = computed(() => sessionsQuery.data.value ?? [])
  const oidcInfo = computed(() => oidcQuery.data.value)

  const loadError = computed(() => {
    const e = mineQuery.error.value
    if (!e) return null
    return e instanceof ApiError ? e.message : 'Could not load sign-in settings.'
  })

  // Read sso_error from query string once, show banner, and strip sso_error while preserving tab and other params.
  const ssoErrorBanner = shallowRef('')
  watch(
    () => route.query.sso_error,
    (raw) => {
      if (typeof raw === 'string' && raw.length > 0) {
        ssoErrorBanner.value = oidcErrorMessage(raw)
        const nextQuery = { ...route.query }
        delete nextQuery.sso_error
        void router.replace({ query: nextQuery })
      }
    },
    { immediate: true },
  )

  function dismissSsoErrorBanner() {
    ssoErrorBanner.value = ''
  }

  // Step-up re-verification state
  const needsReverify = shallowRef(false)
  const reverifyBusy = shallowRef<'passkey' | 'password' | 'oidc' | null>(null)
  const reverifyError = shallowRef('')
  const reverifyPasswordText = shallowRef('')
  const reverifyTotpCode = shallowRef('')

  const showReverifyPanel = computed(() => Boolean(needsReverify.value || info.value?.recentSignIn === false))
  const canReverifyPasskey = computed(() => Boolean(info.value?.passkey && !info.value?.ssoOnly))
  const canReverifyPassword = computed(() => Boolean(info.value?.password && !info.value?.ssoOnly))
  const canReverifyOidc = computed(() => Boolean(oidcInfo.value?.linked && oidcInfo.value?.providerEnabled))

  function requestReverify() {
    needsReverify.value = true
    reverifyError.value = ''
  }

  async function doReverifyPasskey() {
    if (reverifyBusy.value) return
    reverifyBusy.value = 'passkey'
    reverifyError.value = ''
    try {
      await reverifyPasskey()
      needsReverify.value = false
      void syncPushOnBoot()
      await queryClient.invalidateQueries({ queryKey: keys.signIn.root() })
      toast.success('Identity verified.')
    } catch (e) {
      reverifyError.value = passkeyErrorMessage(e, 'use')
    } finally {
      reverifyBusy.value = null
    }
  }

  async function doReverifyPassword() {
    if (reverifyBusy.value) return
    reverifyBusy.value = 'password'
    reverifyError.value = ''
    try {
      await reverifyPassword(reverifyPasswordText.value, reverifyTotpCode.value.trim() || undefined)
      needsReverify.value = false
      void syncPushOnBoot()
      await queryClient.invalidateQueries({ queryKey: keys.signIn.root() })
      toast.success('Identity verified.')
    } catch (e) {
      reverifyError.value = problemMessage(e)
    } finally {
      reverifyPasswordText.value = ''
      reverifyTotpCode.value = ''
      reverifyBusy.value = null
    }
  }

  async function doReverifyOidc() {
    if (reverifyBusy.value) return
    reverifyBusy.value = 'oidc'
    reverifyError.value = ''
    try {
      const { authorizeUrl } = await startOidcReverify('/settings/account?tab=sign-in')
      window.location.assign(authorizeUrl)
    } catch (e) {
      reverifyError.value = problemMessage(e)
      reverifyBusy.value = null
    }
  }

  // Password & username form state
  const currentPassword = shallowRef('')
  const nextPassword = shallowRef('')
  const renameTo = shallowRef('')
  const renamePassword = shallowRef('')
  const addName = shallowRef('')
  const addPasswordText = shallowRef('')

  watch(
    info,
    (now, before) => {
      if (now && !before && !addName.value) addName.value = now.suggested
    },
    { immediate: true },
  )

  type PasswordForm = 'change' | 'rename' | 'add' | 'removePassword'
  const passwordBusy = shallowRef<PasswordForm | null>(null)
  const passwordErrors = shallowRef<Partial<Record<PasswordForm, string>>>({})

  async function runPasswordForm(form: PasswordForm, step: () => Promise<void>, done: string, clear: () => void) {
    if (passwordBusy.value || reverifyBusy.value) return
    passwordBusy.value = form
    passwordErrors.value = {}
    try {
      await step()
      toast.success(done)
      void syncPushOnBoot()
      await queryClient.invalidateQueries({ queryKey: keys.signIn.root() })
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) {
        needsReverify.value = true
      }
      passwordErrors.value = { [form]: problemMessage(e) }
    } finally {
      clear()
      passwordBusy.value = null
    }
  }

  const submitChangePassword = () =>
    runPasswordForm(
      'change',
      () => changePassword(currentPassword.value, nextPassword.value),
      'Password changed. You are signed out everywhere else.',
      () => {
        currentPassword.value = ''
        nextPassword.value = ''
      },
    )

  const submitRenameSignIn = () =>
    runPasswordForm(
      'rename',
      () => renameSignIn(renameTo.value.trim(), renamePassword.value),
      'Sign-in name changed. You are signed out everywhere else.',
      () => {
        renamePassword.value = ''
      },
    )

  const submitAddPassword = () =>
    runPasswordForm(
      'add',
      () => addPassword(addName.value.trim(), addPasswordText.value),
      'Password added. You are signed out everywhere else.',
      () => {
        addPasswordText.value = ''
      },
    )

  const submitRemovePassword = () =>
    runPasswordForm(
      'removePassword',
      () => removePassword(),
      'Password removed. You are signed out everywhere else.',
      () => {},
    )

  // Passkeys mutations
  const passkeyBusy = shallowRef(false)
  const passkeyError = shallowRef('')

  async function createPasskey(name?: string): Promise<boolean> {
    if (passkeyBusy.value) return false
    passkeyBusy.value = true
    passkeyError.value = ''
    try {
      await addPasskey(name)
      toast.success('Passkey added.')
      await queryClient.invalidateQueries({ queryKey: keys.signIn.root() })
      return true
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) {
        needsReverify.value = true
      }
      passkeyError.value = e instanceof ApiError ? problemMessage(e) : passkeyErrorMessage(e, 'create')
      return false
    } finally {
      passkeyBusy.value = false
    }
  }

  async function updatePasskeyName(id: string, name: string): Promise<boolean> {
    if (passkeyBusy.value) return false
    passkeyBusy.value = true
    passkeyError.value = ''
    try {
      await renamePasskey(id, name)
      toast.success('Passkey renamed.')
      await queryClient.invalidateQueries({ queryKey: keys.signIn.passkeys() })
      return true
    } catch (e) {
      passkeyError.value = problemMessage(e)
      return false
    } finally {
      passkeyBusy.value = false
    }
  }

  async function removePasskey(id: string): Promise<boolean> {
    if (passkeyBusy.value) return false
    passkeyBusy.value = true
    passkeyError.value = ''
    try {
      await deletePasskey(id)
      toast.success('Passkey removed. You are signed out everywhere else.')
      await queryClient.invalidateQueries({ queryKey: keys.signIn.root() })
      return true
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) {
        needsReverify.value = true
      }
      passkeyError.value = problemMessage(e)
      return false
    } finally {
      passkeyBusy.value = false
    }
  }

  // Sessions mutations
  const sessionsBusy = shallowRef(false)
  const sessionsError = shallowRef('')

  async function doRevokeSession(id: string): Promise<boolean> {
    if (sessionsBusy.value) return false
    sessionsBusy.value = true
    sessionsError.value = ''
    try {
      await revokeSession(id)
      toast.success('Session signed out.')
      await queryClient.invalidateQueries({ queryKey: keys.signIn.sessions() })
      return true
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) {
        needsReverify.value = true
      }
      sessionsError.value = problemMessage(e)
      return false
    } finally {
      sessionsBusy.value = false
    }
  }

  async function doSignOutOtherSessions(): Promise<boolean> {
    if (sessionsBusy.value) return false
    sessionsBusy.value = true
    sessionsError.value = ''
    try {
      const { revokedCount } = await signOutOtherSessions()
      toast.success(revokedCount === 1 ? 'Signed out 1 other session.' : `Signed out ${revokedCount} other sessions.`)
      await queryClient.invalidateQueries({ queryKey: keys.signIn.sessions() })
      return true
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) {
        needsReverify.value = true
      }
      sessionsError.value = problemMessage(e)
      return false
    } finally {
      sessionsBusy.value = false
    }
  }

  // OIDC mutations
  const oidcBusy = shallowRef(false)
  const oidcError = shallowRef('')

  async function linkOidc() {
    if (oidcBusy.value) return
    oidcBusy.value = true
    oidcError.value = ''
    try {
      const { authorizeUrl } = await startLinkOidc('/settings/account?tab=sign-in')
      window.location.assign(authorizeUrl)
    } catch (e) {
      oidcError.value = problemMessage(e)
      oidcBusy.value = false
    }
  }

  async function doUnlinkOidc(): Promise<boolean> {
    if (oidcBusy.value) return false
    oidcBusy.value = true
    oidcError.value = ''
    try {
      await unlinkOidc()
      toast.success('Single sign-on unlinked.')
      await queryClient.invalidateQueries({ queryKey: keys.signIn.root() })
      return true
    } catch (e) {
      if (e instanceof ApiError && e.status === 403) {
        needsReverify.value = true
      }
      oidcError.value = problemMessage(e)
      return false
    } finally {
      oidcBusy.value = false
    }
  }

  return {
    mineQuery,
    passkeysQuery,
    sessionsQuery,
    oidcQuery,
    info,
    passkeysData,
    sessions,
    oidcInfo,
    loadError,
    ssoErrorBanner,
    dismissSsoErrorBanner,
    showReverifyPanel,
    canReverifyPasskey,
    canReverifyPassword,
    canReverifyOidc,
    reverifyBusy,
    reverifyError,
    reverifyPasswordText,
    reverifyTotpCode,
    requestReverify,
    doReverifyPasskey,
    doReverifyPassword,
    doReverifyOidc,
    currentPassword,
    nextPassword,
    renameTo,
    renamePassword,
    addName,
    addPasswordText,
    passwordBusy,
    passwordErrors,
    submitChangePassword,
    submitRenameSignIn,
    submitAddPassword,
    submitRemovePassword,
    passkeyBusy,
    passkeyError,
    createPasskey,
    updatePasskeyName,
    removePasskey,
    sessionsBusy,
    sessionsError,
    doRevokeSession,
    doSignOutOtherSessions,
    oidcBusy,
    oidcError,
    linkOidc,
    doUnlinkOidc,
  }
}
