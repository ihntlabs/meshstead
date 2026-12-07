import { createRouter, type RouterHistory } from 'vue-router'
import { useSession } from '@/features/auth/store'
// One component for every chat route, so moving between rooms and threads never remounts it.
const ChatPage = () => import('@/features/chat/pages/ChatPage.vue')

declare module 'vue-router' {
  interface RouteMeta {
    /** Reachable without signing in. */
    public?: boolean
    /** Only for org admins. */
    admin?: boolean
  }
}

export function createAppRouter(history: RouterHistory) {
  const router = createRouter({
    history,
    routes: [
      { path: '/', name: 'home', component: ChatPage },
      { path: '/rooms/:roomId', name: 'room', component: ChatPage },
      { path: '/rooms/:roomId/new', name: 'new-thread', component: ChatPage },
      { path: '/rooms/:roomId/threads/:threadId', name: 'thread', component: ChatPage },
      { path: '/boards', name: 'boards', component: () => import('@/features/boards/pages/BoardsPage.vue') },
      { path: '/boards/:boardId', name: 'board-detail', component: () => import('@/features/boards/pages/BoardsPage.vue') },
      { path: '/settings', name: 'settings', component: () => import('@/features/settings/pages/SettingsIndexPage.vue') },
      { path: '/settings/account', name: 'settings-account', component: () => import('@/features/settings/pages/AccountChannelsPage.vue') },
      { path: '/settings/jobs', name: 'settings-jobs', component: () => import('@/features/settings/pages/JobsPage.vue') },
      { path: '/settings/memory', name: 'settings-memory', component: () => import('@/features/settings/pages/MemorySkillsPage.vue') },
      { path: '/settings/integrations', name: 'settings-integrations', component: () => import('@/features/settings/pages/IntegrationsCredentialsPage.vue') },
      { path: '/settings/workspace', name: 'settings-workspace', component: () => import('@/features/settings/pages/WorkspaceNetworkPage.vue') },
      { path: '/settings/safety', name: 'settings-safety', component: () => import('@/features/settings/pages/SafetyApprovalsPage.vue') },
      { path: '/admin/people', name: 'admin-people', component: () => import('@/features/admin/pages/PeopleRoomsPage.vue'), meta: { admin: true } },
      { path: '/admin/agents', name: 'admin-agents', component: () => import('@/features/admin/pages/AgentsModelsUsagePage.vue'), meta: { admin: true } },

      // Legacy bookmarks and deep links preserved as redirects onto the consolidated screens.
      { path: '/settings/approvals', redirect: '/settings/safety' },
      { path: '/settings/channels', redirect: '/settings/account?tab=channels' },
      { path: '/settings/connections', redirect: '/settings/integrations?tab=connections' },
      { path: '/settings/network', redirect: '/settings/workspace' },
      { path: '/settings/notifications', redirect: '/settings/account?tab=notifications' },
      { path: '/settings/secrets', redirect: '/settings/integrations?tab=secrets' },
      { path: '/settings/sign-in', redirect: '/settings/account?tab=sign-in' },
      { path: '/settings/skills', redirect: '/settings/memory?tab=skills' },
      { path: '/settings/knowledge', redirect: '/settings/memory?tab=knowledge' },
      { path: '/admin/channels', redirect: '/settings/account?tab=org-channels', meta: { admin: true } },
      { path: '/admin/providers', redirect: '/admin/agents?tab=providers', meta: { admin: true } },
      { path: '/admin/rooms', redirect: '/admin/people?tab=rooms', meta: { admin: true } },
      { path: '/admin/usage', redirect: '/admin/agents?tab=usage', meta: { admin: true } },
      { path: '/admin/sandbox', redirect: '/settings/workspace?tab=sandbox', meta: { admin: true } },
      { path: '/admin/integrations', redirect: '/settings/integrations?tab=plugins', meta: { admin: true } },
      { path: '/admin/network', redirect: '/settings/workspace?tab=network', meta: { admin: true } },
      { path: '/admin/approvals', redirect: '/settings/safety?tab=everyone', meta: { admin: true } },
      { path: '/signin', name: 'signin', component: () => import('@/features/auth/pages/SignInPage.vue'), meta: { public: true } },
      { path: '/register', name: 'register', component: () => import('@/features/auth/pages/RegisterPage.vue'), meta: { public: true } },
      { path: '/setup', name: 'setup', component: () => import('@/features/setup/pages/SetupPage.vue'), meta: { public: true } },
      { path: '/:rest(.*)*', redirect: '/' },
    ],
  })

  router.beforeEach(async (to) => {
    const session = useSession()
    await session.loadStatus()

    // A fresh install has one job: setup. Once an org exists, setup is closed.
    if (session.needsSetup) return to.name === 'setup' ? true : { name: 'setup' }

    await session.load()
    if (to.name === 'setup') return session.me ? { name: 'home' } : { name: 'signin' }
    if (to.name === 'signin' && session.me) return { name: 'home' }
    if (to.meta.public) return true
    if (!session.me) return { name: 'signin', query: to.fullPath === '/' ? {} : { next: to.fullPath } }
    if (to.meta.admin && session.me.role !== 'Admin') return { name: 'home' }
    return true
  })

  // Presentation only: phone pages slide in the direction of travel (see .page-in in main.css).
  const depth = (name: unknown) => (name === 'thread' || name === 'new-thread' ? 2 : name === 'home' ? 0 : 1)
  router.afterEach((to, from) => {
    document.documentElement.dataset.nav = depth(to.name) < depth(from.name) ? 'back' : 'forward'
  })

  return router
}
