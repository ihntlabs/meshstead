import { createRouter, type RouterHistory } from 'vue-router'
import { useSession } from '@/features/auth/store'
// One component for every chat route, so moving between rooms and threads never remounts it.
const ChatPage = () => import('@/features/chat/pages/ChatPage.vue')
const BoardsPage = () => import('@/features/boards/pages/BoardsPage.vue')
const ListsPage = () => import('@/features/lists/pages/ListsPage.vue')

declare module 'vue-router' {
  interface RouteMeta {
    /** Reachable without signing in. */
    public?: boolean
    /** Only for org admins. */
    admin?: boolean
    /** Document title segment. */
    title?: string
  }
}

export function createAppRouter(history: RouterHistory) {
  const router = createRouter({
    history,
    routes: [
      { path: '/', name: 'home', component: ChatPage, meta: { title: 'Chat' } },
      { path: '/rooms/:roomId', name: 'room', component: ChatPage, meta: { title: 'Chat' } },
      { path: '/rooms/:roomId/new', name: 'new-thread', component: ChatPage, meta: { title: 'New thread' } },
      { path: '/rooms/:roomId/threads/:threadId', name: 'thread', component: ChatPage, meta: { title: 'Chat' } },
      { path: '/share', name: 'share-target', component: () => import('@/features/chat/pages/ShareTargetPage.vue'), meta: { title: 'Share to chat' } },
      { path: '/boards', name: 'boards', component: BoardsPage, meta: { title: 'Boards' } },
      { path: '/boards/:boardId', name: 'board-detail', component: BoardsPage, meta: { title: 'Boards' } },
      { path: '/lists', name: 'lists', component: ListsPage, meta: { title: 'Lists' } },
      { path: '/lists/:listId', name: 'list-detail', component: ListsPage, meta: { title: 'Lists' } },
      { path: '/settings', name: 'settings', component: () => import('@/features/settings/pages/SettingsIndexPage.vue'), meta: { title: 'Settings' } },
      { path: '/settings/account', name: 'settings-account', component: () => import('@/features/settings/pages/AccountChannelsPage.vue'), meta: { title: 'Account & Channels' } },
      { path: '/settings/devices', name: 'settings-devices', component: () => import('@/features/settings/pages/DevicesPage.vue'), meta: { title: 'Devices' } },
      { path: '/settings/jobs', name: 'settings-jobs', component: () => import('@/features/settings/pages/JobsPage.vue'), meta: { title: 'Jobs' } },
      { path: '/settings/memory', name: 'settings-memory', component: () => import('@/features/settings/pages/MemorySkillsPage.vue'), meta: { title: 'Knowledge, Memory & Skills' } },
      { path: '/settings/integrations', name: 'settings-integrations', component: () => import('@/features/settings/pages/IntegrationsCredentialsPage.vue'), meta: { title: 'Integrations & Credentials' } },
      { path: '/settings/workspace', name: 'settings-workspace', component: () => import('@/features/settings/pages/WorkspaceNetworkPage.vue'), meta: { title: 'Workspace & Network' } },
      { path: '/settings/safety', name: 'settings-safety', component: () => import('@/features/settings/pages/SafetyApprovalsPage.vue'), meta: { title: 'Safety & Approvals' } },
      { path: '/admin/people', name: 'admin-people', component: () => import('@/features/admin/pages/PeopleRoomsPage.vue'), meta: { admin: true, title: 'Members & Rooms' } },
      { path: '/admin/agents', name: 'admin-agents', component: () => import('@/features/admin/pages/AgentsModelsUsagePage.vue'), meta: { admin: true, title: 'Agents, Models & Usage' } },

      // Legacy bookmarks and deep links preserved as redirects onto the consolidated screens.
      { path: '/settings/approvals', redirect: '/settings/safety' },
      { path: '/settings/channels', redirect: '/settings/account?tab=channels' },
      { path: '/settings/connections', redirect: '/settings/integrations?tab=connections' },
      { path: '/settings/network', redirect: '/settings/workspace' },
      { path: '/settings/notifications', redirect: '/settings/account?tab=notifications' },
      { path: '/settings/profile', redirect: '/settings/account?tab=profile' },
      { path: '/settings/secrets', redirect: '/settings/integrations?tab=secrets' },
      { path: '/settings/sign-in', redirect: '/settings/account?tab=sign-in' },
      { path: '/settings/skills', redirect: '/settings/memory?tab=skills' },
      { path: '/settings/knowledge', redirect: '/settings/memory?tab=knowledge' },
      { path: '/admin/channels', redirect: '/settings/account?tab=org-channels', meta: { admin: true } },
      { path: '/admin/providers', redirect: '/admin/agents?tab=providers', meta: { admin: true } },
      { path: '/admin/rooms', redirect: '/admin/people?tab=rooms', meta: { admin: true } },
      { path: '/admin/audit', redirect: '/admin/people?tab=audit', meta: { admin: true } },
      { path: '/admin/usage', redirect: '/admin/agents?tab=usage', meta: { admin: true } },
      { path: '/admin/sandbox', redirect: '/settings/workspace?tab=sandbox', meta: { admin: true } },
      { path: '/admin/integrations', redirect: '/settings/integrations?tab=plugins', meta: { admin: true } },
      { path: '/admin/lan-bridges', redirect: '/settings/integrations?tab=lan-bridges', meta: { admin: true } },
      { path: '/admin/webhooks', redirect: '/settings/integrations?tab=webhooks', meta: { admin: true } },
      { path: '/admin/network', redirect: '/settings/workspace?tab=network', meta: { admin: true } },
      { path: '/admin/approvals', redirect: '/settings/safety?tab=everyone', meta: { admin: true } },
      { path: '/signin', name: 'signin', component: () => import('@/features/auth/pages/SignInPage.vue'), meta: { public: true, title: 'Sign in' } },
      { path: '/register', name: 'register', component: () => import('@/features/auth/pages/RegisterPage.vue'), meta: { public: true, title: 'Register' } },
      { path: '/verify-email', name: 'verify-email', component: () => import('@/features/auth/pages/VerifyEmailPage.vue'), meta: { public: true, title: 'Verify email' } },
      { path: '/setup', name: 'setup', component: () => import('@/features/setup/pages/SetupPage.vue'), meta: { public: true, title: 'Setup' } },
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
