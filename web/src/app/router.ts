import {
  createRouter,
  type LocationQuery,
  type LocationQueryRaw,
  type RouteLocationNormalized,
  type RouteLocationRaw,
  type RouterHistory,
} from 'vue-router'
import { useSession } from '@/features/auth/store'
// One component for every chat route, so moving between rooms and threads never remounts it.
const ChatPage = () => import('@/features/chat/pages/ChatPage.vue')
const BoardsPage = () => import('@/features/boards/pages/BoardsPage.vue')
const ListsPage = () => import('@/features/lists/pages/ListsPage.vue')
const AppsPage = () => import('@/features/apps/pages/AppsPage.vue')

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

type QueryCarrier = { query: LocationQuery; hash: string }

function queryTab(to: Pick<QueryCarrier, 'query'>): string {
  const raw = to.query.tab
  if (typeof raw === 'string') return raw
  if (Array.isArray(raw)) return raw[0] ?? ''
  return ''
}

function redirectWithQuery(to: QueryCarrier, path: string, tab?: string): RouteLocationRaw {
  const query: LocationQueryRaw = { ...to.query }
  if (tab !== undefined) query.tab = tab
  else delete query.tab
  return { path, query, hash: to.hash }
}

const LEGACY_TAB_REDIRECTS: Record<string, Record<string, { path: string; tab?: string }>> = {
  '/settings/account': {
    channels: { path: '/settings/integrations', tab: 'channels' },
    'api-keys': { path: '/settings/credentials', tab: 'api-keys' },
    'org-channels': { path: '/admin/integrations', tab: 'bots' },
  },
  '/settings/integrations': {
    secrets: { path: '/settings/credentials', tab: 'secrets' },
    plugins: { path: '/admin/integrations', tab: 'plugins' },
    oauth: { path: '/admin/integrations', tab: 'oauth' },
    webhooks: { path: '/admin/integrations', tab: 'webhooks' },
    'lan-bridges': { path: '/admin/infrastructure', tab: 'hosts' },
  },
  '/settings/memory': {
    'external-memory': { path: '/admin/agents', tab: 'capabilities' },
  },
  '/admin/people': {
    sso: { path: '/admin/org', tab: 'sso' },
    org: { path: '/admin/org', tab: 'general' },
    'system-email': { path: '/admin/org', tab: 'system-email' },
    audit: { path: '/admin/org', tab: 'audit' },
  },
}

function remapLegacyTab(to: RouteLocationNormalized): RouteLocationRaw | null {
  const map = LEGACY_TAB_REDIRECTS[to.path]
  if (!map) return null
  const target = map[queryTab(to)]
  if (!target) return null
  return redirectWithQuery(to, target.path, target.tab)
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
      { path: '/apps', name: 'apps', component: AppsPage, meta: { title: 'Apps' } },
      { path: '/apps/:appId', name: 'app-detail', component: AppsPage, meta: { title: 'Apps' } },

      // Personal settings (6 pages, zero admin tabs)
      { path: '/settings', name: 'settings', component: () => import('@/features/settings/pages/SettingsIndexPage.vue'), meta: { title: 'Settings' } },
      { path: '/settings/account', name: 'settings-account', component: () => import('@/features/settings/pages/AccountChannelsPage.vue'), meta: { title: 'Account & Security' } },
      { path: '/settings/integrations', name: 'settings-integrations', component: () => import('@/features/settings/pages/IntegrationsCredentialsPage.vue'), meta: { title: 'Connected Accounts' } },
      { path: '/settings/credentials', name: 'settings-credentials', component: () => import('@/features/settings/pages/CredentialsPage.vue'), meta: { title: 'Secrets & API Keys' } },
      { path: '/settings/devices', name: 'settings-devices', component: () => import('@/features/settings/pages/DevicesPage.vue'), meta: { title: 'Devices' } },
      { path: '/settings/memory', name: 'settings-memory', component: () => import('@/features/settings/pages/MemorySkillsPage.vue'), meta: { title: 'Memory & Skills' } },
      { path: '/settings/jobs', name: 'settings-jobs', component: () => import('@/features/settings/pages/JobsSafetyPage.vue'), meta: { title: 'Jobs & Safety' } },

      // Organization admin (5 pages, admin-only)
      { path: '/admin/org', name: 'admin-org', component: () => import('@/features/admin/pages/OrganizationAccessPage.vue'), meta: { admin: true, title: 'Organization & Access' } },
      { path: '/admin/people', name: 'admin-people', component: () => import('@/features/admin/pages/PeopleRoomsPage.vue'), meta: { admin: true, title: 'Members & Rooms' } },
      { path: '/admin/agents', name: 'admin-agents', component: () => import('@/features/admin/pages/AgentsModelsUsagePage.vue'), meta: { admin: true, title: 'Agents & Models' } },
      { path: '/admin/integrations', name: 'admin-integrations', component: () => import('@/features/admin/pages/AdminIntegrationsPage.vue'), meta: { admin: true, title: 'Integrations & Bots' } },
      { path: '/admin/infrastructure', name: 'admin-infrastructure', component: () => import('@/features/admin/pages/InfrastructureSafetyPage.vue'), meta: { admin: true, title: 'Infrastructure & Safety' } },

      // Legacy bookmarks and deep links preserved as query-preserving redirects.
      {
        path: '/settings/workspace',
        redirect: (to) => {
          const tab = queryTab(to)
          if (tab === 'sandbox') return redirectWithQuery(to, '/admin/infrastructure', 'sandbox')
          if (tab === 'network') return redirectWithQuery(to, '/admin/infrastructure', 'network')
          return redirectWithQuery(to, '/settings/jobs', 'activity')
        },
      },
      {
        path: '/settings/safety',
        redirect: (to) => {
          const tab = queryTab(to)
          if (tab === 'everyone') return redirectWithQuery(to, '/admin/infrastructure', 'approvals')
          return redirectWithQuery(to, '/settings/jobs', 'approvals')
        },
      },
      { path: '/settings/approvals', redirect: (to) => redirectWithQuery(to, '/settings/jobs', 'approvals') },
      { path: '/settings/channels', redirect: (to) => redirectWithQuery(to, '/settings/integrations', 'channels') },
      { path: '/settings/connections', redirect: (to) => redirectWithQuery(to, '/settings/integrations', 'connections') },
      { path: '/settings/network', redirect: (to) => redirectWithQuery(to, '/settings/jobs', 'activity') },
      { path: '/settings/notifications', redirect: (to) => redirectWithQuery(to, '/settings/account', 'notifications') },
      { path: '/settings/profile', redirect: (to) => redirectWithQuery(to, '/settings/account', 'profile') },
      { path: '/settings/usage', redirect: (to) => redirectWithQuery(to, '/settings/account', 'usage') },
      { path: '/settings/secrets', redirect: (to) => redirectWithQuery(to, '/settings/credentials', 'secrets') },
      { path: '/settings/sign-in', redirect: (to) => redirectWithQuery(to, '/settings/account', 'sign-in') },
      { path: '/settings/skills', redirect: (to) => redirectWithQuery(to, '/settings/memory', 'skills') },
      { path: '/settings/knowledge', redirect: (to) => redirectWithQuery(to, '/settings/memory', 'knowledge') },
      { path: '/admin/channels', redirect: (to) => redirectWithQuery(to, '/admin/integrations', 'bots'), meta: { admin: true } },
      { path: '/admin/providers', redirect: (to) => redirectWithQuery(to, '/admin/agents', 'providers'), meta: { admin: true } },
      { path: '/admin/rooms', redirect: (to) => redirectWithQuery(to, '/admin/people', 'rooms'), meta: { admin: true } },
      { path: '/admin/audit', redirect: (to) => redirectWithQuery(to, '/admin/org', 'audit'), meta: { admin: true } },
      { path: '/admin/usage', redirect: (to) => redirectWithQuery(to, '/admin/agents', 'usage'), meta: { admin: true } },
      { path: '/admin/sandbox', redirect: (to) => redirectWithQuery(to, '/admin/infrastructure', 'sandbox'), meta: { admin: true } },
      { path: '/admin/lan-bridges', redirect: (to) => redirectWithQuery(to, '/admin/infrastructure', 'hosts'), meta: { admin: true } },
      { path: '/admin/webhooks', redirect: (to) => redirectWithQuery(to, '/admin/integrations', 'webhooks'), meta: { admin: true } },
      { path: '/admin/network', redirect: (to) => redirectWithQuery(to, '/admin/infrastructure', 'network'), meta: { admin: true } },
      { path: '/admin/approvals', redirect: (to) => redirectWithQuery(to, '/admin/infrastructure', 'approvals'), meta: { admin: true } },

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
    const remapped = remapLegacyTab(to)
    if (remapped) return remapped
    return true
  })

  // Presentation only: phone pages slide in the direction of travel (see .page-in in main.css).
  const depth = (name: unknown) => (name === 'thread' || name === 'new-thread' ? 2 : name === 'home' ? 0 : 1)
  router.afterEach((to, from) => {
    document.documentElement.dataset.nav = depth(to.name) < depth(from.name) ? 'back' : 'forward'
  })

  return router
}
