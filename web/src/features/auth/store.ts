import { defineStore } from 'pinia'
import { ref, watch } from 'vue'
import { ApiError } from '@/shared/api/client'
import { queryClient } from '@/shared/query/client'
import { getSetupStatus } from '@/features/setup/api'
import { getMe, type Me, signOut as apiSignOut } from './api'
import { syncPushOnBoot, unsubscribePushOnSignOut } from '@/shared/push/pushClient'
import { clearStoredChatDrafts } from '@/features/chat/composables/useChatDrafts'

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
    const departingPersonId = me.value?.personId
    // Before the request, so nothing cached is refetched or shown while the old session is ending.
    queryClient.clear()
    clearStoredChatDrafts(departingPersonId)
    await unsubscribePushOnSignOut()
    await apiSignOut()
    me.value = null
    meLoaded.value = true
  }

  // Cached answers belong to the person who asked. Whenever the signed-in person changes (a sign-out, or a second
  // person signing in on the same tab with no sign-out between), they are dropped at the moment `me` changes, before
  // any page of the new person renders. `sync` makes it that moment, not the next tick.
  watch(
    () => me.value?.personId ?? null,
    (now, before) => {
      if (now !== before) {
        queryClient.clear()
        if (before && now) clearStoredChatDrafts(before)
      }
      if (now && now !== before) void syncPushOnBoot()
    },
    { flush: 'sync' },
  )

  function setupFinished() {
    needsSetup.value = false
    meLoaded.value = false
  }

  return { me, needsSetup, load, loadStatus, signOut, setupFinished }
})
