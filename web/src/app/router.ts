import { createRouter, type RouterHistory } from 'vue-router'
import { useSession } from '@/features/auth/store'

declare module 'vue-router' {
  interface RouteMeta {
    /** Reachable without signing in. */
    public?: boolean
  }
}

export function createAppRouter(history: RouterHistory) {
  const router = createRouter({
    history,
    routes: [
      { path: '/', name: 'home', component: () => import('@/features/chat/pages/RoomsPage.vue') },
      { path: '/signin', name: 'signin', component: () => import('@/features/auth/pages/SignInPage.vue'), meta: { public: true } },
      { path: '/register', name: 'register', component: () => import('@/features/auth/pages/RegisterPage.vue'), meta: { public: true } },
      { path: '/setup', name: 'setup', component: () => import('@/features/setup/pages/SetupPage.vue'), meta: { public: true } },
      { path: '/:rest(.*)*', redirect: '/' },
    ],
  })

  router.beforeEach(async (to) => {
    const session = useSession()
    await session.loadStatus()

    // A fresh install has one job: setup. Once a circle exists, setup is closed.
    if (session.needsSetup) return to.name === 'setup' ? true : { name: 'setup' }

    await session.load()
    if (to.name === 'setup') return session.me ? { name: 'home' } : { name: 'signin' }
    if (to.name === 'signin' && session.me) return { name: 'home' }
    if (to.meta.public) return true
    if (!session.me) return { name: 'signin', query: to.fullPath === '/' ? {} : { next: to.fullPath } }
    return true
  })

  return router
}
