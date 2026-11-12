import { defineStore } from 'pinia'
import { ref } from 'vue'
import { ApiError } from '@/shared/api/client'
import { queryClient } from '@/shared/query/client'
import { getSetupStatus } from '@/features/setup/api'
import { getMe, type Me, signOut as apiSignOut } from './api'

/** Who is signed in, and whether this install still needs its first-run setup. */
export const useSession = defineStore('session', () => {
  const me = ref<Me | null>(null)
  const needsSetup = ref<boolean | null>(null)
  const meLoaded = ref(false)

  async function loadStatus(force = false) {
    if (needsSetup.value !== null && !force) return
    needsSetup.value = (await getSetupStatus()).needsSetup
  }

  async function load(force = false) {
    if (meLoaded.value && !force) return
    try {
      me.value = await getMe()
    } catch (e) {
      if (!(e instanceof ApiError) || (e.status !== 401 && e.status !== 403)) throw e
      me.value = null
    }
    meLoaded.value = true
  }

  async function signOut() {
    await apiSignOut()
    // Cached answers belong to the person who asked. Showing one to whoever signs in next would leak it for a moment.
    queryClient.clear()
    me.value = null
    meLoaded.value = true
  }

  function setupFinished() {
    needsSetup.value = false
    meLoaded.value = false
  }

  return { me, needsSetup, load, loadStatus, signOut, setupFinished }
})
