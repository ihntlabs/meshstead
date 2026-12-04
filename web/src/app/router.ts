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
      { path: '/settings/approvals', name: 'settings-approvals', component: () => import('@/features/settings/pages/ApprovalsPage.vue') },
      { path: '/settings/channels', name: 'settings-channels', component: () => import('@/features/settings/pages/ChannelsPage.vue') },
      { path: '/settings/jobs', name: 'settings-jobs', component: () => import('@/features/settings/pages/JobsPage.vue') },
      { path: '/settings/memory', name: 'settings-memory', component: () => import('@/features/settings/pages/MemoriesPage.vue') },
      { path: '/settings/network', name: 'settings-network', component: () => import('@/features/settings/pages/NetworkActivityPage.vue') },
      { path: '/settings/notifications', name: 'settings-notifications', component: () => import('@/features/settings/pages/NotificationsPage.vue') },
      { path: '/settings/secrets', name: 'settings-secrets', component: () => import('@/features/settings/pages/SecretsPage.vue') },
      { path: '/settings/skills', name: 'settings-skills', component: () => import('@/features/settings/pages/SkillsPage.vue') },
      { path: '/settings/sign-in', name: 'settings-sign-in', component: () => import('@/features/settings/pages/SignInSettingsPage.vue') },
      { path: '/settings/connections', name: 'settings-connections', component: () => import('@/features/settings/pages/ConnectionsPage.vue') },
      { path: '/admin/people', name: 'admin-people', component: () => import('@/features/admin/pages/PeoplePage.vue'), meta: { admin: true } },
      { path: '/admin/agents', name: 'admin-agents', component: () => import('@/features/admin/pages/AgentsPage.vue'), meta: { admin: true } },
      { path: '/admin/channels', name: 'admin-channels', component: () => import('@/features/admin/pages/ChannelsAdminPage.vue'), meta: { admin: true } },
      { path: '/admin/providers', name: 'admin-providers', component: () => import('@/features/admin/pages/ProvidersPage.vue'), meta: { admin: true } },
      { path: '/admin/rooms', name: 'admin-rooms', component: () => import('@/features/admin/pages/RoomsAdminPage.vue'), meta: { admin: true } },
      { path: '/admin/usage', name: 'admin-usage', component: () => import('@/features/admin/pages/UsagePage.vue'), meta: { admin: true } },
      { path: '/admin/sandbox', name: 'admin-sandbox', component: () => import('@/features/admin/pages/SandboxPage.vue'), meta: { admin: true } },
      { path: '/admin/integrations', name: 'admin-integrations', component: () => import('@/features/admin/pages/IntegrationsPage.vue'), meta: { admin: true } },
      { path: '/admin/network', name: 'admin-network', component: () => import('@/features/admin/pages/NetworkPage.vue'), meta: { admin: true } },
      { path: '/admin/approvals', name: 'admin-approvals', component: () => import('@/features/admin/pages/StandingApprovalsPage.vue'), meta: { admin: true } },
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
