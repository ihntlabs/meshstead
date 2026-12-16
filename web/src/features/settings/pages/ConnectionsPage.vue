<script setup lang="ts">
import { Plug } from '@lucide/vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { computed, onMounted } from 'vue'
import { RouterLink, useRoute, useRouter } from 'vue-router'
import { toast } from 'vue-sonner'
import AdminPage from '@/features/admin/components/AdminPage.vue'
import { useSession } from '@/features/auth/store'
import { keys } from '@/shared/query/keys'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/shared/ui/empty'
import { listGitConnections, listServiceConnections } from '../connectionsApi'
import { listMyMcpOAuth } from '../oauthApi'
import GitConnectionsSection from '../components/GitConnectionsSection.vue'
import McpConnectionsSection from '../components/McpConnectionsSection.vue'
import ServiceConnectionsSection from '../components/ServiceConnectionsSection.vue'

const route = useRoute()
const router = useRouter()
const session = useSession()
const queryClient = useQueryClient()

const servicesQuery = useQuery({ queryKey: keys.connections.services(), queryFn: listServiceConnections })
const gitQuery = useQuery({ queryKey: keys.connections.mine(), queryFn: listGitConnections })
const mcpOAuthQuery = useQuery({ queryKey: keys.connections.mcpOAuth(), queryFn: listMyMcpOAuth })

const allEmpty = computed(
  () =>
    !servicesQuery.isPending.value
    && !gitQuery.isPending.value
    && !mcpOAuthQuery.isPending.value
    && !servicesQuery.error.value
    && !gitQuery.error.value
    && !mcpOAuthQuery.error.value
    && (servicesQuery.data.value?.length ?? 0) === 0
    && (gitQuery.data.value?.length ?? 0) === 0
    && (mcpOAuthQuery.data.value?.length ?? 0) === 0,
)

onMounted(async () => {
  const connected = typeof route.query.oauth_connected === 'string' ? route.query.oauth_connected : null
  const oauthErr = typeof route.query.oauth_error === 'string' ? route.query.oauth_error : null
  if (!connected && !oauthErr) return
  if (connected) {
    toast.success('Connected account via OAuth.')
    await queryClient.invalidateQueries({ queryKey: keys.connections.root() })
  } else if (oauthErr) {
    toast.error(`OAuth connection failed (${oauthErr}).`)
  }
  const nextQuery = { ...route.query }
  delete nextQuery.oauth_connected
  delete nextQuery.oauth_error
  await router.replace({ query: nextQuery })
})
</script>

<template>
  <AdminPage
    title="Connections"
    description="Connect services, MCP servers, and Git providers so your agents can use them on your behalf. Tokens are stored encrypted on this server and never shown again."
  >
    <ServiceConnectionsSection />
    <McpConnectionsSection />
    <GitConnectionsSection />

    <Empty v-if="allEmpty" data-empty class="rounded-2xl border border-solid bg-card py-12 shadow-soft">
      <EmptyHeader>
        <EmptyMedia variant="icon" class="size-11 rounded-xl bg-secondary text-secondary-foreground"><Plug class="size-5" /></EmptyMedia>
        <EmptyTitle class="font-serif text-lg font-semibold text-foreground">No personal connections are enabled yet</EmptyTitle>
        <EmptyDescription class="text-muted-foreground">
          <template v-if="session.me?.role === 'Admin'">
            Enable modules such as Home Assistant or GitHub under
            <RouterLink to="/admin/integrations?tab=plugins" class="font-medium text-foreground underline underline-offset-2">Integrations &amp; Bots → Plugins &amp; MCP</RouterLink>,
            or configure an OAuth 2.1 MCP server.
          </template>
          <template v-else>
            Ask an organization administrator to enable service, Git, or OAuth 2.1 MCP integrations.
          </template>
        </EmptyDescription>
      </EmptyHeader>
    </Empty>
  </AdminPage>
</template>
